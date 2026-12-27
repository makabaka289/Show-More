namespace CardReminder.Scripts;

public sealed class CardReminderConfig
{
    internal const int CurrentSchemaVersion = 2;
    internal const int MinCardScalePercent = 18;
    internal const int MaxCardScalePercent = 42;
    internal const double DefaultHoverZoomDelaySeconds = 0.5;
    internal const double MaxHoverZoomDelaySeconds = 2.0;
    internal const bool DefaultShowComboPreview = true;
    internal const string DefaultComboPreviewStyle = "icons";
    internal const bool DefaultImportantOnly = true;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public bool ShowGoldAndPotions { get; set; } = true;
    public bool ShowTeammateHandCards { get; set; } = true;
    public bool ShowOwnHandCards { get; set; } = false;
    public int CardScalePercent { get; set; } = 26;
    public bool HoverZoomEnabled { get; set; } = true;
    public double HoverZoomDelaySeconds { get; set; } = DefaultHoverZoomDelaySeconds;
    public bool? ShowComboPreview { get; set; } = DefaultShowComboPreview;
    public string ComboPreviewStyle { get; set; } = DefaultComboPreviewStyle;
    // Local onboarding history. Existing settings without this field get the guide once.
    public bool ManualMarkGuideSeen { get; set; }
    public bool ComboGuideSeen { get; set; }
    public bool? ImportantRemindersOnly { get; set; } = DefaultImportantOnly;
    // Kept for v1 settings.json compatibility; v2 uses ReminderTriggerScope ("all" / "attack" / "skill" / "none").
    public bool EnablePlayCardReminder { get; set; } = true;
    // The legacy field was saved as true by default. Use a fresh opt-in so upgrades start in passive mode.
    public bool PauseFirstPlayOnReminder { get; set; }
    public bool ReminderOnlyPlayableDebuffs { get; set; } = true;
    public string ReminderTriggerScope { get; set; } = "all";

    internal static int NormalizeCardScalePercent(int value)
        => Math.Clamp(value, MinCardScalePercent, MaxCardScalePercent);

    internal static double NormalizeHoverDelay(double value)
        => double.IsFinite(value) ? Math.Clamp(value, 0, MaxHoverZoomDelaySeconds) : DefaultHoverZoomDelaySeconds;

    internal static bool NormalizeShowComboPreview(bool? value)
        => value ?? DefaultShowComboPreview;

    internal static bool NormalizeImportantOnly(bool? value) => value ?? DefaultImportantOnly;

    internal static string NormalizeComboPreviewStyle(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            "outline" => "outline",
            "details" => "details",
            _ => DefaultComboPreviewStyle
        };

    internal static string NormalizeTriggerScope(string? value)
    {
        string? normalized = value?.Trim().ToLowerInvariant();
        return normalized switch
        {
            "attack" => "attack",
            "skill" => "skill",
            "none" or "off" => "none",
            _ => "all"
        };
    }

    internal static ReminderTriggerScope ParseTriggerScope(string? value)
        => NormalizeTriggerScope(value) switch
        {
            "attack" => Scripts.ReminderTriggerScope.Attack,
            "skill" => Scripts.ReminderTriggerScope.Skill,
            "none" => Scripts.ReminderTriggerScope.None,
            _ => Scripts.ReminderTriggerScope.All
        };

    internal static string ResolveEffectiveTriggerScope(CardReminderConfig config)
    {
        if (config.SchemaVersion < CurrentSchemaVersion && !config.EnablePlayCardReminder)
        {
            return "none";
        }

        return NormalizeTriggerScope(config.ReminderTriggerScope);
    }

    internal static void ApplyTriggerScope(CardReminderConfig config, string? value)
    {
        string normalized = NormalizeTriggerScope(value);
        config.ReminderTriggerScope = normalized;
        config.EnablePlayCardReminder = !string.Equals(normalized, "none", StringComparison.Ordinal);
        if (config.SchemaVersion < CurrentSchemaVersion)
        {
            config.SchemaVersion = CurrentSchemaVersion;
        }
    }
}
