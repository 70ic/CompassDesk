using System.Text.Json;
using System.Text.RegularExpressions;
using CompassDesk.Contracts.Events;
using CompassDesk.Core.Events;
using CompassDesk.Core.Localization;
using Serilog;
using Xunit;

namespace CompassDesk.Tests;

public sealed class LocalizationTests
{
    private static string ResolveRepoTranslateDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "translate");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "zh-CN.json")))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repo translate/ directory from " + AppContext.BaseDirectory);
    }

    private static Dictionary<string, string> LoadFlatEntries(string filePath)
    {
        var raw = File.ReadAllText(filePath);
        using var doc = JsonDocument.Parse(raw);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (string.Equals(prop.Name, "_meta", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            Assert.Equal(JsonValueKind.String, prop.Value.ValueKind);
            map[prop.Name] = prop.Value.GetString() ?? string.Empty;
        }
        return map;
    }

    [Fact]
    public void TranslationFiles_HaveIdenticalKeys_NoEmptyValues_AndNoChineseInEnglish()
    {
        var translateDir = ResolveRepoTranslateDirectory();
        var zhPath = Path.Combine(translateDir, "zh-CN.json");
        var enPath = Path.Combine(translateDir, "en-US.json");

        Assert.True(File.Exists(zhPath), "Missing zh-CN.json");
        Assert.True(File.Exists(enPath), "Missing en-US.json");

        var zh = LoadFlatEntries(zhPath);
        var en = LoadFlatEntries(enPath);

        var missingInEn = zh.Keys.Except(en.Keys, StringComparer.Ordinal).OrderBy(k => k).ToList();
        var missingInZh = en.Keys.Except(zh.Keys, StringComparer.Ordinal).OrderBy(k => k).ToList();

        Assert.True(missingInEn.Count == 0, "Keys missing in en-US.json: " + string.Join(", ", missingInEn));
        Assert.True(missingInZh.Count == 0, "Keys missing in zh-CN.json: " + string.Join(", ", missingInZh));

        var emptyZh = zh.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => kv.Key).ToList();
        var emptyEn = en.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => kv.Key).ToList();
        Assert.True(emptyZh.Count == 0, "Empty values in zh-CN.json: " + string.Join(", ", emptyZh));
        Assert.True(emptyEn.Count == 0, "Empty values in en-US.json: " + string.Join(", ", emptyEn));

        var cjkRegex = new Regex(@"[\u4e00-\u9fff]");
        var leakedChinese = en.Where(kv => cjkRegex.IsMatch(kv.Value)).Select(kv => $"{kv.Key}={kv.Value}").ToList();
        Assert.True(leakedChinese.Count == 0, "Chinese characters leaked into en-US.json: " + string.Join(" | ", leakedChinese));

        var placeholderRegex = new Regex(@"\{\d+\}");
        foreach (var key in zh.Keys)
        {
            var zhPlaceholders = placeholderRegex.Matches(zh[key]).Select(m => m.Value).Distinct().OrderBy(x => x).ToList();
            var enPlaceholders = placeholderRegex.Matches(en[key]).Select(m => m.Value).Distinct().OrderBy(x => x).ToList();
            Assert.True(zhPlaceholders.SequenceEqual(enPlaceholders),
                $"Placeholder mismatch for key '{key}': zh=[{string.Join(",", zhPlaceholders)}] en=[{string.Join(",", enPlaceholders)}]");
        }
    }

    [Fact]
    public void LocalizationService_DiscoversSwitchesAndRaisesEvents()
    {
        var translateDir = ResolveRepoTranslateDirectory();
        var logger = new LoggerConfiguration().CreateLogger();
        var bus = new InProcessEventBus(logger);
        string? eventCode = null;
        string? callbackCode = null;

        bus.Subscribe<LanguageChangedEvent>(evt => eventCode = evt.LanguageCode);

        var service = new LocalizationService(translateDir, bus, logger, "zh-CN");
        service.LanguageChanged += code => callbackCode = code;

        Assert.True(service.AvailableLanguages.Count >= 2);
        Assert.Equal("zh-CN", service.CurrentLanguage);
        Assert.Equal("设置", service.Get("settings.title"));

        Assert.True(service.SetLanguage("en-US"));
        Assert.Equal("en-US", service.CurrentLanguage);
        Assert.Equal("en-US", eventCode);
        Assert.Equal("en-US", callbackCode);
        Assert.Equal("Settings", service.Get("settings.title"));
        Assert.Equal("Modules 8/8", service.Format("overview.status.modules", 8, 8));
        Assert.Equal("missing.key.sample", service.Get("missing.key.sample"));
        Assert.False(service.SetLanguage("xx-NOPE"));
    }
}
