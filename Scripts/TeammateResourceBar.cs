using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Runs;

namespace CardReminder.Scripts;

/// <summary>
/// Displays a teammate's current Gold (with smooth count-up/down transition) and owned Potions
/// (no empty slot boxes; newly obtained potions glide smoothly from above over 1.0s)
/// to the right of their Player ID. Hidden for the local player.
/// </summary>
public sealed partial class TeammateResourceBar : HBoxContainer
{
    private const string NativeGoldIconPath = "res://images/atlases/ui_atlas.sprites/top_bar/top_bar_gold.tres";
    private const double PotionDropDurationSeconds = 1.0;
    private const float PotionDropStartOffsetY = -36f;
    private const float PotionIconSize = 26f;
    private const int PotionSpacing = 5;
    private const float GoldAreaFixedWidth = 80f;

    private static Texture2D? _cachedGoldTexture;

    private Player? _player;
    private RunLobby? _subscribedLobby;
    private bool _subscribedRoomEntered;
    private Control _goldContainer = null!;
    private Label _goldLabel = null!;
    private Control _potionZone = null!;
    private HBoxContainer _potionContainer = null!;

    private readonly List<Control> _potionNodes = [];
    private readonly Dictionary<PotionModel, Control> _potionNodesByModel = new(ReferenceEqualityComparer.Instance);
    private bool _hasInitializedPotions;
    private bool _isInteractable = true;
    private float _lastNotifiedWidth = -1f;
    private bool _goldResizeQueued;

    private int _displayedGold;
    private bool _hasInitializedGold;
    private Tween? _goldValueTween;
    private Tween? _goldScaleTween;

    public event Action? LayoutWidthChanged;

    public override void _Ready()
    {
        AddThemeConstantOverride("separation", 6);
        SizeFlagsVertical = SizeFlags.ShrinkCenter;
        MouseFilter = MouseFilterEnum.Ignore;
        ClipContents = false;

        // Subtle separator bar between native player name/icons and our gold+potion block
        var divider = new Panel
        {
            CustomMinimumSize = new Vector2(1f, 14f),
            SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        divider.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(1f, 0.92f, 0.72f, 0.25f)
        });
        AddChild(divider);

        // Gold indicator inside a fixed-width zone so gold digit changes never push potions
        var goldBox = new HBoxContainer
        {
            Name = "GoldBox",
            CustomMinimumSize = new Vector2(GoldAreaFixedWidth, 22f),
            SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
            ClipContents = false
        };
        goldBox.AddThemeConstantOverride("separation", 3);
        _goldContainer = goldBox;

        Texture2D? goldTexture = ResolveGoldIcon();
        if (goldTexture != null)
        {
            var goldIcon = new TextureRect
            {
                Name = "GoldIcon",
                Texture = goldTexture,
                CustomMinimumSize = new Vector2(18f, 18f),
                Size = new Vector2(18f, 18f),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
                MouseFilter = MouseFilterEnum.Ignore
            };
            goldBox.AddChild(goldIcon);
        }
        else
        {
            var fallbackDot = new Panel
            {
                CustomMinimumSize = new Vector2(12f, 12f),
                SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
                MouseFilter = MouseFilterEnum.Ignore
            };
            var dotStyle = new StyleBoxFlat { BgColor = StsColors.gold };
            dotStyle.SetCornerRadiusAll(6);
            fallbackDot.AddThemeStyleboxOverride("panel", dotStyle);
            goldBox.AddChild(fallbackDot);
        }

