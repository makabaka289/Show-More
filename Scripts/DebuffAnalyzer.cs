using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Afflictions;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;

namespace CardReminder.Scripts;

public enum DebuffCategory
{
    CardAffliction = -1,
    Other = 0,
    Doom = 1,
    Poison = 2,
    Weak = 3,
    Vulnerable = 4
}

public sealed record DebuffInfo(
    string PowerId,
    string DisplayName,
    Texture2D? Icon,
    Color HighlightColor,
    DebuffCategory Category,
    PowerModel? CanonicalPower,
    bool IsCardAffliction = false);

public sealed record CardDebuffAnalysis(
    IReadOnlyList<DebuffInfo> Debuffs,
    Color? PrimaryHighlightColor)
{
    public static readonly CardDebuffAnalysis None = new(Array.Empty<DebuffInfo>(), null);

    public bool HasAnyDebuff => Debuffs.Count > 0;

    public bool HasEnemyDebuff => PrimaryHighlightColor.HasValue;
}

public sealed record TeammateDebuffSummary(
    Player Player,
    string PlayerName,
    IReadOnlyList<DebuffInfo> Debuffs,
    IReadOnlyList<CardModel> DebuffCards);

internal static class DebuffAnalyzer
{
    private const string MissingPowerIconPath = "res://images/powers/missing_power.png";

    // 淡红色：易伤高亮外框
    public static readonly Color VulnerableColor = new(1.0f, 0.50f, 0.50f, 0.96f);
    // 淡绿色：虚弱高亮外框
    public static readonly Color WeakColor = new(0.54f, 0.96f, 0.64f, 0.96f);
    // 翠绿色：中毒高亮外框
    public static readonly Color PoisonColor = new(0.32f, 0.90f, 0.48f, 0.96f);
    // 淡紫色：灾厄高亮外框
    public static readonly Color DoomColor = new(0.80f, 0.58f, 1.0f, 0.96f);
    // 淡橙色：其他敌方减益高亮外框
    public static readonly Color OtherDebuffColor = new(1.0f, 0.74f, 0.44f, 0.96f);
    // 紫红色：敌方施加在卡牌上的异常（Affliction）角标边框
    public static readonly Color CardAfflictionColor = new(0.92f, 0.50f, 0.88f, 0.96f);

    private static Dictionary<string, PowerModel>? _powersById;
    private static Dictionary<Type, PowerModel>? _powersByType;
    private static Dictionary<string, AfflictionModel>? _afflictionsById;
    private static Texture2D? _cachedMissingPowerIcon;

