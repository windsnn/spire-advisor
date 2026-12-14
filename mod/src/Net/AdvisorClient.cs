using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace SpireAdvisor.Net;

/// <summary>An inference request for advisor_server.py: JSON header + OBS frame bytes.</summary>
public sealed class Request
{
    public JsonObject Header = new JsonObject();
    public byte[] Frame = Array.Empty<byte>();
    public long Serial;
    public bool IsPeek;
}

/// <summary>
/// Asynchronous TCP client for advisor_server.py, owned by one background thread so the game's main thread
/// never blocks on network I/O. Non-peek Ask requests are queued FIFO so fast bursts never lose state transitions
/// or server history sync, while peek requests stay latest-only. All replies are buffered by serial.
/// </summary>
public sealed class AdvisorClient : IDisposable
{
    private const int MaxAskQueue = 24;
    private const int MaxReplyQueue = 64;

    private readonly string _host;
    private int _port;
    private readonly Thread _thread;
    private readonly object _lock = new object();
    private readonly AutoResetEvent _wake = new AutoResetEvent(false);
    private readonly AutoResetEvent _reconnectWake = new AutoResetEvent(false);
    private readonly CancellationTokenSource _disposeCts = new CancellationTokenSource();
    private TcpClient? _activeTcp;
    private readonly Queue<Request> _askQueue = new Queue<Request>(16);
    private Request? _pendingPeek;
    private readonly Queue<(long Serial, JsonObject Reply)> _replies = new Queue<(long, JsonObject)>(16);
    private readonly Queue<Request> _controlQueue = new Queue<Request>();
    private readonly Queue<(long Serial, JsonObject Reply)> _controlReplies = new Queue<(long, JsonObject)>();
    private volatile JsonObject? _hello;
    private int _connectGeneration;
    private volatile bool _stop;
    private int _disposed;

    public volatile bool Connected;
    public volatile bool PreciseQueueMode;
    public int Port => Volatile.Read(ref _port);
    public int ConnectGeneration => Volatile.Read(ref _connectGeneration);
    public volatile string Status = "";
    public JsonObject? Hello
    {
        get => _hello;
        private set => _hello = value;
    }

    public AdvisorClient(string host, int port)
    {
        _host = host;
        _port = port;
        _thread = new Thread(Run) { IsBackground = true, Name = "SpireAdvisor.net" };
        _thread.Start();
    }

    public void SetPreciseQueueMode(bool enabled)
    {
        PreciseQueueMode = enabled;
        if (!enabled)
        {
            int flushed = 0;
            lock (_lock)
            {
                if (_askQueue.Count > 0)
                {
                    Request? last = null;
                    while (_askQueue.Count > 0)
                    {
                        last = _askQueue.Dequeue();
                        flushed++;
                    }
                    if (_pendingPeek == null && last != null)
                    {
                        _pendingPeek = last;
                    }
                }
            }
            if (flushed > 0)
            {
                Log.Info($"[Fit] net precise=OFF flushed askQueue={flushed}");
            }
        }
    }

