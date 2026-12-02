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

namespace CardReminder.Scripts;

internal static class CardDebuffInspector
{
    private static Dictionary<string, PowerModel>? _powersById;
    private static Dictionary<Type, PowerModel>? _powersByType;
    private static Dictionary<string, AfflictionModel>? _afflictionsById;

    public static CombatSynergyContext ResolveCombatContext(ICombatState? combatState)
    {
        if (combatState == null)
        {
            return default;
        }

        bool anyTracking = false;
        foreach (Player player in combatState.Players)
        {
            if (player.Creature is not { IsAlive: true } creature)
            {
                continue;
            }

            if (creature.Powers.Any(static power => power is TrackingPower { Amount: > 0 }
                || (power.Amount > 0 && string.Equals(power.Id.ToString(), SynergyCatalog.TrackingPowerId, StringComparison.OrdinalIgnoreCase))))
            {
                anyTracking = true;
                break;
            }
        }

        return new CombatSynergyContext(anyTracking);
    }

    public static PlayedCardFacts? BuildPlayedCardFacts(CardModel? card, CombatSynergyContext? combatContext = null)
    {
        if (card == null)
        {
            return null;
        }

        bool isAttack = card.Type == CardType.Attack;
        bool isSkill = card.Type == CardType.Skill;
        bool targetsEnemy = TargetsEnemy(card.TargetType);
        bool targetsSingleEnemy = card.TargetType == TargetType.AnyEnemy;
        bool grantsCardBlock = GrantsCardBlock(card);
        bool costsX = card.EnergyCost.CostsX;
        int resolvedEnergyCost;
        try
        {
            resolvedEnergyCost = card.EnergyCost.GetResolved();
        }
        catch
        {
            resolvedEnergyCost = card.EnergyCost.Canonical;
        }

        HashSet<string>? appliedPowerIds = null;
        if (card.TargetType is TargetType.AnyEnemy or TargetType.AllEnemies)
        {
            CardDebuffAnalysis playedAnalysis = AnalyzeCard(card, combatContext);
            if (playedAnalysis.HasSynergyEffect)
            {
                appliedPowerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (DebuffInfo effect in playedAnalysis.Debuffs)
                {
                    if (!effect.IsCardAffliction)
                    {
                        appliedPowerIds.Add(effect.PowerId);
                    }
                }
            }
        }

        return new PlayedCardFacts(
            IsAttack: isAttack,
            IsSkill: isSkill,
            TargetsEnemy: targetsEnemy,
            TargetsSingleEnemy: targetsSingleEnemy,
            GrantsCardBlock: grantsCardBlock,
            CostsX: costsX,
            ResolvedEnergyCost: resolvedEnergyCost,
            AppliedPowerIds: appliedPowerIds);
    }

    public static CardDebuffAnalysis AnalyzeCard(CardModel? card, CombatSynergyContext? combatContext = null)
    {
        if (card == null)
        {
            return CardDebuffAnalysis.None;
        }

        EnsureModelCaches();

        CombatSynergyContext context = combatContext ?? ResolveCombatContext(card.CombatState ?? card.Owner?.Creature?.CombatState);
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
            Entry.Logger.Warn($"[CardDebuffInspector] Affliction inspection failed for {card.Id}: {ex.Message}");
        }

