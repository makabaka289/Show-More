using System;
using STS2RitsuLib;
using STS2RitsuLib.Data;
using STS2RitsuLib.Settings;
using STS2RitsuLib.Utils.Persistence;

namespace CardReminder.Scripts;

public static class CardReminderSettings
{
    [Flags]
    public enum SettingsArea
    {
        None = 0,
        Display = 1,
        Scale = 2,
        Hover = 4,
        Reminder = 8,
        All = Display | Scale | Hover | Reminder
    }

    private const string DataKey = "settings";

    public static event Action? SettingsChanged;
    public static event Action<SettingsArea>? SettingsAreaChanged;

    private static readonly IModSettingsValueBinding<bool> ShowGoldAndPotionsBinding = ModSettingsBindings.WithDefault(
        new ModSettingsValueBinding<CardReminderConfig, bool>(
            Entry.ModId, DataKey, SaveScope.Global,
            static s => s.ShowGoldAndPotions,
            static (s, v) =>
            {
                s.ShowGoldAndPotions = v;
                NotifyChanged(SettingsArea.Display);
            }),
        static () => true);

    private static readonly IModSettingsValueBinding<bool> ShowTeammateHandCardsBinding = ModSettingsBindings.WithDefault(
        new ModSettingsValueBinding<CardReminderConfig, bool>(
            Entry.ModId, DataKey, SaveScope.Global,
            static s => s.ShowTeammateHandCards,
            static (s, v) =>
            {
                s.ShowTeammateHandCards = v;
                NotifyChanged(SettingsArea.Display);
            }),
        static () => true);

    private static readonly IModSettingsValueBinding<bool> ShowOwnHandCardsBinding = ModSettingsBindings.WithDefault(
        new ModSettingsValueBinding<CardReminderConfig, bool>(
            Entry.ModId, DataKey, SaveScope.Global,
            static s => s.ShowOwnHandCards,
            static (s, v) =>
            {
                s.ShowOwnHandCards = v;
                NotifyChanged(SettingsArea.Display);
            }),
        static () => false);

    private static readonly IModSettingsValueBinding<int> CardScalePercentBinding = ModSettingsBindings.WithDefault(
        new ModSettingsValueBinding<CardReminderConfig, int>(
            Entry.ModId, DataKey, SaveScope.Global,
            static s => s.CardScalePercent,
            static (s, v) =>
            {
                s.CardScalePercent = CardReminderConfig.NormalizeCardScalePercent(v);
                NotifyChanged(SettingsArea.Scale);
            }),
        static () => 26);

    private static readonly IModSettingsValueBinding<bool> HoverZoomEnabledBinding = ModSettingsBindings.WithDefault(
        new ModSettingsValueBinding<CardReminderConfig, bool>(
            Entry.ModId, DataKey, SaveScope.Global,
            static s => s.HoverZoomEnabled,
            static (s, v) =>
            {
                s.HoverZoomEnabled = v;
                NotifyChanged(SettingsArea.Hover);
            }),
        static () => true);

    private static readonly IModSettingsValueBinding<double> HoverZoomDelayBinding = ModSettingsBindings.WithDefault(
        new ModSettingsValueBinding<CardReminderConfig, double>(
            Entry.ModId, DataKey, SaveScope.Global,
            static s => CardReminderConfig.NormalizeHoverDelay(s.HoverZoomDelaySeconds),
            static (s, v) =>
            {
                s.HoverZoomDelaySeconds = CardReminderConfig.NormalizeHoverDelay(v);
                NotifyChanged(SettingsArea.Hover);
            }),
        static () => CardReminderConfig.DefaultHoverZoomDelaySeconds);

    private static readonly IModSettingsValueBinding<bool> ShowComboPreviewBinding = ModSettingsBindings.WithDefault(
        new ModSettingsValueBinding<CardReminderConfig, bool>(
            Entry.ModId, DataKey, SaveScope.Global,
            static s => CardReminderConfig.NormalizeShowComboPreview(s.ShowComboPreview),
            static (s, v) =>
            {
                s.ShowComboPreview = v;
                NotifyChanged(SettingsArea.Hover);
            }),
        static () => CardReminderConfig.DefaultShowComboPreview);

    private static readonly IModSettingsValueBinding<string> ComboPreviewStyleBinding = ModSettingsBindings.WithDefault(
        new ModSettingsValueBinding<CardReminderConfig, string>(
            Entry.ModId, DataKey, SaveScope.Global,
            static s => CardReminderConfig.NormalizeComboPreviewStyle(s.ComboPreviewStyle),
            static (s, v) =>
            {
                s.ComboPreviewStyle = CardReminderConfig.NormalizeComboPreviewStyle(v);
                NotifyChanged(SettingsArea.Hover);
            }),
        static () => CardReminderConfig.DefaultComboPreviewStyle);

