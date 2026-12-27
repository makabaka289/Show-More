using Godot;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace CardReminder.Scripts;

public sealed record DebuffInfo(
    string PowerId,
    string DisplayName,
    Texture2D? Icon,
    Color HighlightColor,
    DebuffCategory Category,
    PowerModel? CanonicalPower,
    bool IsCardAffliction = false,
    EffectKind Kind = EffectKind.EnemyDebuff);

public sealed record CardDebuffAnalysis(
    IReadOnlyList<DebuffInfo> Debuffs,
    Color? PrimaryHighlightColor)
{
    public static readonly CardDebuffAnalysis None = new(Array.Empty<DebuffInfo>(), null);

    public bool HasAnyDebuff => Debuffs.Count > 0;

    public bool HasEnemyDebuff => PrimaryHighlightColor.HasValue;

    public bool HasSynergyEffect => PrimaryHighlightColor.HasValue;
}

public sealed record TeammateDebuffSummary(
    Player Player,
    string PlayerName,
    IReadOnlyList<DebuffInfo> Debuffs,
    IReadOnlyList<CardModel> DebuffCards)
{
    internal HandCombo? Missed { get; init; }
}
