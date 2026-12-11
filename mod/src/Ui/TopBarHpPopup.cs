using System;
using Godot;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.TopBar;
using NTopBarHp = MegaCrit.sts2.Core.Nodes.TopBar.NTopBarHp;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Decisions;

namespace SpireAdvisor.Ui;

/// <summary>
/// Quick-control popover anchored directly beneath the top-bar HP display (<see cref="NTopBarHp"/>).
/// Supports immediate HP adjustments (- / reset to floor-entry / +), floor rewind, and potion stashing.
/// </summary>
public sealed class TopBarHpPopup : IDisposable
{
    private readonly Node _parent;
    private readonly CanvasLayer _layer;
    private readonly Control _backdrop;
    private readonly PanelContainer _panel;
    private readonly Label _hpSummaryLabel;
    private readonly Button _minusBtn;
    private readonly Button _resetBtn;
    private readonly Button _plusBtn;
    private readonly Button _prevFloorBtn;
    private readonly HBoxContainer _potionActionsRow;
    private readonly Label _stashHeaderLabel;
    private readonly GridContainer _stashGrid;
    private readonly Label _stashEmptyLabel;
    private readonly Label _feedbackLabel;

    private float _scale;
    private NTopBarHp? _attachedHp;
    private RunState? _trackedRun;
    private int _trackedFloor = -1;
    private AbstractRoom? _trackedBaseRoom;
    private int _initialFloorHp = -1;
    private int _lastRenderedHp = -1;
    private int _lastRenderedMaxHp = -1;
    private double _feedbackUntilMs;
    private bool _rewindConfirmPending;
    private double _rewindConfirmUntilMs;
    private bool _escWasDown;

    public bool Visible => _layer.Visible;

    /// <summary>Raised after player HP is edited so the advisor can re-scan immediately.</summary>
    public Action? HpModified;

    /// <summary>Raised when the user requests rewinding to the previous floor.</summary>
    public Func<(bool ok, string message)>? RewindRequested;

    /// <summary>Optional hook returning whether a previous floor snapshot is available and its label.</summary>
    public Func<(bool available, string label)>? RewindAvailabilityQuery;