        _goldLabel = new Label
        {
            Text = "0",
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        _goldLabel.AddThemeColorOverride("font_color", StsColors.gold);
        _goldLabel.AddThemeColorOverride("font_outline_color", new Color(0.08f, 0.06f, 0.05f, 0.95f));
        _goldLabel.AddThemeConstantOverride("outline_size", 4);
        _goldLabel.AddThemeFontSizeOverride("font_size", 16);
        _goldLabel.Resized += OnGoldLabelResized;
        goldBox.AddChild(_goldLabel);

        AddChild(goldBox);

        // Dedicated independent container space reserved exclusively for potions
        // so gold changes or other HUD elements never squeeze or push potions.
        _potionZone = new Control
        {
            Name = "DedicatedPotionZone",
            CustomMinimumSize = new Vector2(ComputeReservedPotionZoneWidth(3), PotionIconSize + 4f),
            SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
            ClipContents = false
        };
        AddChild(_potionZone);

        // Owned potions strip inside the dedicated potion zone (no empty slot frames)
        _potionContainer = new HBoxContainer
        {
            Name = "OwnedPotionsRow",
            Position = new Vector2(2f, 2f),
            SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
            ClipContents = false
        };
        _potionContainer.AddThemeConstantOverride("separation", PotionSpacing);
        _potionZone.AddChild(_potionContainer);

        RefreshAll();
    }

    public void Bind(Player player)
    {
        if (_player == player)
        {
            RefreshAll();
            return;
        }

        Unsubscribe();
        _player = player;
        _hasInitializedGold = false;
        _hasInitializedPotions = false;
        ClearPotionNodes();

        // Only subscribe and display for teammates (never for the local player)
        if (!LocalContext.IsMe(player))
        {
            Subscribe();
        }

        RefreshAll();
    }

    public void SetInteractable(bool interactable)
    {
        if (_isInteractable == interactable)
        {
            return;
        }

        _isInteractable = interactable;
        foreach (Control node in _potionNodes)
        {
            if (GodotObject.IsInstanceValid(node))
            {
                node.MouseFilter = interactable ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
                if (!interactable)
                {
                    NHoverTipSet.Remove(node);
                }
            }
        }
    }

    public override void _ExitTree()
    {
        Unsubscribe();
        if (GodotObject.IsInstanceValid(_goldLabel))
        {
            _goldLabel.Resized -= OnGoldLabelResized;
        }
        _goldValueTween?.Kill();
        _goldScaleTween?.Kill();
        ClearPotionNodes();
        base._ExitTree();
    }

    public void RefreshAll(bool animate = true)
    {
        if (!IsNodeReady())
        {
            return;
        }

        bool isTeammate = _player != null && !LocalContext.IsMe(_player);
        bool nextVisible = CardReminderSettings.ShowGoldAndPotions && isTeammate;
        bool visibilityChanged = Visible != nextVisible;
        Visible = nextVisible;
        if (!Visible || _player == null)
        {
            if (visibilityChanged)
            {
                NotifyLayoutWidthChanged(force: true);
            }
            return;
        }

        RefreshGold(animate: animate && _hasInitializedGold);
        bool potionsLayoutChanged = RefreshPotions(animateNewPotions: animate && _hasInitializedPotions);
        NotifyLayoutWidthChanged(force: visibilityChanged || potionsLayoutChanged);
    }

    /// <summary>
    /// Computes an immediate conservative width estimate so sibling UI (like cards to the right)
    /// never overlaps newly added potions even before Godot completes its next layout pass.
    /// </summary>
    public float EstimateRequiredWidth()
    {
        if (!Visible || _player == null)
        {
            return 0f;
        }

        float measured = Math.Max(Size.X, GetCombinedMinimumSize().X);
        float goldWidth = GodotObject.IsInstanceValid(_goldContainer)
            ? Math.Max(GoldAreaFixedWidth, _goldContainer.GetCombinedMinimumSize().X)
            : GoldAreaFixedWidth;
        int reservedSlots = Math.Max(_player.MaxPotionCount, _potionNodes.Count);
        float potionZoneWidth = ComputeReservedPotionZoneWidth(reservedSlots);
        float estimated = 1f + 6f + goldWidth + 6f + potionZoneWidth;
        return Math.Max(measured, estimated);
    }

    private void NotifyLayoutWidthChanged(bool force = false)
    {
        float width = EstimateRequiredWidth();
        if (force || !Mathf.IsEqualApprox(width, _lastNotifiedWidth))
        {
            _lastNotifiedWidth = width;
            LayoutWidthChanged?.Invoke();
        }
    }

    private void OnGoldLabelResized()
    {
        if (_goldResizeQueued || !GodotObject.IsInstanceValid(this) || !IsInsideTree())
        {
            return;
        }

        _goldResizeQueued = true;
        CallDeferred(nameof(HandleGoldLabelResizedDeferred));
    }

