using System.Text.Json;
using CardReminder.Scripts;
using Xunit;

namespace CardReminder.UnitTests;

public sealed class CardReminderConfigTests
{
    [Fact]
    public void LegacySettingsOfferTheColorGuideAndKeepTheAltGuideAndPlayScope()
    {
        var state = JsonSerializer.Deserialize<CardReminderConfig>(
            """{"SchemaVersion":2,"ManualMarkGuideSeen":true,"ReminderTriggerScope":"skill"}""")!;
        Assert.True(state.ManualMarkGuideSeen);
        Assert.False(state.ComboGuideSeen);
        Assert.True(CardReminderConfig.NormalizeImportantOnly(state.ImportantRemindersOnly));
        Assert.True(CardReminderConfig.NormalizeImportantOnly(null));
        state.ImportantRemindersOnly = false;
        state.ComboGuideSeen = true;
        var reloaded = JsonSerializer.Deserialize<CardReminderConfig>(JsonSerializer.Serialize(state))!;
        Assert.True(reloaded.ComboGuideSeen);
        Assert.False(CardReminderConfig.NormalizeImportantOnly(reloaded.ImportantRemindersOnly));
        Assert.Equal("skill", CardReminderConfig.ResolveEffectiveTriggerScope(reloaded));
        Assert.False(reloaded.PauseFirstPlayOnReminder);
    }

    [Theory]
    [InlineData(1, "none")]
    [InlineData(2, "skill")]
    public void OldSettingsOfferManualGuideWithoutChangingReminderScope(int schema, string expectedScope)
    {
        var config = JsonSerializer.Deserialize<CardReminderConfig>(
            $$"""{"SchemaVersion":{{schema}},"EnablePlayCardReminder":false,"ReminderTriggerScope":"skill"}""");

        Assert.NotNull(config);
        Assert.False(config.ManualMarkGuideSeen);
        config.ManualMarkGuideSeen = true;
        var reloaded = JsonSerializer.Deserialize<CardReminderConfig>(JsonSerializer.Serialize(config));
        Assert.NotNull(reloaded);
        Assert.True(reloaded.ManualMarkGuideSeen);
        Assert.Equal(schema, reloaded.SchemaVersion);
        Assert.Equal(expectedScope, CardReminderConfig.ResolveEffectiveTriggerScope(reloaded));
    }

    [Fact]
    public void ManualGuideStartsUnseenAndStaysSeenDuringLegacyMigration()
    {
        Assert.False(new CardReminderConfig().ManualMarkGuideSeen);
        var config = new CardReminderConfig { SchemaVersion = 1, ManualMarkGuideSeen = true };
        CardReminderConfig.ApplyTriggerScope(config, "attack");
        Assert.True(config.ManualMarkGuideSeen);
    }

    [Fact]
    public void LegacyInterceptSettingLeavesFirstPlayPauseOff()
    {
        CardReminderConfig? config = JsonSerializer.Deserialize<CardReminderConfig>(
            """{"InterceptFirstPlayOnReminder":true}""");

        Assert.NotNull(config);
        Assert.Equal(CardReminderConfig.CurrentSchemaVersion, config.SchemaVersion);
        Assert.False(config.PauseFirstPlayOnReminder);
        Assert.Equal(0.5, config.HoverZoomDelaySeconds);
        Assert.Equal("all", CardReminderConfig.ResolveEffectiveTriggerScope(config));
    }

