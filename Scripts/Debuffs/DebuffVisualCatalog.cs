using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CardReminder.Scripts;

internal static class DebuffVisualCatalog
{
    private const string MissingPowerIconPath = "res://images/powers/missing_power.png";

    // 淡红色：易伤高亮外框
    public static readonly Color VulnerableColor = new(1.0f, 0.50f, 0.50f, 0.96f);
    // 淡绿色：虚弱高亮外框
    public static readonly Color WeakColor = new(0.54f, 0.96f, 0.64f, 0.96f);
    // 翠绿色：中毒（调制）高亮外框
    public static readonly Color PoisonColor = new(0.32f, 0.90f, 0.48f, 0.96f);
    // 淡紫色：灾厄高亮外框
    public static readonly Color DoomColor = new(0.80f, 0.58f, 1.0f, 0.96f);
    // 金橙色：多人敌方协同标记（击倒、双打组合、夹击）
    public static readonly Color SynergyDebuffColor = new(1.0f, 0.72f, 0.30f, 0.96f);
    // 天青色：多人友方协同增益（协同配合、炽焰、一心化万、欣喜若狂、瑜伽）
    public static readonly Color SynergyBuffColor = new(0.42f, 0.84f, 1.0f, 0.96f);
    // 淡橙色：其他敌方减益高亮外框
    public static readonly Color OtherDebuffColor = new(1.0f, 0.74f, 0.44f, 0.96f);
    // 紫红色：敌方施加在卡牌上的异常（Affliction）角标边框
    public static readonly Color CardAfflictionColor = new(0.92f, 0.50f, 0.88f, 0.96f);

    private static Texture2D? _cachedMissingPowerIcon;

    internal static Texture2D? ResolveComboIcon(HandCombo combo)
    {
        if (combo.Match.Effect is { } effect)
        {
            return effect.Icon;
        }

        // A gift can make a payoff card affordable even if its other synergies don't apply.
        if (combo.EnergyAdjustment != 0)
        {
            return combo.Second.EnergyIcon;
        }
        if (!SynergyCatalog.TryGetPayoff(combo.Second.Id.Entry, out var payoff))
        {
            return null;
        }
        return payoff.Resource switch
        {
            ComboResource.SourceBlock or ComboResource.RecipientBlock =>
                LoadComboTexture("res://images/ui/combat/block.png"),
            ComboResource.AttackHit => LoadComboTexture("res://images/packed/statistics_screen/stats_swords.png"),
            ComboResource.VulnerableStacks => ResolvePowerIcon(ModelDb.Power<VulnerablePower>(), null),
            ComboResource.Poison => ResolvePowerIcon(ModelDb.Power<PoisonPower>(), null),
            ComboResource.Doom => ResolvePowerIcon(ModelDb.Power<DoomPower>(), null),
            _ => null
        };
    }

    private static Texture2D? LoadComboTexture(string path)
        => ResourceLoader.Exists(path) ? ResourceLoader.Load<Texture2D>(path) : null;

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

    public static Texture2D? ResolveAfflictionIcon(
        PowerModel? mappedPower, string idHint, Func<string?, PowerModel?> resolvePower)
        => mappedPower != null
            ? ResolvePowerIcon(mappedPower, null)
            : TryResolveIconByIdHint(idHint, resolvePower) ?? ResolveMissingDebuffIcon();

    public static Texture2D? ResolvePowerIcon(PowerModel power, Texture2D? fallbackIcon)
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

    public static Texture2D? TryResolveIconByIdHint(string? idHint, Func<string?, PowerModel?> resolvePower)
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

        if (resolvePower($"POWER.{entry}") is { } directPower)
        {
            return ResolvePowerIcon(directPower, null);
        }

        if (resolvePower($"POWER.{entry}_POWER") is { } suffixedPower)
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

    public static Color ColorForCategory(DebuffCategory category) => category switch
    {
        DebuffCategory.Vulnerable => VulnerableColor,
        DebuffCategory.Weak => WeakColor,
        DebuffCategory.Poison => PoisonColor,
        DebuffCategory.Doom => DoomColor,
        DebuffCategory.SynergyDebuff => SynergyDebuffColor,
        DebuffCategory.SynergyBuff => SynergyBuffColor,
        DebuffCategory.CardAffliction => CardAfflictionColor,
        _ => OtherDebuffColor
    };

    public static (DebuffCategory Category, Color Color) ClassifyPower(PowerModel power)
    {
        if (SynergyCatalog.TryGetRule(power.Id.ToString(), out SynergyRuleSpec spec))
        {
            return (spec.Category, ColorForCategory(spec.Category));
        }

        return power switch
        {
            VulnerablePower => (DebuffCategory.Vulnerable, VulnerableColor),
            WeakPower => (DebuffCategory.Weak, WeakColor),
            PoisonPower => (DebuffCategory.Poison, PoisonColor),
            DoomPower => (DebuffCategory.Doom, DoomColor),
            _ => (DebuffCategory.Other, OtherDebuffColor)
        };
    }
}
