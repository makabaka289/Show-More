using Godot;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;

namespace CardReminder.Scripts;

/// <summary>Owns the native player row's node lookups and layout adjustments.</summary>
internal sealed class VanillaPlayerStateAdapter : IDisposable
{
    private const float ResourceBarGapRight = 8f;

    private readonly NMultiplayerPlayerState _playerState;
    private readonly HBoxContainer? _topContainer;
    private readonly Control? _starContainer;
    private readonly NHealthBar? _healthBar;
    private readonly Control? _selectionReticle;
    private readonly Vector2 _baseMinSize;
    private readonly Callable _applyClamp;
    private Callable? _headerResized;
    private bool _reserveStarSlot;
    private bool _disposed;
    private float _lockedResourceBarRightEdge;

    internal VanillaPlayerStateAdapter(NMultiplayerPlayerState playerState)
    {
        _playerState = playerState;
        _topContainer = playerState.GetNodeOrNull<HBoxContainer>("TopInfoContainer");
        _starContainer = playerState.GetNodeOrNull<Control>("%StarCountContainer")
            ?? _topContainer?.GetNodeOrNull<Control>("StarCountContainer");
        _healthBar = playerState.GetNodeOrNull<NHealthBar>("%HealthBar")
            ?? playerState.GetNodeOrNull<NHealthBar>("HealthBar");
        _selectionReticle = playerState.GetNodeOrNull<Control>("SelectionReticle")
            ?? playerState.GetNodeOrNull<Control>("%SelectionReticle");
        _reserveStarSlot = playerState.Player?.Character is Regent
            || (_starContainer != null && GodotObject.IsInstanceValid(_starContainer) && _starContainer.Visible);

        Vector2 nativeMinimum = playerState.CustomMinimumSize;
        _baseMinSize = nativeMinimum.Y < 24f ? new Vector2(nativeMinimum.X, 64f) : nativeMinimum;
        RefreshHeaderHeight();
        _applyClamp = Callable.From(ApplyClampedHitboxAndReticleDeferred);
    }

    internal float HeaderHeight { get; private set; } = 64f;

    internal float BaseMinimumHeight => _baseMinSize.Y;

    internal bool IsAttached => !_disposed && GodotObject.IsInstanceValid(_playerState) && _playerState.IsInsideTree();

    internal bool Matches(NMultiplayerPlayerState playerState) => ReferenceEquals(_playerState, playerState);

    internal void Mount(Control control) => _playerState.AddChild(control);

    internal float ToGlobalX(float localX) => _playerState.GlobalPosition.X + localX;

    // The combat header reserves a non-interactive gap immediately before the coins.
    // Drawing in that gap leaves all native measurements and hitboxes unchanged.
    internal Vector2? MarkSignalCenter(Control bar)
    {
        if (!IsAttached || !_playerState.IsVisibleInTree() || !GodotObject.IsInstanceValid(bar)) return null;
        float x = bar.Position.X - 20f;
        if (x < 40f) return null;
        return _playerState.GetGlobalTransform() * new Vector2(x, bar.Position.Y + Math.Max(14f, bar.Size.Y / 2f));
    }

    internal float GetRowSeparation(float fallback)
        => _playerState.GetParent() is BoxContainer box ? box.GetThemeConstant("separation") : fallback;

    internal void WatchHeaderResize(Action refresh)
    {
        if (_topContainer != null && GodotObject.IsInstanceValid(_topContainer) && _headerResized == null)
        {
            Callable callback = Callable.From(refresh);
            if (_topContainer.Connect(Control.SignalName.Resized, callback) == Error.Ok)
            {
                _headerResized = callback;
            }
        }
    }

    internal void RefreshHeaderHeight() => HeaderHeight = ResolveHeaderHeight();

    internal Vector2 ResolveResourceBarPosition(Control resourceBar)
    {
        float reservedTopRight = ResolveReservedTopRightEdge(resourceBar);
        float barHeight = resourceBar.GetCombinedMinimumSize().Y;
        if (!float.IsFinite(barHeight) || barHeight <= 0f)
        {
            barHeight = 30f;
        }

        float topPosY = 6f;
        float topHeight = 32f;
        if (_topContainer != null && GodotObject.IsInstanceValid(_topContainer))
        {
            topPosY = _topContainer.Position.Y;
            float minTopHeight = _topContainer.GetCombinedMinimumSize().Y;
            if (float.IsFinite(minTopHeight) && minTopHeight > topHeight)
            {
                topHeight = minTopHeight;
            }
        }

        float barY = topPosY + Math.Max(0f, (topHeight - barHeight) * 0.5f);
        return new Vector2(MathF.Round(reservedTopRight + ResourceBarGapRight), MathF.Round(barY));
    }

