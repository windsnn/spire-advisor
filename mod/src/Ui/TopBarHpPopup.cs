using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.TopBar;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Decisions;
using SpireAdvisor.Game;
using InputEvent = Godot.InputEvent;
using NTopBarHp = MegaCrit.sts2.Core.Nodes.TopBar.NTopBarHp;

namespace SpireAdvisor.Ui;

/// <summary>
/// Quick-control popover anchored directly beneath the top-bar HP display (<see cref="NTopBarHp"/>).
/// Supports immediate HP adjustments (- / restore unmodified / +), floor rewind, and potion stashing.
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
    private Creature? _trackedCreature;
    private int _unmodifiedHp = -1;
    private int _lastTrackedMaxHp = -1;
    private bool _hasManualOverride;
    private bool _applyingManualHp;
    private int _lastRenderedHp = -1;
    private int _lastRenderedMaxHp = -1;
    private string _lastPotionSignature = "";
    private int _lastStashRevision = -1;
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
        _resetBtn.Pressed += OnResetOriginalHp;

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
            DetachTrackedCreature();
            _unmodifiedHp = -1;
            _lastTrackedMaxHp = -1;
            _hasManualOverride = false;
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

        TrackPlayerCreature();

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

    private void TrackPlayerCreature()
    {
        Creature? creature = GetPlayerCreature();
        if (!ReferenceEquals(creature, _trackedCreature))
        {
            DetachTrackedCreature();
            if (creature != null)
            {
                _trackedCreature = creature;
                _trackedCreature.CurrentHpChanged += OnCreatureCurrentHpChanged;
                _unmodifiedHp = creature.CurrentHp;
                _lastTrackedMaxHp = Math.Max(1, creature.MaxHp);
                _hasManualOverride = false;
                _lastRenderedHp = -1;
                _lastRenderedMaxHp = -1;
            }
            return;
        }

        if (creature != null && !_hasManualOverride)
        {
            _unmodifiedHp = creature.CurrentHp;
            _lastTrackedMaxHp = Math.Max(1, creature.MaxHp);
        }
    }

    private void OnCreatureCurrentHpChanged(int oldHp, int newHp)
    {
        Creature? creature = _trackedCreature;
        if (creature == null)
        {
            return;
        }
        int maxHp = Math.Max(1, creature.MaxHp);
        if (_applyingManualHp)
        {
            _lastTrackedMaxHp = maxHp;
            _hasManualOverride = _unmodifiedHp >= 0 && newHp != _unmodifiedHp;
            return;
        }

        if (_hasManualOverride && _unmodifiedHp >= 0)
        {
            bool clampedByMaxHpDrop = _lastTrackedMaxHp > maxHp && oldHp > maxHp && newHp == maxHp;
            if (clampedByMaxHpDrop)
            {
                _unmodifiedHp = Math.Min(_unmodifiedHp, maxHp);
            }
            else
            {
                int delta = newHp - oldHp;
                _unmodifiedHp = Math.Clamp(_unmodifiedHp + delta, 0, maxHp);
            }
        }
        else
        {
            _unmodifiedHp = newHp;
        }

        _lastTrackedMaxHp = maxHp;
        _hasManualOverride = newHp != _unmodifiedHp;
    }

    private void DetachTrackedCreature()
    {
        if (_trackedCreature != null)
        {
            try
            {
                _trackedCreature.CurrentHpChanged -= OnCreatureCurrentHpChanged;
            }
            catch { }
            _trackedCreature = null;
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

    private void OnResetOriginalHp()
    {
        Creature? creature = GetPlayerCreature();
        if (creature == null || _unmodifiedHp < 0)
        {
            return;
        }
        int target = Math.Clamp(_unmodifiedHp, 1, Math.Max(1, creature.MaxHp));
        if (target == creature.CurrentHp)
        {
            _hasManualOverride = false;
            return;
        }
        ApplyPlayerHp(creature, target);
    }

    private void ApplyPlayerHp(Creature creature, int targetHp)
    {
        _applyingManualHp = true;
        try
        {
            if (_unmodifiedHp < 0)
            {
                _unmodifiedHp = creature.CurrentHp;
                _lastTrackedMaxHp = Math.Max(1, creature.MaxHp);
            }
            creature.SetCurrentHpInternal(targetHp);
            _hasManualOverride = creature.CurrentHp != _unmodifiedHp;
            RefreshDynamicContent();
            HpModified?.Invoke();
        }
        catch (Exception e)
        {
            Log.Warn($"adjust HP failed: {e.Message}");
        }
        finally
        {
            _applyingManualHp = false;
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
        string potionSig = ComputePotionSignature(GetPlayer());
        if (creature.CurrentHp != _lastRenderedHp
            || creature.MaxHp != _lastRenderedMaxHp
            || potionSig != _lastPotionSignature
            || PotionStash.Revision != _lastStashRevision)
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
            int maxHp = Math.Max(1, creature.MaxHp);
            int orig = _hasManualOverride && _unmodifiedHp >= 0
                ? Math.Clamp(_unmodifiedHp, 1, maxHp)
                : creature.CurrentHp;
            _hpSummaryLabel.Text = zh
                ? $"HP {creature.CurrentHp} / {creature.MaxHp} · 原始 {orig}"
                : $"HP {creature.CurrentHp} / {creature.MaxHp} · Orig {orig}";
            _resetBtn.Text = $"↺ {orig}";
            _resetBtn.TooltipText = zh
                ? $"还原为未被修改的原始 HP ({orig}/{creature.MaxHp})"
                : $"Restore unmodified HP ({orig}/{creature.MaxHp})";
            bool atOriginal = creature.CurrentHp == orig;
            _resetBtn.AddThemeColorOverride("font_color", atOriginal ? Hud.Muted : Hud.Gold);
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

        RebuildPotionControls();
        _panel.ResetSize();
        UpdateAnchorPosition();
    }

    private void RebuildPotionControls()
    {
        bool zh = Labels.Chinese;
        Player? player = GetPlayer();
        _lastPotionSignature = ComputePotionSignature(player);
        _lastStashRevision = PotionStash.Revision;

        foreach (Node child in _potionActionsRow.GetChildren())
        {
            child.QueueFree();
        }
        foreach (Node child in _stashGrid.GetChildren())
        {
            child.QueueFree();
        }

        // Row 3: Quick stash buttons for occupied potion slots + "Stash All"
        int occupiedCount = 0;
        if (player != null)
        {
            IReadOnlyList<PotionModel?> slots = player.PotionSlots;
            for (int i = 0; i < slots.Count; i++)
            {
                PotionModel? potion = slots[i];
                if (potion == null)
                {
                    continue;
                }
                occupiedCount++;
                int slotIdx = i;
                string title = potion.Title.GetFormattedText();
                Button slotBtn = MakePotionSlotButton(_potionActionsRow, potion.Image, ShortLabel(title, 6), 30);
                slotBtn.TooltipText = zh ? $"点击暂存 [{title}]" : $"Click to stash [{title}]";
                slotBtn.Pressed += () =>
                {
                    (bool ok, string msg) = PotionStash.StashSlot(GetPlayer(), slotIdx);
                    RefreshDynamicContent();
                    if (ok)
                    {
                        HpModified?.Invoke();
                    }
                    else if (!string.IsNullOrEmpty(msg))
                    {
                        ShowFeedback(msg, isWarn: true);
                    }
                };
            }

            if (occupiedCount > 0)
            {
                Button allBtn = MakeActionButton(_potionActionsRow, zh ? "全存" : "All", 30);
                allBtn.CustomMinimumSize = new Vector2(46, 30);
                allBtn.TooltipText = zh ? "暂存当前所有药水" : "Stash all held potions";
                allBtn.Pressed += () =>
                {
                    (int cnt, string msg) = PotionStash.StashAll(GetPlayer());
                    RefreshDynamicContent();
                    if (cnt > 0)
                    {
                        HpModified?.Invoke();
                    }
                    else if (!string.IsNullOrEmpty(msg))
                    {
                        ShowFeedback(msg, isWarn: true);
                    }
                };
            }
        }

        if (occupiedCount == 0)
        {
            Button emptyHint = MakeActionButton(_potionActionsRow, zh ? "当前无药水可暂存" : "No potions to stash", 30);
            emptyHint.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            emptyHint.Disabled = true;
        }

        // Row 4: Stashed potions grid ("药")
        IReadOnlyList<PotionStash.StashedPotionItem> stashed = PotionStash.GetItems();
        _stashHeaderLabel.Text = zh
            ? (stashed.Count > 0 ? $"药水暂存仓 ({stashed.Count})" : "药水暂存仓")
            : (stashed.Count > 0 ? $"Potion Stash ({stashed.Count})" : "Potion Stash");
        _stashEmptyLabel.Visible = stashed.Count == 0;
        _stashGrid.Visible = stashed.Count > 0;

        for (int i = 0; i < stashed.Count; i++)
        {
            int stashIdx = i;
            PotionStash.StashedPotionItem item = stashed[i];
            PotionStash.TryResolvePreview(item, out PotionModel? model);
            string title = model != null ? model.Title.GetFormattedText() : (zh ? "未知药水" : "Potion");
            string desc = "";
            if (model != null)
            {
                try { desc = model.DynamicDescription.GetFormattedText(); }
                catch
                {
                    try { desc = model.Description.GetFormattedText(); } catch { }
                }
            }
            Button itemBtn = MakePotionSlotButton(_stashGrid, model?.Image, ShortLabel(title, 7), 32);
            itemBtn.TooltipText = string.IsNullOrEmpty(desc)
                ? (zh ? $"{title}\n点击取回药水栏" : $"{title}\nClick to retrieve")
                : (zh ? $"{title}\n{desc}\n点击取回药水栏" : $"{title}\n{desc}\nClick to retrieve");
            itemBtn.Pressed += () =>
            {
                (bool ok, string msg) = PotionStash.RetrieveAt(GetPlayer(), stashIdx);
                RefreshDynamicContent();
                if (ok)
                {
                    HpModified?.Invoke();
                }
                else if (!string.IsNullOrEmpty(msg))
                {
                    ShowFeedback(msg, isWarn: true);
                }
            };
        }
    }

    private static string ShortLabel(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
        {
            return text;
        }
        return text.Substring(0, Math.Max(1, maxChars - 1)) + "…";
    }

    private static string ComputePotionSignature(Player? player)
    {
        if (player == null)
        {
            return "";
        }
        IReadOnlyList<PotionModel?> slots = player.PotionSlots;
        System.Text.StringBuilder sb = new System.Text.StringBuilder();
        for (int i = 0; i < slots.Count; i++)
        {
            sb.Append(slots[i]?.Id.Entry ?? "_");
            sb.Append('|');
        }
        return sb.ToString();
    }

    private static Button MakePotionSlotButton(Node parent, Texture2D? icon, string labelText, int minHeight)
    {
        Button btn = MakeActionButton(parent, "", minHeight);
        btn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;

        HBoxContainer inner = new HBoxContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Alignment = BoxContainer.AlignmentMode.Center,
        };
        inner.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        inner.AddThemeConstantOverride("separation", 4);
        btn.AddChild(inner);

        if (icon != null)
        {
            TextureRect tex = new TextureRect
            {
                Texture = icon,
                CustomMinimumSize = new Vector2(20, 20),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            inner.AddChild(tex);
        }

        Label lbl = new Label
        {
            Text = labelText,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (Hud.BodyFont != null)
        {
            lbl.AddThemeFontOverride("font", Hud.BodyFont);
        }
        lbl.AddThemeFontSizeOverride("font_size", 12);
        lbl.AddThemeColorOverride("font_color", Hud.Cream);
        inner.AddChild(lbl);

        return btn;
    }

    private static Player? GetPlayer()
    {
        RunState? state = RunManager.Instance?.DebugOnlyGetState();
        return state != null && state.Players.Count > 0 ? state.Players[0] : null;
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
        DetachTrackedCreature();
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
