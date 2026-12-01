using System;
using STS2RitsuLib;
using STS2RitsuLib.Data;
using STS2RitsuLib.Settings;
using STS2RitsuLib.Utils.Persistence;

namespace CardReminder.Scripts;

public sealed class CardReminderConfig
{
    public bool ShowGoldAndPotions { get; set; } = true;
    public bool ShowTeammateHandCards { get; set; } = true;
    public bool ShowOwnHandCards { get; set; } = false;
    public int CardScalePercent { get; set; } = 26;
    public bool HoverZoomEnabled { get; set; } = true;
    public double HoverZoomDelaySeconds { get; set; } = CardReminderSettings.DefaultHoverZoomDelaySeconds;
    public bool EnablePlayCardReminder { get; set; } = true;
    // The legacy field was saved as true by default. Use a fresh opt-in so upgrades start in passive mode.
    public bool PauseFirstPlayOnReminder { get; set; }
    public bool ReminderOnlyPlayableDebuffs { get; set; } = true;
    public string ReminderTriggerScope { get; set; } = "all";
}

public static class CardReminderSettings
{
    private const string DataKey = "settings";
    internal const double DefaultHoverZoomDelaySeconds = 0.5;
    private const double MaxHoverZoomDelaySeconds = 2.0;

    public static event Action? SettingsChanged;

    private static readonly ModSettingsValueBinding<CardReminderConfig, bool> ShowGoldAndPotionsBinding = new(
        Entry.ModId, DataKey, SaveScope.Global,
        static s => s.ShowGoldAndPotions,
        static (s, v) =>
        {
            s.ShowGoldAndPotions = v;
            NotifyChanged();
        });

    private static readonly ModSettingsValueBinding<CardReminderConfig, bool> ShowTeammateHandCardsBinding = new(
        Entry.ModId, DataKey, SaveScope.Global,
        static s => s.ShowTeammateHandCards,
        static (s, v) =>
        {
            s.ShowTeammateHandCards = v;
            NotifyChanged();
        });

    private static readonly ModSettingsValueBinding<CardReminderConfig, bool> ShowOwnHandCardsBinding = new(
        Entry.ModId, DataKey, SaveScope.Global,
        static s => s.ShowOwnHandCards,
        static (s, v) =>
        {
            s.ShowOwnHandCards = v;
            NotifyChanged();
        });

    private static readonly ModSettingsValueBinding<CardReminderConfig, int> CardScalePercentBinding = new(
        Entry.ModId, DataKey, SaveScope.Global,
        static s => s.CardScalePercent,
        static (s, v) =>
        {
            s.CardScalePercent = Math.Clamp(v, 18, 42);
            NotifyChanged();
        });

    private static readonly ModSettingsValueBinding<CardReminderConfig, bool> HoverZoomEnabledBinding = new(
        Entry.ModId, DataKey, SaveScope.Global,
        static s => s.HoverZoomEnabled,
        static (s, v) =>
        {
            s.HoverZoomEnabled = v;
            NotifyChanged();
        });

    private static readonly ModSettingsValueBinding<CardReminderConfig, double> HoverZoomDelayBinding = new(
        Entry.ModId, DataKey, SaveScope.Global,
        static s => NormalizeHoverDelay(s.HoverZoomDelaySeconds),
        static (s, v) =>
        {
            s.HoverZoomDelaySeconds = NormalizeHoverDelay(v);
            NotifyChanged();
        });

    private static readonly ModSettingsValueBinding<CardReminderConfig, bool> EnablePlayCardReminderBinding = new(
        Entry.ModId, DataKey, SaveScope.Global,
        static s => s.EnablePlayCardReminder,
        static (s, v) =>
        {
            s.EnablePlayCardReminder = v;
            NotifyChanged();
        });

    private static readonly ModSettingsValueBinding<CardReminderConfig, bool> InterceptFirstPlayBinding = new(
        Entry.ModId, DataKey, SaveScope.Global,
        static s => s.PauseFirstPlayOnReminder,
        static (s, v) =>
        {
            s.PauseFirstPlayOnReminder = v;
            NotifyChanged();
        });

    private static readonly ModSettingsValueBinding<CardReminderConfig, bool> ReminderOnlyPlayableBinding = new(
        Entry.ModId, DataKey, SaveScope.Global,
        static s => s.ReminderOnlyPlayableDebuffs,
        static (s, v) =>
        {
            s.ReminderOnlyPlayableDebuffs = v;
            NotifyChanged();
        });