    private void HandleGoldLabelResizedDeferred()
    {
        _goldResizeQueued = false;
        if (GodotObject.IsInstanceValid(this) && IsInsideTree() && Visible)
        {
            NotifyLayoutWidthChanged();
        }
    }

    private static float ComputeReservedPotionZoneWidth(int slotCapacity)
    {
        int count = Math.Max(1, slotCapacity);
        return count * PotionIconSize + Math.Max(0, count - 1) * PotionSpacing + 8f;
    }

    private void Subscribe()
    {
        if (_player == null)
        {
            return;
        }

        _player.GoldChanged += OnGoldChanged;
        _player.PotionProcured += OnPotionChanged;
        _player.PotionDiscarded += OnPotionChanged;
        _player.UsedPotionRemoved += OnPotionChanged;
        _player.MaxPotionCountChanged += OnMaxPotionCountChanged;

        PlayerSyncPatch.PlayerSynced += OnPlayerSynced;

        if (RunManager.Instance != null)
        {
            RunManager.Instance.RoomEntered += OnRoomEntered;
            _subscribedRoomEntered = true;

            if (RunManager.Instance.RunLobby is { } lobby)
            {
                _subscribedLobby = lobby;
                _subscribedLobby.PlayerRejoined += OnPlayerRejoined;
            }
        }
    }

    private void Unsubscribe()
    {
        if (_player != null)
        {
            _player.GoldChanged -= OnGoldChanged;
            _player.PotionProcured -= OnPotionChanged;
            _player.PotionDiscarded -= OnPotionChanged;
            _player.UsedPotionRemoved -= OnPotionChanged;
            _player.MaxPotionCountChanged -= OnMaxPotionCountChanged;
        }

        PlayerSyncPatch.PlayerSynced -= OnPlayerSynced;

        if (_subscribedRoomEntered && RunManager.Instance != null)
        {
            RunManager.Instance.RoomEntered -= OnRoomEntered;
        }
        _subscribedRoomEntered = false;

        if (_subscribedLobby != null)
        {
            _subscribedLobby.PlayerRejoined -= OnPlayerRejoined;
            _subscribedLobby = null;
        }
    }

    private void OnPlayerRejoined(RunLobbyPlayer rejoined)
    {
        if (_player != null && rejoined.id == _player.NetId && IsInsideTree())
        {
            CallDeferred(nameof(RefreshAfterSyncDeferred));
        }
    }

    private void OnPlayerSynced(Player syncedPlayer)
    {
        if (_player != null && syncedPlayer == _player && IsInsideTree())
        {
            CallDeferred(nameof(RefreshAfterSyncDeferred));
        }
    }

    private void OnRoomEntered()
    {
        if (_player != null && IsInsideTree())
        {
            CallDeferred(nameof(RefreshAfterSyncDeferred));
        }
    }

    private void RefreshAfterSyncDeferred()
    {
        if (GodotObject.IsInstanceValid(this) && IsInsideTree() && Visible)
        {
            RefreshGold(animate: false);
            bool potionsLayoutChanged = RefreshPotions(animateNewPotions: false);
            NotifyLayoutWidthChanged(force: potionsLayoutChanged);
        }
    }

    private void OnGoldChanged()
    {
        if (IsInsideTree() && Visible)
        {
            RefreshGold(animate: true);
            NotifyLayoutWidthChanged();
        }
    }

    private void OnPotionChanged(PotionModel _)
    {
        if (IsInsideTree())
        {
            CallDeferred(nameof(RefreshPotionsDeferred));
        }
    }

    private void OnMaxPotionCountChanged(int _)
    {
        if (IsInsideTree())
        {
            CallDeferred(nameof(RefreshPotionsDeferred));
        }
    }

    private void RefreshPotionsDeferred()
    {
        if (GodotObject.IsInstanceValid(this) && IsInsideTree() && Visible)
        {
            bool changed = RefreshPotions(animateNewPotions: true);
            NotifyLayoutWidthChanged(force: changed);
        }
    }