    public void Post(Request r)
    {
        if (_stop) return;
        bool precise = PreciseQueueMode;
        long droppedSerial = 0;
        int clearedAsk = 0;
        lock (_lock)
        {
            if (!precise)
            {
                clearedAsk = _askQueue.Count;
                _askQueue.Clear();
                _pendingPeek = r;
            }
            else if (r.IsPeek)
            {
                _pendingPeek = r;
            }
            else
            {
                _pendingPeek = null;
                while (_askQueue.Count >= MaxAskQueue)
                {
                    droppedSerial = _askQueue.Dequeue().Serial;
                }
                _askQueue.Enqueue(r);
            }
        }
        if (clearedAsk > 0)
        {
            Log.Info($"[Fit] net non-precise cleared askQueue={clearedAsk} before serial={r.Serial}");
        }
        if (droppedSerial > 0)
        {
            Log.Warn($"[Fit] net AskQueue overflow (max={MaxAskQueue}), dropped serial={droppedSerial}");
        }
        try { _wake.Set(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Queues a control request (list_models / select_model) that is never superseded by inference frames.</summary>
    public void PostControl(Request r)
    {
        if (_stop) return;
        lock (_lock)
        {
            if (_controlQueue.Count < 16)
            {
                _controlQueue.Enqueue(r);
            }
        }
        try { _wake.Set(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Updates the target port (e.g., when ManagedServer picks a fallback port) and reconnects immediately.</summary>
    public void SetPort(int port)
    {
        if (port is < 1 or > 65535) return;
        int prev = Interlocked.Exchange(ref _port, port);
        if (prev == port) return;
        TcpClient? tcp;
        lock (_lock)
        {
            tcp = _activeTcp;
        }
        try { tcp?.Close(); } catch { }
        WakeReconnect();
    }

    /// <summary>Signals the client to exit reconnect backoff early and attempt reconnecting immediately.</summary>
    public void WakeReconnect()
    {
        if (_stop) return;
        try { _reconnectWake.Set(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Dequeues the next buffered inference reply with the serial of its request, or null when empty.</summary>
    public JsonObject? TakeReply(out long serial)
    {
        lock (_lock)
        {
            if (_replies.Count == 0)
            {
                serial = 0;
                return null;
            }
            var item = _replies.Dequeue();
            serial = item.Serial;
            return item.Reply;
        }
    }

    /// <summary>Dequeues the next control reply (list_models / select_model), or null when empty.</summary>
    public JsonObject? TakeControlReply(out long serial)
    {
        lock (_lock)
        {
            if (_controlReplies.Count == 0)
            {
                serial = 0;
                return null;
            }
            var item = _controlReplies.Dequeue();
            serial = item.Serial;
            return item.Reply;
        }
    }

    private void Run()
    {
        while (!_stop)
        {
            try
            {
                int port = Volatile.Read(ref _port);
                if (string.IsNullOrWhiteSpace(_host) || port <= 0 || port > 65535)
                {
                    throw new InvalidDataException($"invalid server endpoint '{_host}:{port}'");
                }

                using TcpClient tcp = new TcpClient { NoDelay = true };
                lock (_lock)
                {
                    if (_stop) break;
                    _activeTcp = tcp;
                }
                try
                {
                    using CancellationTokenSource connectCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                    connectCts.CancelAfter(5000);
                    tcp.ConnectAsync(_host.Trim(), port, connectCts.Token).AsTask().GetAwaiter().GetResult();

                    using NetworkStream s = tcp.GetStream();
                    s.ReadTimeout = 90000;
                    s.WriteTimeout = 10000;

                    JsonObject helloReq = new JsonObject
                    {
                        ["op"] = "hello",
                        ["client"] = "SpireAdvisor/" + Entry.Version,
                    };
                    JsonObject hello = Exchange(s, helloReq, Array.Empty<byte>());
                    string? serverTag = hello["server"] is JsonValue sv && sv.TryGetValue(out string? st) ? st : null;
                    if (string.IsNullOrEmpty(serverTag) || !serverTag.StartsWith("advisor/", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"unexpected non-advisor service on {_host}:{port}");
                    }

                    // Discard stale pre-connect inference and control requests so CheckReconnect() always
                    // applies Hello's reset_flags and re-syncs saved model selection cleanly.
                    int droppedAsk = 0;
                    int droppedReplies = 0;
                    lock (_lock)
                    {
                        droppedAsk = _askQueue.Count;
                        droppedReplies = _replies.Count;
                        _askQueue.Clear();
                        _pendingPeek = null;
                        _replies.Clear();
                        _controlQueue.Clear();
                        _controlReplies.Clear();
                    }
                    if (droppedAsk > 0 || droppedReplies > 0)
                    {
                        Log.Info($"[Fit] net connect-clear askQueue={droppedAsk} replies={droppedReplies}");
                    }

                    // Publish Hello and Connected BEFORE incrementing ConnectGeneration (full memory barrier)
                    // so main-thread observers never see a new generation while Connected is still false.
                    Hello = hello;
                    Status = "";
                    Connected = true;
                    Interlocked.Increment(ref _connectGeneration);

                    while (!_stop)
                    {
                        Request? r = null;
                        bool isControl = false;
                        lock (_lock)
                        {
                            if (_controlQueue.Count > 0)
                            {
                                r = _controlQueue.Dequeue();
                                isControl = true;
                            }
                            else if (_askQueue.Count > 0)
                            {
                                r = _askQueue.Dequeue();
                            }
                            else if (_pendingPeek != null)
                            {
                                r = _pendingPeek;
                                _pendingPeek = null;
                            }
                        }
                        if (r == null)
                        {
                            Socket? sock = tcp.Client;
                            if (sock == null || (sock.Poll(0, SelectMode.SelectRead) && sock.Available == 0))
                            {
                                throw new IOException("server closed idle connection");
                            }
                            _wake.WaitOne(250);
                            continue;
                        }
                        JsonObject reply = Exchange(s, r.Header, r.Frame);
                        long droppedReplySerial = 0;
                        lock (_lock)
                        {
                            if (isControl)
                            {
                                _controlReplies.Enqueue((r.Serial, reply));
                            }
                            else
                            {
                                while (_replies.Count >= MaxReplyQueue)
                                {
                                    droppedReplySerial = _replies.Dequeue().Serial;
                                }
                                _replies.Enqueue((r.Serial, reply));
                            }
                        }
                        if (droppedReplySerial > 0)
                        {
                            Log.Warn($"[Fit] net ReplyQueue overflow (max={MaxReplyQueue}), dropped serial={droppedReplySerial}");
                        }
                    }
                }
                finally
                {
                    lock (_lock)
                    {
                        if (ReferenceEquals(_activeTcp, tcp))
                        {
                            _activeTcp = null;
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or SocketException or JsonException or InvalidDataException or ObjectDisposedException or OperationCanceledException)
            {
                Connected = false;
                if (_stop) break;
                Status = e is OperationCanceledException ? "connection timed out" : e.Message;
                WaitBackoff(3000);
            }
            catch (Exception e)
            {
                Connected = false;
                if (_stop) break;
                Log.Error("advisor client unexpected error: " + e);
                Status = e.Message;
                WaitBackoff(3000);
            }
        }
        Connected = false;
    }

    private void WaitBackoff(int ms)
    {
        if (_stop) return;
        try { _reconnectWake.WaitOne(ms); } catch (ObjectDisposedException) { }
    }

    private static JsonObject Exchange(NetworkStream s, JsonObject header, byte[] frame)
    {
        byte[] json = Encoding.UTF8.GetBytes(header.ToJsonString());
        byte[] msg = new byte[8 + json.Length + frame.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(0, 4), (uint)(4 + json.Length + frame.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(4, 4), (uint)json.Length);
        json.CopyTo(msg, 8);
        frame.CopyTo(msg, 8 + json.Length);
        s.Write(msg);
        byte[] len = ReadExactly(s, 4);
        int n = (int)BinaryPrimitives.ReadUInt32LittleEndian(len);
        if (n <= 0 || n > 64 << 20)
        {
            throw new InvalidDataException("bad reply length " + n);
        }
        JsonNode? node = JsonNode.Parse(ReadExactly(s, n));
        return node as JsonObject ?? throw new InvalidDataException("reply is not a JSON object");
    }

    private static byte[] ReadExactly(NetworkStream s, int n)
    {
        byte[] b = new byte[n];
        int got = 0;
        while (got < n)
        {
            int k = s.Read(b, got, n - got);
            if (k <= 0)
            {
                throw new IOException("server closed the connection");
            }
            got += k;
        }
        return b;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _stop = true;
        try { _disposeCts.Cancel(); } catch { }
        TcpClient? tcp;
        lock (_lock)
        {
            tcp = _activeTcp;
        }
        try { tcp?.Close(); } catch { }
        try { _wake.Set(); } catch { }
        try { _reconnectWake.Set(); } catch { }

        bool joined = false;
        try
        {
            if (Thread.CurrentThread != _thread && _thread.IsAlive)
            {
                joined = _thread.Join(2000);
            }
            else
            {
                joined = !_thread.IsAlive;
            }
        }
        catch { }

        if (joined)
        {
            try { _wake.Dispose(); } catch { }
            try { _reconnectWake.Dispose(); } catch { }
            try { _disposeCts.Dispose(); } catch { }
        }
    }
}