    internal void SetMinimumHeight(float height)
    {
        Vector2 minimum = new(_baseMinSize.X, height);
        if (!_playerState.CustomMinimumSize.IsEqualApprox(minimum))
        {
            _playerState.CustomMinimumSize = minimum;
        }

        ClampHitboxToHeader();
    }

    internal void SetRaised(bool raised)
    {
        if (IsAttached)
        {
            _playerState.ZIndex = raised ? 5 : 0;
        }
    }

    internal void ClampHitboxToHeader()
    {
        if (IsAttached)
        {
            // Run after vanilla UpdateSelectionReticleWidth's queued writes.
            _applyClamp.CallDeferred();
        }
    }

    private void ApplyClampedHitboxAndReticleDeferred()
    {
        if (!IsAttached)
        {
            return;
        }

        float headerHeight = HeaderHeight;
        float maxNativeWidth = ResolveNativeHeaderRightEdge(resourceBar: null) + 6f;
        Control? hitbox = _playerState.Hitbox ?? _playerState.GetNodeOrNull<Control>("Hitbox");

        if (hitbox != null && GodotObject.IsInstanceValid(hitbox))
        {
            float width = hitbox.Size.X;
            float targetWidth = width > 1f ? Math.Min(width, maxNativeWidth) : maxNativeWidth;
            hitbox.Size = new Vector2(targetWidth, headerHeight);
        }

        if (_selectionReticle != null && GodotObject.IsInstanceValid(_selectionReticle))
        {
            // The reticle must not stretch across the card tray.
            if (!Mathf.IsZeroApprox(_selectionReticle.AnchorBottom))
            {
                _selectionReticle.AnchorBottom = 0f;
            }
            _selectionReticle.OffsetTop = 0f;
            _selectionReticle.OffsetBottom = headerHeight;
            float width = _selectionReticle.Size.X;
            float targetWidth = width > 1f ? Math.Min(width, maxNativeWidth + 6f) : maxNativeWidth;
            _selectionReticle.Size = new Vector2(targetWidth, headerHeight);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        if (_headerResized is { } callback && GodotObject.IsInstanceValid(_topContainer)
            && _topContainer!.IsConnected(Control.SignalName.Resized, callback))
        {
            _topContainer.Disconnect(Control.SignalName.Resized, callback);
        }

        if (GodotObject.IsInstanceValid(_playerState))
        {
            _playerState.ZIndex = 0;
            _playerState.CustomMinimumSize = _baseMinSize;
        }
    }

    private float GetMaxAllowedRightEdge()
    {
        if (_playerState.IsInsideTree())
        {
            Rect2 visibleRect = _playerState.GetCanvasTransform().AffineInverse() * _playerState.GetViewportRect();
            if (visibleRect.Size.X > 100f)
            {
                return Math.Max(640f, visibleRect.Size.X * 0.50f);
            }
        }

        return 840f;
    }

    /// <summary>
    /// Computes a deterministic, monotonically locked right edge for TopInfoContainer by reserving
    /// the full widths of native header icons (Nameplate, Energy, Card, optional Star, Spacers, Location)
    /// from GetCombinedMinimumSize() rather than transient child.Visible / child.Position.X states.
    /// This guarantees the Gold icon and Potions never shift horizontally at scene transitions
    /// (e.g. when LocationContainer fades out after 0.4s or Energy/Card containers toggle).
    /// </summary>
    private float ResolveReservedTopRightEdge(Control? resourceBar)
    {
        float maxAllowedRight = GetMaxAllowedRightEdge();

        if (_starContainer != null && GodotObject.IsInstanceValid(_starContainer) && _starContainer.Visible)
        {
            _reserveStarSlot = true;
        }

        float reservedRight = 150f;
        if (_topContainer != null && GodotObject.IsInstanceValid(_topContainer) && _topContainer.IsInsideTree())
        {
            float containerLocalX = _topContainer.Position.X;
            float separation = Math.Max(0f, _topContainer.GetThemeConstant("separation"));
            float totalWidth = 0f;
            int includedCount = 0;

            foreach (Control child in _topContainer.GetChildren().OfType<Control>())
            {
                if (ReferenceEquals(child, resourceBar))
                {
                    continue;
                }

                string childName = child.Name;
                bool alwaysReserve = childName is "NameplateLabel"
                    or "Spacer1"
                    or "EnergyCountContainer"
                    or "CardCountContainer"
                    or "Spacer2"
                    or "LocationContainer";
                bool reserveStar = _reserveStarSlot && childName == "StarCountContainer";

                if (!alwaysReserve && !reserveStar && !child.Visible)
                {
                    continue;
                }

                float width = child.GetCombinedMinimumSize().X;
                if (!float.IsFinite(width) || width <= 0f)
                {
                    continue;
                }

                width = Math.Min(width, maxAllowedRight);

                if (includedCount > 0)
                {
                    totalWidth += separation;
                }

                totalWidth += width;
                includedCount++;
            }

            float right = containerLocalX + totalWidth;
            if (float.IsFinite(right))
            {
                reservedRight = Math.Clamp(right, 150f, maxAllowedRight);
            }
        }

        if (reservedRight > _lockedResourceBarRightEdge)
        {
            _lockedResourceBarRightEdge = reservedRight;
        }

        return _lockedResourceBarRightEdge > 0f ? _lockedResourceBarRightEdge : reservedRight;
    }

    private float ResolveNativeTopRightEdge(Control? resourceBar)
    {
        float maxAllowedRight = GetMaxAllowedRightEdge();
        float maxRight = 150f;

        if (_topContainer != null && GodotObject.IsInstanceValid(_topContainer) && _topContainer.IsInsideTree())
        {
            float containerLocalX = _topContainer.Position.X;
            float separation = Math.Max(0f, _topContainer.GetThemeConstant("separation"));
            float totalWidth = 0f;
            int visibleCount = 0;

            foreach (Control child in _topContainer.GetChildren().OfType<Control>())
            {
                if (!child.Visible || ReferenceEquals(child, resourceBar))
                {
                    continue;
                }

                float width = child.GetCombinedMinimumSize().X;
                if (!float.IsFinite(width) || width <= 0f)
                {
                    continue;
                }

                width = Math.Min(width, maxAllowedRight);

                if (visibleCount > 0)
                {
                    totalWidth += separation;
                }

                totalWidth += width;
                visibleCount++;
            }

            float right = containerLocalX + totalWidth;
            if (float.IsFinite(right) && right > maxRight)
            {
                maxRight = Math.Min(right, maxAllowedRight);
            }
        }

        return maxRight;
    }

    private float ResolveNativeHeaderRightEdge(Control? resourceBar)
    {
        float maxAllowedRight = GetMaxAllowedRightEdge();
        float maxRight = Math.Max(190f, ResolveNativeTopRightEdge(resourceBar));

        Control? hpBarBox = _healthBar?.HpBarContainer ?? _healthBar;
        if (hpBarBox != null && GodotObject.IsInstanceValid(hpBarBox) && hpBarBox.IsInsideTree())
        {
            float hpWidth = hpBarBox.Size.X;
            if (float.IsFinite(hpWidth) && hpWidth > 0f)
            {
                float hpRight = hpBarBox.GlobalPosition.X - _playerState.GlobalPosition.X + hpWidth;
                if (float.IsFinite(hpRight) && hpRight > maxRight)
                {
                    maxRight = Math.Min(hpRight, maxAllowedRight);
                }
            }
        }

        return maxRight;
    }

    internal float ResolvePlayerInfoRightEdge(Control? resourceBar, float barRequiredWidth)
    {
        float maxAllowedRight = GetMaxAllowedRightEdge();
        float maxRight = ResolveNativeHeaderRightEdge(resourceBar);

        if (resourceBar != null && GodotObject.IsInstanceValid(resourceBar) && resourceBar.Visible)
        {
            if (float.IsFinite(barRequiredWidth) && barRequiredWidth > 0f)
            {
                float barRight = resourceBar.Position.X + barRequiredWidth;
                if (float.IsFinite(barRight) && barRight > maxRight)
                {
                    maxRight = Math.Min(barRight, maxAllowedRight);
                }
            }
        }

        return maxRight;
    }

    private float ResolveHeaderHeight()
    {
        float baseHeight = _baseMinSize.Y is > 24f and < 100f ? _baseMinSize.Y : 64f;
        float maxBottom = baseHeight;

        // Measure only HpBarContainer (fixed height ~15-16px), NEVER _healthBar.Size.Y which stretches with anchor_bottom=1.0
        Control? hpBarContainer = _healthBar?.HpBarContainer;
        if (hpBarContainer != null && GodotObject.IsInstanceValid(hpBarContainer) && hpBarContainer.IsInsideTree())
        {
            float hpHeight = hpBarContainer.Size.Y;
            if (hpHeight is > 4f and < 48f)
            {
                float hbBottom = hpBarContainer.GlobalPosition.Y - _playerState.GlobalPosition.Y + hpHeight + 6f;
                if (hbBottom is > 24f and < 96f)
                {
                    maxBottom = Math.Max(maxBottom, hbBottom);
                }
            }
        }

        return Math.Clamp(maxBottom, 64f, 84f);
    }
}
