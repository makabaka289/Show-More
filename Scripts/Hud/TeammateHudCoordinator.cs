using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;

namespace CardReminder.Scripts;

/// <summary>Batches teammate row updates and measures the team's vertical budget once per refresh.</summary>
internal static class TeammateHudCoordinator
{
    private readonly record struct TeamLayoutBudget(int CardRows, int CompactRows, float AvailableHeight, float RowSeparation);

    private static readonly HashSet<TeammatePlayerStateAttachment> Rows = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<TeammatePlayerStateAttachment> PendingRows = new(ReferenceEqualityComparer.Instance);
    private static readonly CombatSynergyCache<ICombatState> Synergies = new(CardDebuffInspector.ResolveCombatContext);
    private static bool _refreshQueued;
    private static bool _occlusionQueued;

    internal static IReadOnlyCollection<TeammatePlayerStateAttachment> ActiveRows => Rows;

    internal static CombatSynergyContext GetCombatContext(ICombatState? combat)
        => combat == null || Rows.Count == 0
            ? CardDebuffInspector.ResolveCombatContext(combat)
            : Synergies.Get(combat, Engine.GetProcessFrames());

    internal static void Register(TeammatePlayerStateAttachment row)
    {
        if (Rows.Add(row) && Rows.Count == 1)
        {
            RunEventHub.HudOcclusionChanged += OnHudOcclusionChanged;
            ReminderCoordinator.Instance.OverlayVisibilityChanged += OnHudOcclusionChanged;
        }

        row.SetOccluded(MultiplayerHudGuard.IsScreenObscuringHud());
        QueueRefresh(row);
    }

    internal static void Unregister(TeammatePlayerStateAttachment row)
    {
        PendingRows.Remove(row);
        if (Rows.Remove(row) && Rows.Count == 0)
        {
            Synergies.Invalidate();
            RunEventHub.HudOcclusionChanged -= OnHudOcclusionChanged;
            ReminderCoordinator.Instance.OverlayVisibilityChanged -= OnHudOcclusionChanged;
        }
    }

    internal static void QueueRefresh(TeammatePlayerStateAttachment row)
    {
        if (!Rows.Contains(row))
        {
            return;
        }

        // Multiple power changes can arrive between deferred callbacks in the same frame.
        Synergies.Invalidate();
        PendingRows.Add(row);
        if (!_refreshQueued)
        {
            _refreshQueued = true;
            Callable.From(RefreshPendingRows).CallDeferred();
        }
    }

    private static void OnHudOcclusionChanged()
    {
        ApplyOcclusion();
        if (!_occlusionQueued)
        {
            _occlusionQueued = true;
            Callable.From(ApplyDeferredOcclusion).CallDeferred();
        }
    }

    private static void ApplyDeferredOcclusion()
    {
        _occlusionQueued = false;
        ApplyOcclusion();
    }

    private static void ApplyOcclusion()
    {
        if (Rows.Count == 0)
        {
            return;
        }

        bool obscured = MultiplayerHudGuard.IsScreenObscuringHud();
        foreach (TeammatePlayerStateAttachment row in Rows)
        {
            row.SetOccluded(obscured);
        }
    }

    private static void RefreshPendingRows()
    {
        _refreshQueued = false;
        if (PendingRows.Count == 0)
        {
            return;
        }

        TeammatePlayerStateAttachment[] pending = PendingRows.ToArray();
        PendingRows.Clear();
        bool obscured = MultiplayerHudGuard.IsScreenObscuringHud();
        bool inCombat = CombatManager.Instance.IsInProgress;
        bool showOwnCards = CardReminderSettings.ShowOwnHandCards;
        bool showTeammateCards = CardReminderSettings.ShowTeammateHandCards;
        float userScale = CardReminderSettings.CardScale;
        var budgets = new Dictionary<ICombatState, TeamLayoutBudget>(ReferenceEqualityComparer.Instance);

        foreach (TeammatePlayerStateAttachment row in pending)
        {
            if (!Rows.Contains(row) || row.Player is not { } player || row.Vanilla is not { IsAttached: true } vanilla)
            {
                continue;
            }

            float effectiveScale = userScale;
            if (inCombat && player.Creature?.CombatState is { } combat && combat.Players.Count > 2)
            {
                if (!budgets.TryGetValue(combat, out TeamLayoutBudget budget))
                {
                    budget = MeasureTeamLayout(combat, showOwnCards, showTeammateCards);
                    budgets.Add(combat, budget);
                }

                // Count the party, not the visible trays. Hiding your own row or losing a
                // teammate mid-fight should not resize the remaining cards.
                float partyScale = HudCardScale.ForPartySize(userScale, combat.Players.Count);
                effectiveScale = ComputeEffectiveCardScale(budget, vanilla, partyScale);
            }

            bool showCards = inCombat && ShouldShowCards(player, showOwnCards, showTeammateCards);
            row.SetOccluded(obscured);
            row.Refresh(showCards, effectiveScale, showCards ? GetCombatContext(player.Creature?.CombatState) : default);
        }
    }

    private static bool ShouldShowCards(Player player, bool showOwnCards, bool showTeammateCards)
        => player.Creature is not { IsAlive: false } && (LocalContext.IsMe(player) ? showOwnCards : showTeammateCards);

    private static TeamLayoutBudget MeasureTeamLayout(ICombatState combat, bool showOwnCards, bool showTeammateCards)
    {
        int cardRows = combat.Players.Count(player => ShouldShowCards(player, showOwnCards, showTeammateCards));
        if (cardRows < 3 || NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer is not { } container
            || !GodotObject.IsInstanceValid(container) || !container.IsInsideTree())
        {
            return default;
        }

        Rect2 visibleRect = container.GetCanvasTransform().AffineInverse() * container.GetViewportRect();
        float bottomSafeArea = Math.Max(230f, visibleRect.Size.Y * 0.235f);
        float containerTopY = Math.Max(visibleRect.Position.Y + 80f, container.GlobalPosition.Y);
        float availableHeight = visibleRect.End.Y - bottomSafeArea - containerTopY;
        return new TeamLayoutBudget(cardRows, combat.Players.Count - cardRows, availableHeight,
            container.GetThemeConstant("separation"));
    }

    private static float ComputeEffectiveCardScale(TeamLayoutBudget budget, VanillaPlayerStateAdapter vanilla, float userScale)
        => budget.CardRows == 0
            ? userScale
            : HudCardScale.ComputeEffectiveScale(userScale, budget.CardRows, budget.CompactRows, budget.AvailableHeight,
                vanilla.GetRowSeparation(budget.RowSeparation), vanilla.BaseMinimumHeight, NCard.defaultSize.Y);
}