    // Keep onboarding history outside the settings page and its redraw notifications.
    private static readonly IModSettingsValueBinding<bool> ManualMarkGuideSeenBinding = ModSettingsBindings.WithDefault(
        new ModSettingsValueBinding<CardReminderConfig, bool>(
            Entry.ModId, DataKey, SaveScope.Global,
            static s => s.ManualMarkGuideSeen,
            static (s, v) => s.ManualMarkGuideSeen = v),
        static () => false);

    private static readonly IModSettingsValueBinding<bool> ComboGuideSeenBinding = ModSettingsBindings.WithDefault(
        new ModSettingsValueBinding<CardReminderConfig, bool>(
            Entry.ModId, DataKey, SaveScope.Global,
            static s => s.ComboGuideSeen,
            static (s, v) => s.ComboGuideSeen = v),
        static () => false);

    private static readonly IModSettingsValueBinding<bool> ImportantOnlyBinding = ModSettingsBindings.WithDefault(
        new ModSettingsValueBinding<CardReminderConfig, bool>(
            Entry.ModId, DataKey, SaveScope.Global,
            static s => CardReminderConfig.NormalizeImportantOnly(s.ImportantRemindersOnly),
            static (s, v) =>
            {
                s.ImportantRemindersOnly = CardReminderConfig.NormalizeImportantOnly(v);
                NotifyChanged(SettingsArea.Reminder);
            }),
        static () => CardReminderConfig.DefaultImportantOnly);

    private static readonly IModSettingsValueBinding<bool> InterceptFirstPlayBinding = ModSettingsBindings.WithDefault(
        new ModSettingsValueBinding<CardReminderConfig, bool>(
            Entry.ModId, DataKey, SaveScope.Global,
            static s => s.PauseFirstPlayOnReminder,
            static (s, v) =>
            {
                s.PauseFirstPlayOnReminder = v;
                NotifyChanged(SettingsArea.Reminder);
            }),
        static () => false);

    private static readonly IModSettingsValueBinding<bool> ReminderOnlyPlayableBinding = ModSettingsBindings.WithDefault(
        new ModSettingsValueBinding<CardReminderConfig, bool>(
            Entry.ModId, DataKey, SaveScope.Global,
            static s => s.ReminderOnlyPlayableDebuffs,
            static (s, v) =>
            {
                s.ReminderOnlyPlayableDebuffs = v;
                NotifyChanged(SettingsArea.Reminder);
            }),
        static () => true);

    private static readonly IModSettingsValueBinding<string> ReminderTriggerScopeBinding = ModSettingsBindings.WithDefault(
        new ModSettingsValueBinding<CardReminderConfig, string>(
            Entry.ModId, DataKey, SaveScope.Global,
            static s => CardReminderConfig.ResolveEffectiveTriggerScope(s),
            static (s, v) =>
            {
                CardReminderConfig.ApplyTriggerScope(s, v);
                NotifyChanged(SettingsArea.Reminder);
            }),
        static () => "all");

    public static bool ShowGoldAndPotions => SafeRead(ShowGoldAndPotionsBinding, true);
    public static bool ShowTeammateHandCards => SafeRead(ShowTeammateHandCardsBinding, true);
    public static bool ShowOwnHandCards => SafeRead(ShowOwnHandCardsBinding, false);
    public static float CardScale => CardReminderConfig.NormalizeCardScalePercent(SafeRead(CardScalePercentBinding, 26)) / 100f;
    public static bool HoverZoomEnabled => SafeRead(HoverZoomEnabledBinding, true);
    public static double HoverZoomDelaySeconds => SafeRead(HoverZoomDelayBinding, CardReminderConfig.DefaultHoverZoomDelaySeconds);
    public static bool ShowComboPreview => SafeRead(ShowComboPreviewBinding, CardReminderConfig.DefaultShowComboPreview);
    internal static string ComboPreviewStyle => SafeRead(ComboPreviewStyleBinding, CardReminderConfig.DefaultComboPreviewStyle);
    public static ReminderTriggerScope TriggerScope => CardReminderConfig.ParseTriggerScope(SafeRead(ReminderTriggerScopeBinding, "all"));
    public static bool EnablePlayCardReminder => TriggerScope != ReminderTriggerScope.None;
    public static bool InterceptFirstPlayOnReminder => SafeRead(InterceptFirstPlayBinding, false);
    public static bool ReminderOnlyPlayableDebuffs => SafeRead(ReminderOnlyPlayableBinding, true);
    public static bool ReminderAttackCardsOnly => TriggerScope == ReminderTriggerScope.Attack;
    internal static bool ManualMarkGuideSeen => SafeRead(ManualMarkGuideSeenBinding, false);
    internal static bool ComboGuideSeen => SafeRead(ComboGuideSeenBinding, false);
    internal static bool ImportantRemindersOnly => SafeRead(ImportantOnlyBinding, CardReminderConfig.DefaultImportantOnly);