    private void RefreshGold(bool animate)
    {
        if (_player == null || !GodotObject.IsInstanceValid(_goldLabel))
        {
            return;
        }

        int targetGold = _player.Gold;

        if (!_hasInitializedGold || !animate)
        {
            _hasInitializedGold = true;
            _displayedGold = targetGold;
            _goldValueTween?.Kill();
            _goldLabel.Text = targetGold.ToString();
            return;
        }

        int startGold = _displayedGold;
        int delta = targetGold - startGold;
        if (delta == 0)
        {
            _goldLabel.Text = targetGold.ToString();
            return;
        }

        _goldValueTween?.Kill();
        double duration = Math.Clamp(0.35 + Math.Abs(delta) * 0.004, 0.35, 0.85);
        _goldValueTween = CreateTween();
        _goldValueTween.TweenMethod(
            Callable.From<float>(v =>
            {
                if (!GodotObject.IsInstanceValid(_goldLabel))
                {
                    return;
                }
                _displayedGold = Mathf.RoundToInt(v);
                _goldLabel.Text = _displayedGold.ToString();
            }),
            (float)startGold,
            (float)targetGold,
            duration)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        _goldValueTween.TweenCallback(Callable.From(() =>
        {
            _displayedGold = targetGold;
            if (GodotObject.IsInstanceValid(_goldLabel))
            {
                _goldLabel.Text = targetGold.ToString();
            }
            NotifyLayoutWidthChanged();
        }));

        _goldScaleTween?.Kill();
        _goldLabel.PivotOffset = _goldLabel.Size * 0.5f;
        _goldScaleTween = CreateTween();
        _goldScaleTween.TweenProperty(_goldLabel, "scale", new Vector2(1.18f, 1.18f), 0.12)
            .SetTrans(Tween.TransitionType.Quad)
            .SetEase(Tween.EaseType.Out);
        _goldScaleTween.TweenProperty(_goldLabel, "scale", Vector2.One, 0.22)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);