    public TopBarHpPopup(Node parent, float scale)
    {
        _parent = parent;
        _scale = Math.Clamp(scale, 0.65f, 1.8f);

        _layer = new CanvasLayer
        {
            Layer = 92,
            Name = "SpireAdvisorHpPopup",
            Visible = false,
        };
        parent.AddChild(_layer);

        _backdrop = new Control
        {
            Name = "Backdrop",
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _backdrop.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _backdrop.GuiInput += OnBackdropGuiInput;
        _layer.AddChild(_backdrop);

        _panel = new PanelContainer
        {
            Name = "PopupPanel",
            MouseFilter = Control.MouseFilterEnum.Stop,
            Scale = new Vector2(_scale, _scale),
            CustomMinimumSize = new Vector2(258, 0),
        };
        StyleBoxFlat box = new StyleBoxFlat
        {
            BgColor = new Color(0.06f, 0.08f, 0.12f, 0.96f),
            BorderColor = new Color(Hud.Gold.R, Hud.Gold.G, Hud.Gold.B, 0.85f),
        };
        box.SetBorderWidthAll(2);
        box.SetCornerRadiusAll(10);
        box.SetContentMarginAll(10);
        _panel.AddThemeStyleboxOverride("panel", box);
        _layer.AddChild(_panel);

        VBoxContainer root = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        root.AddThemeConstantOverride("separation", 8);
        _panel.AddChild(root);

        _hpSummaryLabel = MakeLabel(root, "", 13, Hud.Cream);
        _hpSummaryLabel.HorizontalAlignment = HorizontalAlignment.Center;

        // Row 1: [-] [↺ initial] [+]
        HBoxContainer hpRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        hpRow.AddThemeConstantOverride("separation", 6);
        root.AddChild(hpRow);

        _minusBtn = MakeActionButton(hpRow, "−", 36);
        _minusBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _minusBtn.GuiInput += (ev) => OnAdjustButtonInput(ev, -1);

        _resetBtn = MakeActionButton(hpRow, "↺", 36);
        _resetBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _resetBtn.Pressed += OnResetInitialHp;

        _plusBtn = MakeActionButton(hpRow, "+", 36);
        _plusBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _plusBtn.GuiInput += (ev) => OnAdjustButtonInput(ev, +1);

        AddSeparator(root);

        // Row 2: 回到上一层
        _prevFloorBtn = MakeActionButton(root, "", 32);
        _prevFloorBtn.Pressed += OnPrevFloorClicked;

        AddSeparator(root);

        // Row 3: 暂存药水操作条
        _potionActionsRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _potionActionsRow.AddThemeConstantOverride("separation", 6);
        root.AddChild(_potionActionsRow);

        // Row 4: 药（暂存仓大框）
        PanelContainer stashBox = new PanelContainer
        {
            MouseFilter = Control.MouseFilterEnum.Stop,
            CustomMinimumSize = new Vector2(238, 86),
        };
        StyleBoxFlat stashStyle = new StyleBoxFlat
        {
            BgColor = new Color(0.04f, 0.05f, 0.08f, 0.90f),
            BorderColor = new Color(0.28f, 0.34f, 0.44f, 0.85f),
        };
        stashStyle.SetBorderWidthAll(1);
        stashStyle.SetCornerRadiusAll(7);
        stashStyle.SetContentMarginAll(8);
        stashBox.AddThemeStyleboxOverride("panel", stashStyle);
        root.AddChild(stashBox);

        VBoxContainer stashInner = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        stashInner.AddThemeConstantOverride("separation", 6);
        stashBox.AddChild(stashInner);

        _stashHeaderLabel = MakeLabel(stashInner, "", 12, Hud.Gold);
        _stashGrid = new GridContainer { Columns = 2, MouseFilter = Control.MouseFilterEnum.Ignore };
        _stashGrid.AddThemeConstantOverride("h_separation", 6);
        _stashGrid.AddThemeConstantOverride("v_separation", 6);
        stashInner.AddChild(_stashGrid);

        _stashEmptyLabel = MakeLabel(stashInner, "", 12, Hud.Muted);
        _stashEmptyLabel.HorizontalAlignment = HorizontalAlignment.Center;

        _feedbackLabel = MakeLabel(root, "", 12, Hud.Mid);
        _feedbackLabel.HorizontalAlignment = HorizontalAlignment.Center;
        _feedbackLabel.Visible = false;

        RefreshLanguage();
    }

    public void SetScale(float scale)
    {
        _scale = Math.Clamp(scale, 0.65f, 1.8f);
        if (GodotObject.IsInstanceValid(_panel))
        {
            _panel.Scale = new Vector2(_scale, _scale);
            UpdateAnchorPosition();
        }
    }

    public void RefreshLanguage()
    {
        bool zh = Labels.Chinese;
        _minusBtn.TooltipText = zh ? "左键 -1 HP · 右键或 Shift+左键 -5 HP" : "Left click -1 HP · Right click or Shift -5 HP";
        _plusBtn.TooltipText = zh ? "左键 +1 HP · 右键或 Shift+左键 +5 HP" : "Left click +1 HP · Right click or Shift +5 HP";
        _stashHeaderLabel.Text = zh ? "药水暂存仓" : "Potion Stash";
        _stashEmptyLabel.Text = zh ? "暂无暂存药水" : "No stashed potions";
        RefreshDynamicContent();
    }

    public void Sync(bool inSoloRun, double nowMs)
    {
        if (!inSoloRun)
        {
            DetachHpNode();
            _trackedRun = null;
            _trackedFloor = -1;
            _trackedBaseRoom = null;
            _initialFloorHp = -1;
            if (_layer.Visible)
            {
                Hide();
            }
            return;
        }

        NTopBarHp? hpNode = NRun.Instance?.GlobalUi?.TopBar?.Hp;
        if (!ReferenceEquals(hpNode, _attachedHp))
        {
            DetachHpNode();
            if (hpNode != null && GodotObject.IsInstanceValid(hpNode))
            {
                _attachedHp = hpNode;
                _attachedHp.GuiInput += OnTopBarHpGuiInput;
                _attachedHp.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
            }
        }

        TrackFloorEntryHp();

        if (_layer.Visible)
        {
            bool escDown = Input.IsKeyPressed(Key.Escape);
            if (escDown && !_escWasDown)
            {
                Hide();
                _escWasDown = escDown;
                return;
            }
            _escWasDown = escDown;

            UpdateAnchorPosition();
            RefreshDynamicContentIfChanged(nowMs);
        }
        else
        {
            _escWasDown = Input.IsKeyPressed(Key.Escape);
        }
    }

    public void Hide()
    {
        _layer.Visible = false;
    }

    public void Toggle()
    {
        if (_layer.Visible)
        {
            Hide();
            return;
        }
        Open();
    }

    public void Open()
    {
        if (NRun.Instance?.GlobalUi?.TopBar?.Hp == null)
        {
            return;
        }
        _rewindConfirmPending = false;
        try { NHoverTipSet.Clear(); } catch { }
        RefreshDynamicContent();
        _layer.Visible = true;
        _panel.ResetSize();
        UpdateAnchorPosition();
    }

    private void TrackFloorEntryHp()
    {
        RunState? state = RunManager.Instance?.DebugOnlyGetState();
        if (state == null || state.Players.Count == 0)
        {
            return;
        }
        Creature? creature = state.Players[0]?.Creature;
        if (creature == null)
        {
            return;
        }
        if (!ReferenceEquals(state, _trackedRun)
            || state.TotalFloor != _trackedFloor
            || !ReferenceEquals(state.BaseRoom, _trackedBaseRoom))
        {
            _trackedRun = state;
            _trackedFloor = state.TotalFloor;
            _trackedBaseRoom = state.BaseRoom;
            _initialFloorHp = creature.CurrentHp;
            _lastRenderedHp = -1;
            _lastRenderedMaxHp = -1;
        }
    }

    private void OnTopBarHpGuiInput(InputEvent ev)
    {
        if (ev is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
        {
            Toggle();
            _attachedHp?.AcceptEvent();
        }
    }

    private void OnBackdropGuiInput(InputEvent ev)
    {
        if (ev is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
        {
            Hide();
            _backdrop.AcceptEvent();
        }
    }

    private void OnAdjustButtonInput(InputEvent ev, int unitDelta)
    {
        if (ev is not InputEventMouseButton mb || !mb.Pressed)
        {
            return;
        }
        int step;
        if (mb.ButtonIndex == MouseButton.Right)
        {
            step = unitDelta * 5;
        }
        else if (mb.ButtonIndex == MouseButton.Left)
        {
            step = mb.ShiftPressed ? unitDelta * 5 : unitDelta;
        }
        else
        {
            return;
        }

        AdjustHpBy(step);
        (unitDelta < 0 ? _minusBtn : _plusBtn).AcceptEvent();
    }

    private void AdjustHpBy(int delta)
    {
        Creature? creature = GetPlayerCreature();
        if (creature == null)
        {
            return;
        }
        int maxHp = Math.Max(1, creature.MaxHp);
        int target = Math.Clamp(creature.CurrentHp + delta, 1, maxHp);
        if (target == creature.CurrentHp)
        {
            return;
        }
        ApplyPlayerHp(creature, target);
    }

    private void OnResetInitialHp()
    {
        Creature? creature = GetPlayerCreature();
        if (creature == null || _initialFloorHp <= 0)
        {
            return;
        }
        int target = Math.Clamp(_initialFloorHp, 1, Math.Max(1, creature.MaxHp));
        if (target == creature.CurrentHp)
        {
            return;
        }
        ApplyPlayerHp(creature, target);
    }

    private void ApplyPlayerHp(Creature creature, int targetHp)
    {
        try
        {
            creature.SetCurrentHpInternal(targetHp);
            RefreshDynamicContent();
            HpModified?.Invoke();
        }
        catch (Exception e)
        {
            Log.Warn($"adjust HP failed: {e.Message}");
        }
    }

    private void OnPrevFloorClicked()
    {
        if (RewindRequested == null)
        {
            ShowFeedback(Labels.Chinese ? "楼层回退未就绪" : "Floor rewind unavailable", isWarn: true);
            return;
        }
        bool zh = Labels.Chinese;
        double nowTicks = Time.GetTicksMsec();
        if (!_rewindConfirmPending || nowTicks > _rewindConfirmUntilMs)
        {
            _rewindConfirmPending = true;
            _rewindConfirmUntilMs = nowTicks + 2500.0;
            if (RewindAvailabilityQuery != null)
            {
                (bool avail, string label) = RewindAvailabilityQuery();
                if (!avail)
                {
                    _rewindConfirmPending = false;
                    return;
                }
                _prevFloorBtn.Text = zh ? $"确认：{label}？" : $"Confirm: {label}?";
                _prevFloorBtn.AddThemeColorOverride("font_color", Hud.Gold);
            }
            return;
        }

        _rewindConfirmPending = false;
        (bool ok, string msg) = RewindRequested();
        if (!ok && !string.IsNullOrEmpty(msg))
        {
            ShowFeedback(msg, isWarn: true);
        }
    }

    private void ShowFeedback(string text, bool isWarn)
    {
        _feedbackLabel.Text = text;
        _feedbackLabel.AddThemeColorOverride("font_color", isWarn ? Hud.Mid : Hud.Good);
        _feedbackLabel.Visible = true;
        _feedbackUntilMs = Time.GetTicksMsec() + 2600.0;
        _panel.ResetSize();
        UpdateAnchorPosition();
    }

    private void RefreshDynamicContentIfChanged(double nowMs)
    {
        if (_feedbackLabel.Visible && Time.GetTicksMsec() > _feedbackUntilMs)
        {
            _feedbackLabel.Visible = false;
            _panel.ResetSize();
        }
        if (_rewindConfirmPending && Time.GetTicksMsec() > _rewindConfirmUntilMs)
        {
            _rewindConfirmPending = false;
            RefreshDynamicContent();
            return;
        }
        Creature? creature = GetPlayerCreature();
        if (creature == null)
        {
            return;
        }
        if (creature.CurrentHp != _lastRenderedHp || creature.MaxHp != _lastRenderedMaxHp)
        {
            RefreshDynamicContent();
        }
    }

    public void RefreshDynamicContent()
    {
        bool zh = Labels.Chinese;
        Creature? creature = GetPlayerCreature();
        if (creature != null)
        {
            _lastRenderedHp = creature.CurrentHp;
            _lastRenderedMaxHp = creature.MaxHp;
            int init = _initialFloorHp > 0 ? Math.Clamp(_initialFloorHp, 1, Math.Max(1, creature.MaxHp)) : creature.CurrentHp;
            _hpSummaryLabel.Text = zh
                ? $"HP {creature.CurrentHp} / {creature.MaxHp} · 本层初始 {init}"
                : $"HP {creature.CurrentHp} / {creature.MaxHp} · Start {init}";
            _resetBtn.Text = $"↺ {init}";
            _resetBtn.TooltipText = zh
                ? $"重置为刚进入本层时的初始 HP ({init}/{creature.MaxHp})"
                : $"Reset to floor-entry HP ({init}/{creature.MaxHp})";
            bool atInitial = creature.CurrentHp == init;
            _resetBtn.AddThemeColorOverride("font_color", atInitial ? Hud.Muted : Hud.Gold);
            _minusBtn.Disabled = creature.CurrentHp <= 1;
            _plusBtn.Disabled = creature.CurrentHp >= creature.MaxHp;
        }
        else
        {
            _hpSummaryLabel.Text = zh ? "未在对局中" : "Not in a run";
            _resetBtn.Text = "↺";
            _minusBtn.Disabled = true;
            _plusBtn.Disabled = true;
        }

        if (RewindAvailabilityQuery != null)
        {
            (bool avail, string label) = RewindAvailabilityQuery();
            if (!_rewindConfirmPending)
            {
                _prevFloorBtn.Text = label;
                _prevFloorBtn.AddThemeColorOverride("font_color", avail ? Hud.Cream : Hud.Muted);
            }
            _prevFloorBtn.Disabled = !avail;
        }
        else
        {
            _prevFloorBtn.Text = zh ? "回到上一层" : "Return to Previous Floor";
            _prevFloorBtn.Disabled = false;
        }

        RebuildPotionPlaceholderIfEmpty();
        _panel.ResetSize();
        UpdateAnchorPosition();
    }

    private void RebuildPotionPlaceholderIfEmpty()
    {
        foreach (Node child in _potionActionsRow.GetChildren())
        {
            child.QueueFree();
        }
        bool zh = Labels.Chinese;
        Button placeholderBtn = MakeActionButton(_potionActionsRow, zh ? "暂存药水" : "Stash Potion", 30);
        placeholderBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        placeholderBtn.Disabled = true;
        placeholderBtn.TooltipText = zh ? "药水暂存功能将在下一段启用" : "Potion stash coming in next step";
    }

    private void UpdateAnchorPosition()
    {
        if (!_layer.Visible || _attachedHp == null || !GodotObject.IsInstanceValid(_attachedHp))
        {
            return;
        }
        Rect2 hpRect = _attachedHp.GetGlobalRect();
        Vector2 vpSize = _parent.GetViewport().GetVisibleRect().Size;
        Vector2 panelSize = _panel.Size * _scale;
        if (panelSize.X < 10f)
        {
            panelSize = new Vector2(260f * _scale, 280f * _scale);
        }
        float x = Math.Clamp(hpRect.Position.X, 8f, Math.Max(8f, vpSize.X - panelSize.X - 8f));
        float y = Math.Clamp(hpRect.End.Y + 6f * _scale, 8f, Math.Max(8f, vpSize.Y - panelSize.Y - 8f));
        _panel.Position = new Vector2(x, y);
    }

    private static Creature? GetPlayerCreature()
    {
        RunState? state = RunManager.Instance?.DebugOnlyGetState();
        return state != null && state.Players.Count > 0 ? state.Players[0]?.Creature : null;
    }

    private static Label MakeLabel(Node parent, string text, int size, Color color)
    {
        Label lbl = new Label
        {
            Text = text,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        if (Hud.BodyFont != null)
        {
            lbl.AddThemeFontOverride("font", Hud.BodyFont);
        }
        lbl.AddThemeFontSizeOverride("font_size", size);
        lbl.AddThemeColorOverride("font_color", color);
        parent.AddChild(lbl);
        return lbl;
    }

    private static Button MakeActionButton(Node parent, string text, int minHeight)
    {
        Button btn = new Button
        {
            Text = text,
            CustomMinimumSize = new Vector2(0, minHeight),
            FocusMode = Control.FocusModeEnum.None,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        if (Hud.BodyFont != null)
        {
            btn.AddThemeFontOverride("font", Hud.BodyFont);
        }
        btn.AddThemeFontSizeOverride("font_size", 14);
        btn.AddThemeColorOverride("font_color", Hud.Cream);
        btn.AddThemeColorOverride("font_hover_color", Hud.Gold);
        btn.AddThemeColorOverride("font_disabled_color", Hud.Muted);

        StyleBoxFlat normal = new StyleBoxFlat
        {
            BgColor = new Color(0.11f, 0.14f, 0.21f, 0.95f),
            BorderColor = new Color(0.32f, 0.39f, 0.52f, 0.9f),
        };
        normal.SetBorderWidthAll(1);
        normal.SetCornerRadiusAll(6);
        normal.SetContentMarginAll(6);

        StyleBoxFlat hover = new StyleBoxFlat
        {
            BgColor = new Color(0.16f, 0.21f, 0.30f, 0.98f),
            BorderColor = Hud.Gold,
        };
        hover.SetBorderWidthAll(1);
        hover.SetCornerRadiusAll(6);
        hover.SetContentMarginAll(6);

        StyleBoxFlat pressed = new StyleBoxFlat
        {
            BgColor = new Color(0.20f, 0.25f, 0.35f, 1.0f),
            BorderColor = Hud.Gold,
        };
        pressed.SetBorderWidthAll(1);
        pressed.SetCornerRadiusAll(6);
        pressed.SetContentMarginAll(6);

        StyleBoxFlat disabled = new StyleBoxFlat
        {
            BgColor = new Color(0.08f, 0.10f, 0.14f, 0.65f),
            BorderColor = new Color(0.22f, 0.26f, 0.34f, 0.5f),
        };
        disabled.SetBorderWidthAll(1);
        disabled.SetCornerRadiusAll(6);
        disabled.SetContentMarginAll(6);

        btn.AddThemeStyleboxOverride("normal", normal);
        btn.AddThemeStyleboxOverride("hover", hover);
        btn.AddThemeStyleboxOverride("pressed", pressed);
        btn.AddThemeStyleboxOverride("disabled", disabled);
        parent.AddChild(btn);
        return btn;
    }

    private static void AddSeparator(Node parent)
    {
        ColorRect sep = new ColorRect
        {
            Color = new Color(0.30f, 0.36f, 0.46f, 0.45f),
            CustomMinimumSize = new Vector2(0, 1),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        parent.AddChild(sep);
    }

    private void DetachHpNode()
    {
        if (_attachedHp != null && GodotObject.IsInstanceValid(_attachedHp))
        {
            try
            {
                _attachedHp.GuiInput -= OnTopBarHpGuiInput;
            }
            catch { }
        }
        _attachedHp = null;
    }

    public void Dispose()
    {
        DetachHpNode();
        try
        {
            if (GodotObject.IsInstanceValid(_layer))
            {
                _layer.QueueFree();
            }
        }
        catch { }
    }
}