    [Fact]
    public void MissingComboPreviewDefaultsOnEvenWithZoomAndRemindersOff()
    {
        var config = JsonSerializer.Deserialize<CardReminderConfig>(
            """{"SchemaVersion":2,"HoverZoomEnabled":false,"ReminderTriggerScope":"none"}""");

        Assert.NotNull(config);
        Assert.True(config.ShowComboPreview);
        Assert.False(config.HoverZoomEnabled);
        Assert.Equal("none", CardReminderConfig.ResolveEffectiveTriggerScope(config));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void ComboPreviewPreservesExplicitChoiceAcrossSaveAndReload(bool? value, bool expected)
    {
        var config = new CardReminderConfig { ShowComboPreview = value };
        var reloaded = JsonSerializer.Deserialize<CardReminderConfig>(JsonSerializer.Serialize(config));

        Assert.NotNull(reloaded);
        Assert.Equal(expected, CardReminderConfig.NormalizeShowComboPreview(reloaded.ShowComboPreview));
    }

    [Fact]
    public void MissingStyleDefaultsToIconsWithoutEnablingAnOldDisabledPreview()
    {
        var config = JsonSerializer.Deserialize<CardReminderConfig>(
            """{"SchemaVersion":2,"ShowComboPreview":false}""");

        Assert.NotNull(config);
        Assert.False(config.ShowComboPreview);
        Assert.Equal("icons", config.ComboPreviewStyle);
    }

    [Theory]
    [InlineData("icons", "icons")]
    [InlineData(" OUTLINE ", "outline")]
    [InlineData(" Details ", "details")]
    [InlineData(null, "icons")]
    [InlineData("", "icons")]
    [InlineData("unknown", "icons")]
    public void ComboPreviewStyleNormalizesAndRoundTrips(string? value, string expected)
    {
        var config = new CardReminderConfig
        {
            ShowComboPreview = false,
            ComboPreviewStyle = CardReminderConfig.NormalizeComboPreviewStyle(value)
        };
        var reloaded = JsonSerializer.Deserialize<CardReminderConfig>(JsonSerializer.Serialize(config));

        Assert.NotNull(reloaded);
        Assert.Equal(expected, reloaded.ComboPreviewStyle);
        Assert.False(reloaded.ShowComboPreview);
    }

    [Fact]
    public void V1DisabledReminderMigratesToNoneTriggerScope()
    {
        CardReminderConfig? config = JsonSerializer.Deserialize<CardReminderConfig>(
            """{"SchemaVersion":1,"EnablePlayCardReminder":false,"ReminderTriggerScope":"all"}""");

        Assert.NotNull(config);
        Assert.Equal("none", CardReminderConfig.ResolveEffectiveTriggerScope(config));
    }

    [Fact]
    public void ApplyTriggerScopeSynchronizesLegacyEnableFlagAndSchemaVersion()
    {
        var config = new CardReminderConfig { SchemaVersion = 1 };

        CardReminderConfig.ApplyTriggerScope(config, "none");
        Assert.Equal("none", config.ReminderTriggerScope);
        Assert.False(config.EnablePlayCardReminder);
        Assert.Equal(CardReminderConfig.CurrentSchemaVersion, config.SchemaVersion);

        CardReminderConfig.ApplyTriggerScope(config, "skill");
        Assert.Equal("skill", config.ReminderTriggerScope);
        Assert.True(config.EnablePlayCardReminder);
    }

    [Fact]
    public void CurrentJsonCanOptInToFirstPlayPause()
    {
        CardReminderConfig? config = JsonSerializer.Deserialize<CardReminderConfig>(
            """{"SchemaVersion":2,"PauseFirstPlayOnReminder":true,"HoverZoomDelaySeconds":1.3,"ReminderTriggerScope":"skill"}""");

        Assert.NotNull(config);
        Assert.True(config.PauseFirstPlayOnReminder);
        Assert.Equal(1.3, config.HoverZoomDelaySeconds);
        Assert.Equal("skill", CardReminderConfig.ResolveEffectiveTriggerScope(config));
    }

    [Theory]
    [InlineData(-1, 18)]
    [InlineData(18, 18)]
    [InlineData(26, 26)]
    [InlineData(42, 42)]
    [InlineData(100, 42)]
    public void CardScaleStaysWithinSliderRange(int input, int expected)
        => Assert.Equal(expected, CardReminderConfig.NormalizeCardScalePercent(input));

    [Theory]
    [InlineData(-0.1, 0.0)]
    [InlineData(0.0, 0.0)]
    [InlineData(0.9, 0.9)]
    [InlineData(2.0, 2.0)]
    [InlineData(4.0, 2.0)]
    [InlineData(double.NaN, 0.5)]
    [InlineData(double.PositiveInfinity, 0.5)]
    [InlineData(double.NegativeInfinity, 0.5)]
    public void HoverDelayClampsFiniteValuesAndDefaultsNonFiniteValues(double input, double expected)
        => Assert.Equal(expected, CardReminderConfig.NormalizeHoverDelay(input));

    [Theory]
    [InlineData("attack", "attack")]
    [InlineData(" ATTACK ", "attack")]
    [InlineData("skill", "skill")]
    [InlineData(" Skill ", "skill")]
    [InlineData("none", "none")]
    [InlineData("off", "none")]
    [InlineData("all", "all")]
    [InlineData("unknown", "all")]
    [InlineData("", "all")]
    [InlineData(null, "all")]
    public void TriggerScopeUsesCanonicalValues(string? input, string expected)
        => Assert.Equal(expected, CardReminderConfig.NormalizeTriggerScope(input));
}