    internal static void MarkGuideSeen() => RememberGuide(ManualMarkGuideSeenBinding);
    internal static void MarkComboGuideSeen() => RememberGuide(ComboGuideSeenBinding);

    private static void RememberGuide(IModSettingsValueBinding<bool> binding)
    {
        try
        {
            if (binding.Read()) return;
            binding.Write(true);
            binding.Save();
        }
        catch (Exception ex)
        {
            Entry.Logger.Warn($"[ShowMore] Could not save the guide state: {ex.Message}");
        }
    }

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
            .WithDescription(ShowMoreText.Setting("description"))
            .WithVisibleOnHostSurfaces(ModSettingsHostSurface.All)
            .AddSection("display", section => section
                .WithTitle(ShowMoreText.Setting("display"))
                .AddToggle("show_gold_potions", ShowMoreText.Setting("show_gold_potions"), ShowGoldAndPotionsBinding)
                .AddToggle("show_teammate_cards", ShowMoreText.Setting("show_teammate_cards"), ShowTeammateHandCardsBinding)
                .AddToggle("show_own_cards", ShowMoreText.Setting("show_own_cards"), ShowOwnHandCardsBinding)
                .AddIntSlider("card_scale", ShowMoreText.Setting("card_scale"), CardScalePercentBinding,
                    minValue: CardReminderConfig.MinCardScalePercent,
                    maxValue: CardReminderConfig.MaxCardScalePercent, step: 2,
                    valueFormatter: static v => $"{v}%")
                .AddToggle("hover_zoom", ShowMoreText.Setting("hover_zoom"), HoverZoomEnabledBinding)
                .AddSlider("hover_zoom_delay", ShowMoreText.Setting("hover_zoom_delay"), HoverZoomDelayBinding,
                    0, CardReminderConfig.MaxHoverZoomDelaySeconds, 0.1, ShowMoreText.Seconds)
                .AddToggle("show_combo_preview", ShowMoreText.Setting("show_combo_preview"), ShowComboPreviewBinding,
                    ShowMoreText.Setting("combo_preview_description"))
                .AddChoice("combo_preview_style", ShowMoreText.Setting("combo_preview_style"), ComboPreviewStyleBinding,
                    [
                        new("icons", ShowMoreText.Setting("combo_preview_icons")),
                        new("outline", ShowMoreText.Setting("combo_preview_outline")),
                        new("details", ShowMoreText.Setting("combo_preview_details"))
                    ],
                    presentation: ModSettingsChoicePresentation.Dropdown))
            .AddSection("reminder", section => section
                .WithTitle(ShowMoreText.Setting("reminders"))
                .AddChoice("trigger_scope", ShowMoreText.Setting("trigger_scope"), ReminderTriggerScopeBinding,
                    [
                        new("all", ShowMoreText.Setting("all_cards")),
                        new("attack", ShowMoreText.Setting("attack_cards")),
                        new("skill", ShowMoreText.Setting("skill_cards")),
                        new("none", ShowMoreText.Setting("no_reminders"))
                    ],
                    presentation: ModSettingsChoicePresentation.Dropdown)
                .AddToggle("intercept_first_play", ShowMoreText.Setting("intercept_first_play"), InterceptFirstPlayBinding,
                    ShowMoreText.Setting("intercept_description"))
                .AddToggle("important_only", ShowMoreText.Setting("important_only"), ImportantOnlyBinding,
                    ShowMoreText.Setting("important_description"))
                .AddToggle("only_playable_debuffs", ShowMoreText.Setting("only_playable_debuffs"), ReminderOnlyPlayableBinding)));
    }

    private static T SafeRead<T>(IModSettingsValueBinding<T> binding, T fallback)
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

    private static void NotifyChanged(SettingsArea area)
    {
        SettingsAreaChanged?.Invoke(area);
        SettingsChanged?.Invoke();
    }
}