    public static CardDebuffAnalysis AnalyzeCard(CardModel? card)
    {
        if (card == null)
        {
            return CardDebuffAnalysis.None;
        }

        EnsureModelCaches();

        var found = new Dictionary<string, DebuffInfo>(StringComparer.OrdinalIgnoreCase);

        // 0. Check enemy-applied card Affliction (e.g. Bound, Entangled, Galvanized, Hexed, Ringing, Smog, Tainted)
        // on ANY card (even non-enemy-targeting skills/powers) so it always resolves its official icon.
        try
        {
            if (card.Affliction is { } affliction)
            {
                AddAfflictionDebuff(found, affliction);
            }
        }
        catch (Exception ex)
        {
            Entry.Logger.Warn($"[DebuffAnalyzer] Affliction inspection failed for {card.Id}: {ex.Message}");
        }

        if (TargetsEnemy(card.TargetType))
        {
            // 1. Check HoverTips (captures Shockwave, Bash, Neutralize, Terror, Trip, Blind, modded cards, etc.)
            try
            {
                foreach (IHoverTip tip in card.HoverTips)
                {
                    if (tip is not HoverTip hoverTip || !hoverTip.IsDebuff)
                    {
                        continue;
                    }

                    // Skip affliction HoverTips already handled above (or map them to their affliction icon)
                    if (ResolveAfflictionById(hoverTip.Id) is { } tipAffliction)
                    {
                        AddAfflictionDebuff(found, tipAffliction);
                        continue;
                    }

                    PowerModel? power = ResolvePowerById(hoverTip.Id);
                    if (power != null)
                    {
                        AddDebuff(found, power, hoverTip.Icon, hoverTip.Title);
                    }
                    else
                    {
                        string key = !string.IsNullOrWhiteSpace(hoverTip.Id)
                            ? hoverTip.Id
                            : (!string.IsNullOrWhiteSpace(hoverTip.Title) ? hoverTip.Title : "UNKNOWN_DEBUFF");
                        if (!found.ContainsKey(key))
                        {
                            Texture2D? icon = hoverTip.Icon
                                ?? TryResolveIconByIdHint(hoverTip.Id)
                                ?? ResolveMissingDebuffIcon();
                            found[key] = new DebuffInfo(
                                PowerId: key,
                                DisplayName: string.IsNullOrWhiteSpace(hoverTip.Title) ? key : hoverTip.Title,
                                Icon: icon,
                                HighlightColor: OtherDebuffColor,
                                Category: DebuffCategory.Other,
                                CanonicalPower: null,
                                IsCardAffliction: false);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Entry.Logger.Warn($"[DebuffAnalyzer] HoverTips inspection failed for {card.Id}: {ex.Message}");
            }

            // 2. Check DynamicVars for PowerVar<T> (including negative StrengthPower like Disarm / Piercing Wail)
            try
            {
                foreach (DynamicVar dynVar in card.DynamicVars.Values)
                {
                    Type varType = dynVar.GetType();
                    if (!TryGetPowerVarType(varType, out Type? powerType) || powerType == null)
                    {
                        continue;
                    }

                    PowerModel? power = ResolvePowerByType(powerType);
                    if (power == null)
                    {
                        continue;
                    }

                    bool isDebuff = power.Type == PowerType.Debuff
                        || (power is StrengthPower && dynVar.BaseValue < 0m)
                        || (power.AllowNegative && dynVar.BaseValue < 0m);

                    if (isDebuff)
                    {
                        AddDebuff(found, power, null, null);
                    }
                }
            }
            catch (Exception ex)
            {
                Entry.Logger.Warn($"[DebuffAnalyzer] DynamicVars inspection failed for {card.Id}: {ex.Message}");
            }
        }

        if (found.Count == 0)
        {
            return CardDebuffAnalysis.None;
        }

        List<DebuffInfo> ordered = found.Values
            .OrderByDescending(static d => (int)d.Category)
            .ThenBy(static d => d.PowerId, StringComparer.Ordinal)
            .ToList();

        Color? primaryEnemyDebuffColor = null;
        foreach (DebuffInfo info in ordered)
        {
            if (!info.IsCardAffliction)
            {
                primaryEnemyDebuffColor = info.HighlightColor;
                break;
            }
        }

        return new CardDebuffAnalysis(ordered, primaryEnemyDebuffColor);
    }

    public static List<TeammateDebuffSummary> CollectTeammateDebuffs(
        ICombatState combatState,
        Player localPlayer,
        Creature? targetEnemy,
        bool onlyPlayable,
        CardModel? playedCard = null)
    {
        var results = new List<TeammateDebuffSummary>();

        bool isNonEnemyNonAttackCard = playedCard != null
            && playedCard.Type != CardType.Attack
            && !TargetsEnemy(playedCard.TargetType);

        List<Creature> enemyScope = combatState.HittableEnemies
            .Where(enemy => enemy.IsAlive && (targetEnemy is not { IsEnemy: true } || ReferenceEquals(enemy, targetEnemy)))
            .ToList();
        if (enemyScope.Count == 0)
        {
            return results;
        }

        bool playedCardAppliesVulnerable = playedCard is { TargetType: TargetType.AnyEnemy or TargetType.AllEnemies }
            && AnalyzeCard(playedCard).Debuffs.Any(debuff => debuff.Category == DebuffCategory.Vulnerable);

        foreach (Player teammate in combatState.Players)
        {
            if (teammate == localPlayer || !teammate.Creature.IsAlive)
            {
                continue;
            }

            if (IsPlayerDisconnected(teammate))
            {
                continue;
            }

            if (CombatManager.Instance.IsPlayerReadyToEndTurn(teammate))
            {
                continue;
            }

            PlayerCombatState? pcs = teammate.PlayerCombatState;
            if (pcs == null || pcs.Hand.IsEmpty)
            {
                continue;
            }

            var teammateDebuffs = new Dictionary<string, DebuffInfo>(StringComparer.OrdinalIgnoreCase);
            var debuffCards = new List<CardModel>();

            foreach (CardModel card in pcs.Hand.Cards)
            {
                if (onlyPlayable && !IsCardLikelyPlayableByTeammate(pcs, card))
                {
                    continue;
                }

                CardDebuffAnalysis analysis = AnalyzeCard(card);
                if (!analysis.HasEnemyDebuff)
                {
                    continue;
                }

                bool cardAdded = false;
                foreach (DebuffInfo debuff in analysis.Debuffs)
                {
                    if (debuff.IsCardAffliction)
                    {
                        continue;
                    }

                    // Skip Vulnerable advice for support cards and plays that already supply it.
                    if (debuff.Category == DebuffCategory.Vulnerable && (isNonEnemyNonAttackCard || playedCardAppliesVulnerable))
                    {
                        continue;
                    }

                    // For duration debuffs (Vulnerable/Weak), skip only if every enemy in scope already has it.
                    if (ShouldSkipBecauseAlreadyApplied(debuff, enemyScope)
                        || !MeetsAdditionalReminderConditions(localPlayer, teammate, playedCard, card, debuff, enemyScope))
                    {
                        continue;
                    }

                    if (!teammateDebuffs.ContainsKey(debuff.PowerId))
                    {
                        teammateDebuffs[debuff.PowerId] = debuff;
                    }

                    if (!cardAdded)
                    {
                        debuffCards.Add(card);
                        cardAdded = true;
                    }
                }
            }

            if (teammateDebuffs.Count == 0)
            {
                continue;
            }

            List<DebuffInfo> ordered = teammateDebuffs.Values
                .OrderByDescending(static d => (int)d.Category)
                .ThenBy(static d => d.DisplayName, StringComparer.Ordinal)
                .ToList();

            string name = GetPlayerDisplayName(teammate);
            results.Add(new TeammateDebuffSummary(teammate, name, ordered, debuffCards));
        }

        return results;
    }

    public static bool IsPlayerDisconnected(Player player)
    {
        try
        {
            if (RunManager.Instance is { } runManager
                && !runManager.IsSingleplayerOrFakeMultiplayer
                && runManager.RunLobby is { } lobby)
            {
                return !lobby.PlayerIds.Contains(player.NetId);
            }
        }
        catch
        {
            // Fall back to assuming connected if lobby state is unavailable.
        }

        return false;
    }

    public static string GetPlayerDisplayName(Player player)
    {
        try
        {
            var netService = RunManager.Instance?.NetService;
            if (netService != null)
            {
                string raw = PlatformUtil.GetPlayerNameRaw(netService.Platform, player.NetId);
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    return raw;
                }
            }
        }
        catch
        {
            // Fall back to NetId below.
        }

        return player.NetId.ToString();
    }

    private static bool TargetsEnemy(TargetType targetType)
    {
        return targetType is TargetType.AnyEnemy or TargetType.AllEnemies or TargetType.RandomEnemy;
    }

    private static bool IsCardLikelyPlayableByTeammate(PlayerCombatState pcs, CardModel card)
    {
        if (card.EnergyCost.CostsX && !card.IsUpgraded && pcs.Energy <= 0)
        {
            // Unupgraded X-cost debuff cards (e.g. Malaise) apply 0 debuff stacks at 0 energy.
            return false;
        }

        try
        {
            return card.CanPlay();
        }
        catch
        {
            if (card.Keywords.Contains(CardKeyword.Unplayable))
            {
                return false;
            }

            return pcs.HasEnoughResourcesFor(card, out _);
        }
    }

    // Reserved for confirmed rules for Weak, Poison, Doom and similar effects.
    private static bool MeetsAdditionalReminderConditions(
        Player localPlayer, Player teammate, CardModel? playedCard, CardModel debuffCard,
        DebuffInfo debuff, IReadOnlyList<Creature> enemies) => true;

    private static bool ShouldSkipBecauseAlreadyApplied(DebuffInfo debuff, List<Creature> enemies)
    {
        if (enemies.Count == 0 || debuff.CanonicalPower == null)
        {
            return false;
        }

        // Stackable damage/stat debuffs (Poison, Doom, Strength down) are always worth reminding.
        if (debuff.Category is not (DebuffCategory.Vulnerable or DebuffCategory.Weak))
        {
            return false;
        }

        // If at least one enemy in scope does NOT have this debuff yet, remind!
        return enemies.All(e => e.Powers.Any(p => p.Id == debuff.CanonicalPower.Id && p.Amount > 0));
    }

    public static Texture2D? ResolveMissingDebuffIcon()
    {
        if (_cachedMissingPowerIcon != null && GodotObject.IsInstanceValid(_cachedMissingPowerIcon))
        {
            return _cachedMissingPowerIcon;
        }

        if (ResourceLoader.Exists(MissingPowerIconPath))
        {
            _cachedMissingPowerIcon = ResourceLoader.Load<Texture2D>(MissingPowerIconPath, null, ResourceLoader.CacheMode.Reuse);
        }

        return _cachedMissingPowerIcon;
    }

    private static void AddAfflictionDebuff(
        Dictionary<string, DebuffInfo> found,
        AfflictionModel affliction)
    {
        string key = affliction.Id.ToString();
        if (found.ContainsKey(key))
        {
            return;
        }

        PowerModel? mappedPower = ResolveAfflictionPower(affliction);
        Texture2D? icon = mappedPower != null
            ? ResolvePowerIcon(mappedPower, null)
            : TryResolveIconByIdHint(affliction.Id.Entry) ?? ResolveMissingDebuffIcon();

        string title;
        try
        {
            title = affliction.Title.GetFormattedText();
            if (string.IsNullOrWhiteSpace(title))
            {
                title = affliction.Id.Entry;
            }
        }
        catch
        {
            title = affliction.Id.Entry;
        }

        found[key] = new DebuffInfo(
            PowerId: key,
            DisplayName: title,
            Icon: icon,
            HighlightColor: CardAfflictionColor,
            Category: DebuffCategory.CardAffliction,
            CanonicalPower: mappedPower,
            IsCardAffliction: true);
    }

    private static PowerModel? ResolveAfflictionPower(AfflictionModel affliction)
    {
        try
        {
            PowerModel? direct = affliction switch
            {
                Bound => ModelDb.Power<ChainsOfBindingPower>(),
                Entangled => ModelDb.Power<TangledPower>(),
                Galvanized => ModelDb.Power<GalvanicPower>(),
                Hexed => ModelDb.Power<HexPower>(),
                Ringing => ModelDb.Power<RingingPower>(),
                Smog => ModelDb.Power<SmoggyPower>(),
                Tainted => ModelDb.Power<TaintedPower>(),
                _ => null
            };
            if (direct != null)
            {
                return direct;
            }
        }
        catch
        {
            // Fall through to ID-based lookup below.
        }

        string entry = affliction.Id.Entry;
        if (!string.IsNullOrWhiteSpace(entry))
        {
            if (ResolvePowerById($"POWER.{entry}_POWER") is { } bySuffixed)
            {
                return bySuffixed;
            }

            if (ResolvePowerById($"POWER.{entry}") is { } byDirect)
            {
                return byDirect;
            }
        }

        return null;
    }

    private static void AddDebuff(
        Dictionary<string, DebuffInfo> found,
        PowerModel power,
        Texture2D? fallbackIcon,
        string? fallbackTitle)
    {
        string key = power.Id.ToString();
        if (found.ContainsKey(key))
        {
            return;
        }

        Texture2D? icon = ResolvePowerIcon(power, fallbackIcon);

        string title;
        try
        {
            title = ShowMoreText.PowerName(power.Title, power.Id.Entry);
            if (string.IsNullOrWhiteSpace(title))
            {
                title = fallbackTitle ?? power.Id.Entry;
            }
        }
        catch
        {
            title = fallbackTitle ?? power.Id.Entry;
        }

        (DebuffCategory category, Color color) = ClassifyPower(power);
        found[key] = new DebuffInfo(key, title, icon, color, category, power, IsCardAffliction: false);
    }

    private static Texture2D? ResolvePowerIcon(PowerModel power, Texture2D? fallbackIcon)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(power.PackedIconPath) && ResourceLoader.Exists(power.PackedIconPath))
            {
                Texture2D? packed = power.Icon;
                if (packed != null)
                {
                    return packed;
                }
            }
        }
        catch
        {
            // Fall through to fallback / BigIcon.
        }