        // 1. Check declarative multiplayer synergy catalog mappings (Coordinate, Blaze, Knockdown, Tag Team,
        // Flanking, Concoct, One for All, Enrapture, Yoga, and future expansions).
        try
        {
            if (SynergyCatalog.TryGetCardPowerIds(card.Id.ToString(), out IReadOnlyList<string> mappedPowerIds))
            {
                foreach (string powerId in mappedPowerIds)
                {
                    if (SynergyCatalog.TryGetRule(powerId, out SynergyRuleSpec spec)
                        && ReminderRuleLogic.MatchesCombatCondition(spec.CombatCondition, context))
                    {
                        AddSynergySpecEffect(found, spec, fallbackIcon: null, fallbackTitle: null);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Entry.Logger.Warn($"[CardDebuffInspector] Synergy catalog lookup failed for {card.Id}: {ex.Message}");
        }

        // 2. Auto-discover whitelisted enemy-targeting debuffs (Vulnerable, and Weak when Tracking is active on the team).
        if (TargetsEnemy(card.TargetType))
        {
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
                        TryAddAutoDiscoveredEnemyDebuff(found, power, context, hoverTip.Icon, hoverTip.Title);
                    }
                }
            }
            catch (Exception ex)
            {
                Entry.Logger.Warn($"[CardDebuffInspector] HoverTips inspection failed for {card.Id}: {ex.Message}");
            }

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
                        TryAddAutoDiscoveredEnemyDebuff(found, power, context, fallbackIcon: null, fallbackTitle: null);
                    }
                }
            }
            catch (Exception ex)
            {
                Entry.Logger.Warn($"[CardDebuffInspector] DynamicVars inspection failed for {card.Id}: {ex.Message}");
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

        Color? primaryHighlightColor = null;
        foreach (DebuffInfo info in ordered)
        {
            if (!info.IsCardAffliction)
            {
                primaryHighlightColor = info.HighlightColor;
                break;
            }
        }

        return new CardDebuffAnalysis(ordered, primaryHighlightColor);
    }

    public static bool TargetsEnemy(TargetType targetType)
    {
        return targetType is TargetType.AnyEnemy or TargetType.AllEnemies or TargetType.RandomEnemy;
    }

    public static bool GrantsCardBlock(CardModel card)
    {
        try
        {
            if (card.GainsBlock)
            {
                return true;
            }

            foreach (DynamicVar dynVar in card.DynamicVars.Values)
            {
                if (dynVar is BlockVar or CalculatedBlockVar)
                {
                    return true;
                }
            }
        }
        catch
        {
            // Fall through safely.
        }

        return false;
    }

    private static void TryAddAutoDiscoveredEnemyDebuff(
        Dictionary<string, DebuffInfo> found,
        PowerModel power,
        CombatSynergyContext context,
        Texture2D? fallbackIcon,
        string? fallbackTitle)
    {
        string powerId = power.Id.ToString();
        if (!SynergyCatalog.IsAutoDiscoveredEnemyPower(powerId)
            || !SynergyCatalog.TryGetRule(powerId, out SynergyRuleSpec spec)
            || !ReminderRuleLogic.MatchesCombatCondition(spec.CombatCondition, context))
        {
            return;
        }

        AddSynergySpecEffect(found, spec, fallbackIcon, fallbackTitle, power);
    }

    private static void AddSynergySpecEffect(
        Dictionary<string, DebuffInfo> found,
        SynergyRuleSpec spec,
        Texture2D? fallbackIcon,
        string? fallbackTitle,
        PowerModel? resolvedCanonicalPower = null)
    {
        if (found.ContainsKey(spec.PowerId))
        {
            return;
        }

        PowerModel? canonicalPower = resolvedCanonicalPower ?? ResolvePowerById(spec.PowerId);
        PowerModel? iconPower = string.Equals(spec.IconPowerId, spec.PowerId, StringComparison.OrdinalIgnoreCase)
            ? canonicalPower
            : ResolvePowerById(spec.IconPowerId);

        Texture2D? icon = iconPower != null
            ? DebuffVisualCatalog.ResolvePowerIcon(iconPower, fallbackIcon)
            : (DebuffVisualCatalog.TryResolveIconByIdHint(spec.IconPowerId, ResolvePowerById)
                ?? fallbackIcon
                ?? DebuffVisualCatalog.ResolveMissingDebuffIcon());

        string title = ResolvePowerTitle(canonicalPower, spec.PowerId, fallbackTitle);
        Color color = DebuffVisualCatalog.ColorForCategory(spec.Category);

        found[spec.PowerId] = new DebuffInfo(
            PowerId: spec.PowerId,
            DisplayName: title,
            Icon: icon,
            HighlightColor: color,
            Category: spec.Category,
            CanonicalPower: canonicalPower,
            IsCardAffliction: false,
            Kind: spec.Kind);
    }

    private static string ResolvePowerTitle(PowerModel? power, string powerId, string? fallbackTitle)
    {
        if (power != null)
        {
            try
            {
                string title = ShowMoreText.PowerName(power.Title, power.Id.Entry);
                if (!string.IsNullOrWhiteSpace(title))
                {
                    return title;
                }
            }
            catch
            {
                // Fall back below.
            }

            return fallbackTitle ?? power.Id.Entry;
        }

        if (!string.IsNullOrWhiteSpace(fallbackTitle))
        {
            return fallbackTitle;
        }

        int dot = powerId.LastIndexOf('.');
        return dot >= 0 && dot + 1 < powerId.Length ? powerId[(dot + 1)..] : powerId;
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
        Texture2D? icon = DebuffVisualCatalog.ResolveAfflictionIcon(mappedPower, affliction.Id.Entry, ResolvePowerById);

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
            HighlightColor: DebuffVisualCatalog.CardAfflictionColor,
            Category: DebuffCategory.CardAffliction,
            CanonicalPower: mappedPower,
            IsCardAffliction: true,
            Kind: EffectKind.CardAffliction);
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
            Entry.Logger.Warn($"[CardDebuffInspector] Failed to index afflictions: {ex.Message}");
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
