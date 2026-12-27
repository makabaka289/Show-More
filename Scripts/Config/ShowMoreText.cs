using System.Globalization;
using System.Text.Json;
using MegaCrit.Sts2.Core.Localization;
using STS2RitsuLib.Settings;

namespace CardReminder.Scripts;

internal static class ShowMoreText
{
    private const string English = "eng";
    private const string ResourcePrefix = "CardReminder.Localization.";
    private static readonly Lazy<Dictionary<string, LocTable>> Tables = new(LoadTables);
    private static readonly Lazy<LocTable> EnglishPowers = new(() => new LocTable(
        "powers",
        JsonSerializer.Deserialize<Dictionary<string, string>>(
            Godot.FileAccess.GetFileAsString("res://localization/eng/powers.json"))!));

    public static string? CurrentLanguage => LocManager.Instance?.Language;

    public static string Get(string key) => Resolve(CurrentLanguage, key);

    internal static string Resolve(string? language, string key)
        => Tables.Value.GetValueOrDefault(language ?? English, Tables.Value[English]).GetRawText(key);

    public static ModSettingsText Setting(string key) => ModSettingsText.Dynamic(() => Get(key));

    public static string SignedAmount(int amount)
        => amount.ToString("+0;-0;0", LocManager.Instance?.CultureInfo ?? CultureInfo.InvariantCulture);

    internal static string BenefitText(ComboBenefit value)
    {
        string key = value.Kind switch
        {
            ComboBenefitKind.Damage => "combo_gain_damage",
            ComboBenefitKind.Block => "combo_gain_block",
            ComboBenefitKind.Energy => "combo_gain_energy",
            ComboBenefitKind.Discount => "combo_gain_discount",
            _ => throw new ArgumentOutOfRangeException(nameof(value))
        };
        return string.Format(LocManager.Instance?.CultureInfo ?? CultureInfo.InvariantCulture, Get(key), value.Amount);
    }

    public static string Seconds(double value)
    {
        LocManager? manager = LocManager.Instance;
        CultureInfo culture = manager?.Language is { } language && Tables.Value.ContainsKey(language)
            ? manager.CultureInfo
            : CultureInfo.InvariantCulture;
        return string.Format(culture, Get("seconds"), value);
    }

    public static string PowerName(LocString title, string fallback)
    {
        string? language = CurrentLanguage;
        if (language != null && !Tables.Value.ContainsKey(language))
        {
            return EnglishPowers.Value.HasEntry(title.LocEntryKey)
                ? EnglishPowers.Value.GetRawText(title.LocEntryKey)
                : fallback;
        }

        return title.GetFormattedText();
    }

    private static Dictionary<string, LocTable> LoadTables()
    {
        var assembly = typeof(ShowMoreText).Assembly;
        Dictionary<string, string> Read(string name)
        {
            using Stream stream = assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Missing localization resource {name}.");
            return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
                ?? throw new InvalidOperationException($"Empty localization resource {name}.");
        }

        var englishTable = new LocTable(Entry.ModId, Read(ResourcePrefix + English + ".json"));
        var tables = new Dictionary<string, LocTable>(StringComparer.OrdinalIgnoreCase) { [English] = englishTable };
        foreach (string name in assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(ResourcePrefix, StringComparison.Ordinal) || !name.EndsWith(".json", StringComparison.Ordinal))
            {
                continue;
            }

            string language = name[ResourcePrefix.Length..^".json".Length];
            if (language != English)
            {
                tables[language] = new LocTable(Entry.ModId, Read(name), englishTable);
            }
        }

        return tables;
    }
}