    private static readonly ModSettingsValueBinding<CardReminderConfig, string> ReminderTriggerScopeBinding = new(
        Entry.ModId, DataKey, SaveScope.Global,
        static s => s.ReminderTriggerScope,
        static (s, v) =>
        {
            s.ReminderTriggerScope = string.IsNullOrWhiteSpace(v) ? "all" : v;
            NotifyChanged();
        });

    public static bool ShowGoldAndPotions => SafeRead(ShowGoldAndPotionsBinding, true);
    public static bool ShowTeammateHandCards => SafeRead(ShowTeammateHandCardsBinding, true);
    public static bool ShowOwnHandCards => SafeRead(ShowOwnHandCardsBinding, false);
    public static float CardScale => Math.Clamp(SafeRead(CardScalePercentBinding, 26), 18, 42) / 100f;
    public static bool HoverZoomEnabled => SafeRead(HoverZoomEnabledBinding, true);
    public static double HoverZoomDelaySeconds => SafeRead(HoverZoomDelayBinding, DefaultHoverZoomDelaySeconds);
    public static bool EnablePlayCardReminder => SafeRead(EnablePlayCardReminderBinding, true);
    public static bool InterceptFirstPlayOnReminder => SafeRead(InterceptFirstPlayBinding, false);
    public static bool ReminderOnlyPlayableDebuffs => SafeRead(ReminderOnlyPlayableBinding, true);
    public static bool ReminderAttackCardsOnly => string.Equals(SafeRead(ReminderTriggerScopeBinding, "all"), "attack", StringComparison.OrdinalIgnoreCase);

    public static void Register()
    {
        ModDataStore.For(Entry.ModId).Register<CardReminderConfig>(
            key: DataKey,
            fileName: "settings.json",
            scope: SaveScope.Global,
            defaultFactory: static () => new CardReminderConfig(),
            autoCreateIfMissing: true);

        RitsuLibFramework.RegisterModSettings(Entry.ModId, page => page
            .WithTitle(ShowMoreText.Setting("title"))
            .WithModDisplayName(ShowMoreText.Setting("brand"))
            .WithVisibleOnHostSurfaces(ModSettingsHostSurface.MainMenu | ModSettingsHostSurface.RunPause)
            .AddSection("display", section => section
                .WithTitle(ShowMoreText.Setting("display"))
                .AddToggle("show_gold_potions", ShowMoreText.Setting("show_gold_potions"), ShowGoldAndPotionsBinding)
                .AddToggle("show_teammate_cards", ShowMoreText.Setting("show_teammate_cards"), ShowTeammateHandCardsBinding)
                .AddToggle("show_own_cards", ShowMoreText.Setting("show_own_cards"), ShowOwnHandCardsBinding)
                .AddIntSlider("card_scale", ShowMoreText.Setting("card_scale"), CardScalePercentBinding,
                    minValue: 18, maxValue: 42, step: 2,
                    valueFormatter: static v => $"{v}%")
                .AddToggle("hover_zoom", ShowMoreText.Setting("hover_zoom"), HoverZoomEnabledBinding)
                .AddSlider("hover_zoom_delay", ShowMoreText.Setting("hover_zoom_delay"), HoverZoomDelayBinding,
                    0, MaxHoverZoomDelaySeconds, 0.1, ShowMoreText.Seconds))
            .AddSection("reminder", section => section
                .WithTitle(ShowMoreText.Setting("reminders"))
                .AddToggle("enable_reminder", ShowMoreText.Setting("enable_reminder"), EnablePlayCardReminderBinding)
                .AddToggle("intercept_first_play", ShowMoreText.Setting("intercept_first_play"), InterceptFirstPlayBinding,
                    ShowMoreText.Setting("intercept_description"))
                .AddToggle("only_playable_debuffs", ShowMoreText.Setting("only_playable_debuffs"), ReminderOnlyPlayableBinding)
                .AddChoice("trigger_scope", ShowMoreText.Setting("trigger_scope"), ReminderTriggerScopeBinding,
                    [
                        new("all", ShowMoreText.Setting("all_cards")),
                        new("attack", ShowMoreText.Setting("attack_cards"))
                    ],
                    presentation: ModSettingsChoicePresentation.Dropdown)));
    }

    private static double NormalizeHoverDelay(double value)
        => double.IsFinite(value) ? Math.Clamp(value, 0, MaxHoverZoomDelaySeconds) : DefaultHoverZoomDelaySeconds;

    private static T SafeRead<T>(ModSettingsValueBinding<CardReminderConfig, T> binding, T fallback)
    {
        try
        {
            return binding.Read();
        }
        catch
        {
            return fallback;
        }
    }

    private static void NotifyChanged()
    {
        SettingsChanged?.Invoke();
    }
}