        SpawnGoldDeltaFloat(delta);
    }

    private void SpawnGoldDeltaFloat(int delta)
    {
        if (!GodotObject.IsInstanceValid(_goldLabel) || !IsInsideTree())
        {
            return;
        }

        // TopLevel=true detaches from HBoxContainer layout completely so it never pushes potions aside,
        // and high ZIndex ensures it renders cleanly above surrounding UI elements.
        var popup = new Label
        {
            Text = delta > 0 ? $"+{delta}" : delta.ToString(),
            TopLevel = true,
            MouseFilter = MouseFilterEnum.Ignore,
            ZIndex = 120,
            ZAsRelative = false
        };
        Color color = delta > 0 ? new Color(1.0f, 0.90f, 0.38f, 1f) : new Color(1.0f, 0.52f, 0.52f, 1f);
        popup.AddThemeColorOverride("font_color", color);
        popup.AddThemeColorOverride("font_outline_color", new Color(0.06f, 0.05f, 0.04f, 0.95f));
        popup.AddThemeConstantOverride("outline_size", 4);
        popup.AddThemeFontSizeOverride("font_size", 15);

        Vector2 startGlobalPos = _goldLabel.GlobalPosition + new Vector2(0f, -18f);
        popup.GlobalPosition = startGlobalPos;
        popup.Modulate = new Color(1f, 1f, 1f, 0f);

        AddChild(popup);

        Tween tween = popup.CreateTween().SetParallel();
        tween.TweenProperty(popup, "modulate:a", 1f, 0.12)
            .SetTrans(Tween.TransitionType.Quad)
            .SetEase(Tween.EaseType.Out);
        tween.TweenProperty(popup, "global_position:y", startGlobalPos.Y - 22f, 0.80)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        tween.TweenProperty(popup, "modulate:a", 0f, 0.28)
            .SetDelay(0.52)
            .SetTrans(Tween.TransitionType.Quad)
            .SetEase(Tween.EaseType.In);
        tween.Chain().TweenCallback(Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(popup))
            {
                popup.QueueFree();
            }
        }));
    }

    private bool RefreshPotions(bool animateNewPotions)
    {
        if (_player == null || !GodotObject.IsInstanceValid(_potionContainer))
        {
            return false;
        }

        var ownedPotions = new List<PotionModel>();
        var ownedSet = new HashSet<PotionModel>(ReferenceEqualityComparer.Instance);
        foreach (PotionModel? p in _player.PotionSlots)
        {
            if (p != null && ownedSet.Add(p))
            {
                ownedPotions.Add(p);
            }
        }

        bool layoutChanged = false;

        // Remove only potions that are no longer owned (preserving existing nodes, animations, and HoverTips)
        var toRemove = new List<PotionModel>();
        foreach (KeyValuePair<PotionModel, Control> kvp in _potionNodesByModel)
        {
            if (!ownedSet.Contains(kvp.Key) || !GodotObject.IsInstanceValid(kvp.Value))
            {
                toRemove.Add(kvp.Key);
            }
        }

        foreach (PotionModel removedModel in toRemove)
        {
            if (_potionNodesByModel.Remove(removedModel, out Control? node) && GodotObject.IsInstanceValid(node))
            {
                NHoverTipSet.Remove(node);
                node.QueueFree();
                layoutChanged = true;
            }
        }

        _potionContainer.Visible = ownedPotions.Count > 0;

        int reservedSlots = Math.Max(_player.MaxPotionCount, ownedPotions.Count);
        float zoneWidth = ComputeReservedPotionZoneWidth(reservedSlots);
        if (GodotObject.IsInstanceValid(_potionZone))
        {
            Vector2 nextMinSize = new(zoneWidth, PotionIconSize + 4f);
            if (!_potionZone.CustomMinimumSize.IsEqualApprox(nextMinSize))
            {
                _potionZone.CustomMinimumSize = nextMinSize;
                _potionZone.Size = nextMinSize;
                layoutChanged = true;
            }
        }

        _potionNodes.Clear();
        for (int i = 0; i < ownedPotions.Count; i++)
        {
            PotionModel potion = ownedPotions[i];
            Control potionNode;
            if (_potionNodesByModel.TryGetValue(potion, out Control? existing) && GodotObject.IsInstanceValid(existing))
            {
                potionNode = existing;
                potionNode.MouseFilter = _isInteractable ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
            }
            else
            {
                bool isNewlyAdded = animateNewPotions && _hasInitializedPotions;
                potionNode = CreatePotionIconNode(potion, isNewlyAdded);
                _potionContainer.AddChild(potionNode);
                _potionNodesByModel[potion] = potionNode;
                layoutChanged = true;
            }

            if (potionNode.GetParent() == _potionContainer && potionNode.GetIndex() != i)
            {
                _potionContainer.MoveChild(potionNode, i);
            }

            _potionNodes.Add(potionNode);
        }

        _hasInitializedPotions = true;
        return layoutChanged;
    }

    private Control CreatePotionIconNode(PotionModel potion, bool animateDropIn)
    {
        Vector2 iconSize = new(PotionIconSize, PotionIconSize);

        var holder = new Control
        {
            Name = "PotionHolder",
            CustomMinimumSize = iconSize,
            Size = iconSize,
            SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = _isInteractable ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore,
            MouseDefaultCursorShape = CursorShape.Help,
            ClipContents = false
        };

        // Keep explicit TopLeft anchors (0,0,0,0) instead of FullRect so setting Position/Size
        // before entering the SceneTree never inflates OffsetRight/OffsetBottom against an empty parent rect.
        var visual = new Control
        {
            Name = "PotionVisual",
            Position = Vector2.Zero,
            CustomMinimumSize = iconSize,
            Size = iconSize,
            PivotOffset = iconSize * 0.5f,
            MouseFilter = MouseFilterEnum.Ignore
        };
        holder.AddChild(visual);

        // Render only potion.Image without potion.Outline (removes white border around potion icons).
        var image = new TextureRect
        {
            Name = "PotionImage",
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            Texture = potion.Image,
            Position = Vector2.Zero,
            CustomMinimumSize = iconSize,
            Size = iconSize,
            MouseFilter = MouseFilterEnum.Ignore
        };
        visual.AddChild(image);

        if (animateDropIn)
        {
            visual.Position = new Vector2(0f, PotionDropStartOffsetY);
            visual.Size = iconSize;
            visual.PivotOffset = iconSize * 0.5f;
            visual.Modulate = new Color(1f, 1f, 1f, 0f);
            visual.Scale = new Vector2(0.85f, 0.85f);
            visual.ZIndex = 25;

            holder.TreeEntered += StartDropTween;
            void StartDropTween()
            {
                holder.TreeEntered -= StartDropTween;
                if (!GodotObject.IsInstanceValid(visual))
                {
                    return;
                }

                visual.Size = iconSize;
                visual.PivotOffset = iconSize * 0.5f;
                if (GodotObject.IsInstanceValid(image))
                {
                    image.Position = Vector2.Zero;
                    image.Size = iconSize;
                }

                Tween tween = visual.CreateTween().SetParallel();
                tween.TweenProperty(visual, "modulate:a", 1f, 0.25)
                    .SetTrans(Tween.TransitionType.Quad)
                    .SetEase(Tween.EaseType.Out);
                tween.TweenProperty(visual, "position:y", 0f, PotionDropDurationSeconds)
                    .SetTrans(Tween.TransitionType.Cubic)
                    .SetEase(Tween.EaseType.Out);
                tween.TweenProperty(visual, "scale", Vector2.One, 0.45)
                    .SetTrans(Tween.TransitionType.Back)
                    .SetEase(Tween.EaseType.Out);
                tween.Chain().TweenCallback(Callable.From(() =>
                {
                    if (GodotObject.IsInstanceValid(visual))
                    {
                        visual.Position = Vector2.Zero;
                        visual.Size = iconSize;
                        visual.Scale = Vector2.One;
                        visual.ZIndex = 0;
                    }
                    if (GodotObject.IsInstanceValid(image))
                    {
                        image.Position = Vector2.Zero;
                        image.Size = iconSize;
                    }
                }));
            }
        }

        void OnEnter()
        {
            if (!GodotObject.IsInstanceValid(holder)
                || !holder.IsInsideTree()
                || !holder.IsVisibleInTree()
                || !_isInteractable
                || NHoverTipSet.shouldBlockHoverTips
                || MultiplayerHudGuard.IsHudObscuredOrHidden())
            {
                return;
            }

            NHoverTipSet? tipSet = NHoverTipSet.CreateAndShow(holder, potion.HoverTips, HoverTipAlignment.None);
            if (tipSet != null)
            {
                float stripRightX = GodotObject.IsInstanceValid(_potionContainer)
                    ? _potionContainer.GlobalPosition.X + _potionContainer.Size.X
                    : holder.GlobalPosition.X + holder.Size.X;
                float anchorWidth = Math.Max(holder.Size.X, stripRightX - holder.GlobalPosition.X) + 8f;
                Rect2 holderRect = new(holder.GlobalPosition, new Vector2(anchorWidth, holder.Size.Y));
                tipSet.SetAlignment(holderRect, HoverTipAlignment.Right);
            }
        }

        void OnExit()
        {
            if (GodotObject.IsInstanceValid(holder))
            {
                NHoverTipSet.Remove(holder);
            }
        }

        holder.MouseEntered += OnEnter;
        holder.MouseExited += OnExit;
        holder.TreeExiting += () =>
        {
            holder.MouseEntered -= OnEnter;
            holder.MouseExited -= OnExit;
            NHoverTipSet.Remove(holder);
        };

        return holder;
    }

    private void ClearPotionNodes()
    {
        foreach (Control node in _potionNodes)
        {
            if (GodotObject.IsInstanceValid(node))
            {
                NHoverTipSet.Remove(node);
                node.QueueFree();
            }
        }

        _potionNodes.Clear();
        _potionNodesByModel.Clear();
    }

    private static Texture2D? ResolveGoldIcon()
    {
        if (_cachedGoldTexture != null && GodotObject.IsInstanceValid(_cachedGoldTexture))
        {
            return _cachedGoldTexture;
        }

        if (ResourceLoader.Exists(NativeGoldIconPath))
        {
            _cachedGoldTexture = ResourceLoader.Load<Texture2D>(NativeGoldIconPath, null, ResourceLoader.CacheMode.Reuse);
        }

        return _cachedGoldTexture;
    }
}