        if (fallbackIcon != null)
        {
            return fallbackIcon;
        }

        try
        {
            Texture2D? big = power.BigIcon;
            if (big != null)
            {
                return big;
            }
        }
        catch
        {
            // Fall through to missing icon.
        }

        return ResolveMissingDebuffIcon();
    }

    private static Texture2D? TryResolveIconByIdHint(string? idHint)
    {
        if (string.IsNullOrWhiteSpace(idHint))
        {
            return null;
        }

        string entry = idHint.Contains('.') ? idHint[(idHint.LastIndexOf('.') + 1)..] : idHint;
        if (string.IsNullOrWhiteSpace(entry))
        {
            return null;
        }

        if (ResolvePowerById($"POWER.{entry}") is { } directPower)
        {
            return ResolvePowerIcon(directPower, null);
        }

        if (ResolvePowerById($"POWER.{entry}_POWER") is { } suffixedPower)
        {
            return ResolvePowerIcon(suffixedPower, null);
        }

        string slug = entry.ToLowerInvariant();
        string[] candidatePaths =
        [
            $"res://images/atlases/power_atlas.sprites/{slug}.tres",
            $"res://images/atlases/power_atlas.sprites/{slug}_power.tres",
            $"res://images/powers/{slug}.png",
            $"res://images/powers/{slug}_power.png"
        ];

        foreach (string path in candidatePaths)
        {
            if (ResourceLoader.Exists(path))
            {
                Texture2D? loaded = ResourceLoader.Load<Texture2D>(path, null, ResourceLoader.CacheMode.Reuse);
                if (loaded != null)
                {
                    return loaded;
                }
            }
        }

        return null;
    }

    private static (DebuffCategory Category, Color Color) ClassifyPower(PowerModel power)
    {
        return power switch
        {
            VulnerablePower => (DebuffCategory.Vulnerable, VulnerableColor),
            WeakPower => (DebuffCategory.Weak, WeakColor),
            PoisonPower => (DebuffCategory.Poison, PoisonColor),
            DoomPower => (DebuffCategory.Doom, DoomColor),
            _ => (DebuffCategory.Other, OtherDebuffColor)
        };
    }

    private static bool TryGetPowerVarType(Type varType, out Type? powerType)
    {
        for (Type? current = varType; current != null && current != typeof(object); current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(PowerVar<>))
            {
                powerType = current.GetGenericArguments()[0];
                return true;
            }
        }

        powerType = null;
        return false;
    }

    private static void EnsureModelCaches()
    {
        if (_powersById != null && _powersByType != null && _afflictionsById != null)
        {
            return;
        }

        var byId = new Dictionary<string, PowerModel>(StringComparer.OrdinalIgnoreCase);
        var byType = new Dictionary<Type, PowerModel>();

        foreach (PowerModel power in ModelDb.AllPowers)
        {
            byId[power.Id.ToString()] = power;
            byType[power.GetType()] = power;
        }

        var afflictionsById = new Dictionary<string, AfflictionModel>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (AfflictionModel affliction in ModelDb.DebugAfflictions)
            {
                afflictionsById[affliction.Id.ToString()] = affliction;
            }
        }
        catch (Exception ex)
        {
            Entry.Logger.Warn($"[DebuffAnalyzer] Failed to index afflictions: {ex.Message}");
        }

        _powersById = byId;
        _powersByType = byType;
        _afflictionsById = afflictionsById;
    }

    private static PowerModel? ResolvePowerById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || _powersById == null)
        {
            return null;
        }

        return _powersById.TryGetValue(id, out PowerModel? power) ? power : null;
    }

    private static AfflictionModel? ResolveAfflictionById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || _afflictionsById == null)
        {
            return null;
        }

        return _afflictionsById.TryGetValue(id, out AfflictionModel? affliction) ? affliction : null;
    }

    private static PowerModel? ResolvePowerByType(Type type)
    {
        if (_powersByType == null)
        {
            return null;
        }

        return _powersByType.TryGetValue(type, out PowerModel? power) ? power : null;
    }
}
