using System.Text.Json;
using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;
using Serilog;

namespace CompassDesk.Core.Localization;

/// <summary>
/// Loads flat key/value JSON translation files from translate/*.json
/// with _meta.code and _meta.name metadata, supports hot reloading and live language switching.
/// </summary>
public sealed class LocalizationService : ILocalizationService
{
    private readonly IEventBus _eventBus;
    private readonly ILogger _logger;
    private readonly object _lock = new();

    private readonly Dictionary<string, Dictionary<string, string>> _catalogs = new(StringComparer.OrdinalIgnoreCase);
    private List<LanguageOption> _availableLanguages = new();
    private string _currentLanguage = "zh-CN";
    private Dictionary<string, string> _activeMap = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _fallbackMap = new(StringComparer.OrdinalIgnoreCase);

    public string TranslateDirectory { get; }

    public string CurrentLanguage
    {
        get { lock (_lock) { return _currentLanguage; } }
    }

    public IReadOnlyList<LanguageOption> AvailableLanguages
    {
        get { lock (_lock) { return _availableLanguages.ToList(); } }
    }

    public event Action<string>? LanguageChanged;

    public LocalizationService(string translateDirectory, IEventBus eventBus, ILogger logger, string initialLanguage = "zh-CN")
    {
        TranslateDirectory = Path.GetFullPath(translateDirectory);
        _eventBus = eventBus;
        _logger = logger;
        _currentLanguage = string.IsNullOrWhiteSpace(initialLanguage) ? "zh-CN" : initialLanguage.Trim();

        Directory.CreateDirectory(TranslateDirectory);
        ReloadAvailableLanguages();
        ApplyLanguageInternal(_currentLanguage, notify: false);
    }

    public void ReloadAvailableLanguages()
    {
        Directory.CreateDirectory(TranslateDirectory);
        var discovered = new List<LanguageOption>();
        var catalogs = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        string[] files;
        try
        {
            files = Directory.GetFiles(TranslateDirectory, "*.json", SearchOption.TopDirectoryOnly)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Warning(ex, "Failed to enumerate translation directory: {Directory}", TranslateDirectory);
            return;
        }

        foreach (var file in files)
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    _logger.Warning("Ignoring translation file with non-object root: {File}", file);
                    continue;
                }

                var fallbackCode = Path.GetFileNameWithoutExtension(file);
                var code = fallbackCode;
                var displayName = fallbackCode;
                var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "_meta", StringComparison.OrdinalIgnoreCase) &&
                        prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        if (prop.Value.TryGetProperty("code", out var cProp) && cProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cProp.GetString()))
                        {
                            code = cProp.GetString()!.Trim();
                        }
                        if (prop.Value.TryGetProperty("name", out var nProp) && nProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nProp.GetString()))
                        {
                            displayName = nProp.GetString()!.Trim();
                        }
                        continue;
                    }

                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        entries[prop.Name] = prop.Value.GetString() ?? string.Empty;
                    }
                }

                catalogs[code] = entries;
                discovered.Add(new LanguageOption(code, displayName, file));
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to load translation file: {File}", file);
            }
        }

        // Deterministic ordering: zh-CN first, en-US second, then alphabetical by display name.
        discovered = discovered
            .GroupBy(l => l.Code, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(l => l.Code.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) ? 0 :
                           l.Code.Equals("en-US", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .ThenBy(l => l.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        lock (_lock)
        {
            _catalogs.Clear();
            foreach (var kv in catalogs)
            {
                _catalogs[kv.Key] = kv.Value;
            }
            _availableLanguages = discovered;

            if (_catalogs.TryGetValue("en-US", out var enMap))
            {
                _fallbackMap = enMap;
            }
            else if (_catalogs.TryGetValue("zh-CN", out var zhMap))
            {
                _fallbackMap = zhMap;
            }
            else
            {
                _fallbackMap = _catalogs.Values.FirstOrDefault() ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            if (_catalogs.TryGetValue(_currentLanguage, out var active))
            {
                _activeMap = active;
            }
            else if (_catalogs.TryGetValue("zh-CN", out var zhFallback))
            {
                _currentLanguage = "zh-CN";
                _activeMap = zhFallback;
            }
            else if (_availableLanguages.Count > 0)
            {
                _currentLanguage = _availableLanguages[0].Code;
                _activeMap = _catalogs[_currentLanguage];
            }
            else
            {
                _activeMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        _logger.Information("Loaded {Count} language packs from {Directory}: {Codes}",
            discovered.Count,
            TranslateDirectory,
            string.Join(", ", discovered.Select(d => d.Code)));
    }

    public bool SetLanguage(string languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            return false;
        }

        return ApplyLanguageInternal(languageCode.Trim(), notify: true);
    }

    private bool ApplyLanguageInternal(string languageCode, bool notify)
    {
        bool changed;
        string appliedCode;

        lock (_lock)
        {
            if (!_catalogs.TryGetValue(languageCode, out var map))
            {
                _logger.Warning("Language pack '{Code}' not found in {Directory}.", languageCode, TranslateDirectory);
                return false;
            }

            changed = !string.Equals(_currentLanguage, languageCode, StringComparison.OrdinalIgnoreCase) || _activeMap != map;
            _currentLanguage = _availableLanguages.FirstOrDefault(l => string.Equals(l.Code, languageCode, StringComparison.OrdinalIgnoreCase))?.Code ?? languageCode;
            _activeMap = map;
            appliedCode = _currentLanguage;
        }

        if (notify && changed)
        {
            _logger.Information("Switched language to {LanguageCode}", appliedCode);
            LanguageChanged?.Invoke(appliedCode);
            _eventBus.Publish(new LanguageChangedEvent(appliedCode));
        }

        return true;
    }

    public string Get(string key)
    {
        if (TryGet(key, out var value))
        {
            return value;
        }
        return key ?? string.Empty;
    }

    public bool TryGet(string key, out string value)
    {
        if (string.IsNullOrEmpty(key))
        {
            value = string.Empty;
            return false;
        }

        lock (_lock)
        {
            if (_activeMap.TryGetValue(key, out var activeValue))
            {
                value = activeValue;
                return true;
            }

            if (_fallbackMap.TryGetValue(key, out var fallbackValue))
            {
                value = fallbackValue;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    public string Format(string key, params object[] args)
    {
        var template = Get(key);
        if (args is null || args.Length == 0)
        {
            return template;
        }

        try
        {
            return string.Format(template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }
}
