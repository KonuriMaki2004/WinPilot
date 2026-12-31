using System.Globalization;
using System.IO;
using System.Text.Json;

namespace WinPilot.Core.Localization;

public sealed record ResolvedLocale(
    string Tag,
    string RawLocale,
    string Source,
    bool IsRtl
);

/// <summary>
/// Resolves WinPilot's display language by following Google Antigravity's configured display language
/// (Desktop App app_storage.json, central config.json userSettings, Antigravity IDE argv.json, and env vars),
/// falling back seamlessly to the OS UI culture (matching Antigravity's "System default" behavior).
/// </summary>
public static class AppLocaleResolver
{
    private static readonly object CacheLock = new();
    private static ResolvedLocale? _cached;
    private static long _lastCheckTicks;
    private static volatile string? _overrideLanguage;

    private static readonly HashSet<string> SupportedCanonical = new(StringComparer.OrdinalIgnoreCase)
    {
        "en", "zh-Hans", "zh-Hant", "ja", "ko", "es", "fr", "de", "pt", "ru",
        "it", "vi", "th", "id", "tr", "pl", "nl", "uk", "ar", "hi"
    };

    private static readonly HashSet<string> KnownBcp47PrimarySubtags = new(StringComparer.OrdinalIgnoreCase)
    {
        "en", "zh", "ja", "jp", "ko", "kr", "es", "fr", "de", "pt", "ru", "it",
        "vi", "th", "id", "in", "tr", "pl", "nl", "uk", "ar", "hi",
        "sv", "no", "nb", "nn", "da", "fi", "cs", "sk", "hu", "ro", "bg", "el",
        "he", "iw", "fa", "ur", "bn", "ta", "te", "mr", "gu", "kn", "ml", "pa",
        "ms", "fil", "tl", "ca", "eu", "gl", "hr", "sr", "sl", "et", "lv", "lt",
        "is", "af", "sw", "am", "km", "lo", "my", "ne", "si", "ka", "hy", "az",
        "kk", "uz", "mn", "cy", "ga", "mt", "sq", "mk", "bs"
    };

    private static readonly string[] PriorityAppStorageKeys =
    [
        "agy.i18n.locale",
        "agy.i18n.language",
        "agy.i18n.selectedLocale",
        "agy.i18n.userLocale",
        "agy.i18n.displayLanguage",
        "agy.i18n.override",
        "agy.i18n.preferredLocale",
        "agy.locale",
        "agy.language",
        "jetski.i18n.locale",
        "jetski.locale",
        "jetski.language",
        "i18n.locale",
        "i18n.language",
        "displayLanguage",
        "uiLanguage",
        "locale",
        "language"
    ];

    private static readonly string[] PriorityConfigKeys =
    [
        "locale",
        "language",
        "displayLanguage",
        "uiLanguage",
        "uiLocale",
        "appLocale",
        "appLanguage",
        "preferredLocale",
        "i18nLocale"
    ];

    private static readonly string[] IgnoredKeyFragments =
    [
        "dismiss", "banner", "prompt", "seen", "tour", "nux", "welcome",
        "hint", "tip", "count", "timestamp", "spellcheck", "speech",
        "voice", "ocr", "transcription", "audio", "keyboard", "history", "dict"
    ];

    private static readonly JsonDocumentOptions LenientJsonOpts = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>
    /// Optional explicit language override (e.g. from CLI --lang or MCP winpilot_hud language).
    /// Setting null, empty, "auto", or "system" returns to following Antigravity automatically.
    /// </summary>
    public static string? OverrideLanguage
    {
        get => _overrideLanguage;
        set
        {
            string? cleaned = string.IsNullOrWhiteSpace(value) || IsSystemSentinel(value)
                ? null
                : value.Trim();
            _overrideLanguage = cleaned;
            InvalidateCache();
        }
    }

    public static void InvalidateCache()
    {
        lock (CacheLock)
        {
            _cached = null;
            _lastCheckTicks = 0;
        }
    }

    public static ResolvedLocale Resolve(bool forceRefresh = false)
    {
        long now = Environment.TickCount64;
        lock (CacheLock)
        {
            if (!forceRefresh && _cached != null && (now - _lastCheckTicks) < 500)
            {
                return _cached;
            }
        }

        var resolved = Resolve(
            explicitOverride: _overrideLanguage,
            getEnv: Environment.GetEnvironmentVariable,
            appStoragePaths: GetAntigravityAppStoragePaths(),
            configJsonPaths: GetAntigravityConfigPaths(),
            ideArgvPaths: GetAntigravityIdeArgvPaths(),
            osUiCulture: GetOsUiCultureName());

        lock (CacheLock)
        {
            _cached = resolved;
            _lastCheckTicks = now;
        }
        return resolved;
    }

    /// <summary>
    /// Deterministic, side-effect-free resolver suitable for both production and unit testing.
    /// </summary>
    public static ResolvedLocale Resolve(
        string? explicitOverride,
        Func<string, string?> getEnv,
        IReadOnlyList<string> appStoragePaths,
        IReadOnlyList<string> configJsonPaths,
        IReadOnlyList<string> ideArgvPaths,
        string osUiCulture)
    {
        string osTag = NormalizeToCanonical(osUiCulture, out _);

        // 1. Explicit runtime override (--lang / MCP set_language)
        if (!string.IsNullOrWhiteSpace(explicitOverride))
        {
            if (IsSystemSentinel(explicitOverride))
                return MakeResolved(osTag, osUiCulture, "override:system_default");

            if (TryParseLocaleValue(explicitOverride, out string tag, out string raw))
                return MakeResolved(tag, raw, "override");
        }

        // 2. WINPILOT_LANG explicit override env var
        string? wpLang = getEnv("WINPILOT_LANG");
        if (!string.IsNullOrWhiteSpace(wpLang) && !IsSystemSentinel(wpLang))
        {
            if (TryParseLocaleValue(wpLang, out string tag, out string raw))
                return MakeResolved(tag, raw, "env:WINPILOT_LANG");
        }

        // 3. Explicit Antigravity environment variables (if injected by host)
        foreach (string envKey in new[] { "ANTIGRAVITY_LOCALE", "ANTIGRAVITY_LANG", "AGY_LOCALE", "AGY_LANG" })
        {
            string? val = getEnv(envKey);
            if (string.IsNullOrWhiteSpace(val)) continue;
            if (IsSystemSentinel(val))
                return MakeResolved(osTag, osUiCulture, $"antigravity_env:{envKey}:system_default");
            if (TryParseLocaleValue(val, out string tag, out string raw))
                return MakeResolved(tag, raw, $"antigravity_env:{envKey}");
        }

        // 4. Antigravity Desktop App (app_storage.json) & Central Config (config.json userSettings)
        //    If both specify a locale, prefer whichever file was updated more recently.
        var appCandidate = FindNewestCandidate(appStoragePaths, TryReadAppStorageLocale, "antigravity_app_storage");
        var cfgCandidate = FindNewestCandidate(configJsonPaths, TryReadConfigJsonLocale, "antigravity_config");

        FileLocaleCandidate? chosen = PickPreferredCandidate(appCandidate, cfgCandidate);
        if (chosen != null)
        {
            if (chosen.IsSystemDefault)
                return MakeResolved(osTag, osUiCulture, $"{chosen.Source}:system_default");
            return MakeResolved(chosen.CanonicalTag, chosen.RawValue, chosen.Source);
        }

        // 5. Antigravity IDE (VS Code / Electron host argv.json)
        var ideCandidate = FindNewestCandidate(ideArgvPaths, TryReadArgvLocale, "antigravity_ide");
        if (ideCandidate != null)
        {
            if (ideCandidate.IsSystemDefault)
                return MakeResolved(osTag, osUiCulture, "antigravity_ide:system_default");
            return MakeResolved(ideCandidate.CanonicalTag, ideCandidate.RawValue, ideCandidate.Source);
        }

        // 6. Standard POSIX locale env vars (if set by shell/user)
        foreach (string envKey in new[] { "LC_ALL", "LC_MESSAGES", "LANG" })
        {
            string? val = getEnv(envKey);
            if (string.IsNullOrWhiteSpace(val)) continue;
            string cleaned = val.Trim();
            if (cleaned.Equals("C", StringComparison.OrdinalIgnoreCase) ||
                cleaned.Equals("POSIX", StringComparison.OrdinalIgnoreCase))
                continue;
            if (TryParseLocaleValue(cleaned, out string tag, out string raw))
                return MakeResolved(tag, raw, $"env:{envKey}");
        }

        // 7. System default (matches Antigravity's default "System default" setting)
        return MakeResolved(osTag, string.IsNullOrWhiteSpace(osUiCulture) ? "en" : osUiCulture, "system_default");
    }

    public static IReadOnlyList<string> GetWatchableConfigFiles()
    {
        var files = new List<string>();
        files.AddRange(GetAntigravityAppStoragePaths());
        files.AddRange(GetAntigravityConfigPaths());
        files.AddRange(GetAntigravityIdeArgvPaths());
        return files.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static IReadOnlyList<string> GetAntigravityAppStoragePaths()
    {
        var list = new List<string>();
        string? portFile = Environment.GetEnvironmentVariable("AGY_BROWSER_ACTIVE_PORT_FILE");
        if (!string.IsNullOrWhiteSpace(portFile))
        {
            string? dir = Path.GetDirectoryName(portFile);
            if (!string.IsNullOrEmpty(dir))
                list.Add(Path.Combine(dir, "app_storage.json"));
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(appData))
        {
            list.Add(Path.Combine(appData, "Antigravity", "app_storage.json"));
        }

        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static IReadOnlyList<string> GetAntigravityConfigPaths()
    {
        var list = new List<string>();
        string? geminiDir = Environment.GetEnvironmentVariable("ANTIGRAVITY_GEMINI_DIR");
        string relDir = Environment.GetEnvironmentVariable("ANTIGRAVITY_CONFIG_REL_DIR") ?? "config";

        if (!string.IsNullOrWhiteSpace(geminiDir))
        {
            list.Add(Path.Combine(geminiDir, relDir, "config.json"));
        }

        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile))
        {
            list.Add(Path.Combine(profile, ".gemini", "config", "config.json"));
        }

        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static IReadOnlyList<string> GetAntigravityIdeArgvPaths()
    {
        var list = new List<string>();
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        if (!string.IsNullOrEmpty(profile))
        {
            list.Add(Path.Combine(profile, ".antigravity", "argv.json"));
            list.Add(Path.Combine(profile, ".gemini", "antigravity-ide", "argv.json"));
        }
        if (!string.IsNullOrEmpty(appData))
        {
            list.Add(Path.Combine(appData, "Antigravity", "User", "argv.json"));
            list.Add(Path.Combine(appData, "Antigravity-IDE", "argv.json"));
        }

        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string NormalizeToCanonical(string? input, out bool recognized)
    {
        recognized = false;
        if (string.IsNullOrWhiteSpace(input)) return "en";

        string raw = UnwrapQuotedString(input).Trim();
        if (string.IsNullOrEmpty(raw)) return "en";

        // Strip POSIX encoding/modifier suffix (e.g. "zh_CN.UTF-8@euro")
        int dot = raw.IndexOf('.');
        if (dot > 0) raw = raw[..dot];
        int at = raw.IndexOf('@');
        if (at > 0) raw = raw[..at];

        // Strip protobuf-style enum prefixes (e.g. "LOCALE_ZH_CN", "LANGUAGE_EN_US")
        string upper = raw.ToUpperInvariant();
        foreach (string prefix in new[]
        {
            "DISPLAY_LANGUAGE_", "UI_LANGUAGE_", "APP_LANGUAGE_",
            "UI_LOCALE_", "APP_LOCALE_", "I18N_LOCALE_",
            "LOCALE_", "LANGUAGE_", "LANG_"
        })
        {
            if (upper.StartsWith(prefix, StringComparison.Ordinal))
            {
                raw = raw[prefix.Length..];
                break;
            }
        }

        string norm = raw.Trim().Replace('_', '-').ToLowerInvariant();
        if (string.IsNullOrEmpty(norm)) return "en";

        // Common human-readable language names
        switch (norm)
        {
            case "english": recognized = true; return "en";
            case "chinese":
            case "simplified-chinese":
            case "chinese-simplified":
            case "简体中文":
            case "中文":
                recognized = true; return "zh-Hans";
            case "traditional-chinese":
            case "chinese-traditional":
            case "繁體中文":
            case "繁体中文":
                recognized = true; return "zh-Hant";
            case "japanese":
            case "日本語":
                recognized = true; return "ja";
            case "korean":
            case "한국어":
                recognized = true; return "ko";
            case "spanish":
            case "español":
                recognized = true; return "es";
            case "french":
            case "français":
                recognized = true; return "fr";
            case "german":
            case "deutsch":
                recognized = true; return "de";
            case "portuguese":
            case "português":
                recognized = true; return "pt";
            case "russian":
            case "русский":
                recognized = true; return "ru";
            case "italian":
            case "italiano":
                recognized = true; return "it";
            case "vietnamese":
            case "tiếng việt":
                recognized = true; return "vi";
            case "thai":
            case "ไทย":
                recognized = true; return "th";
            case "indonesian":
            case "bahasa indonesia":
                recognized = true; return "id";
            case "turkish":
            case "türkçe":
                recognized = true; return "tr";
            case "polish":
            case "polski":
                recognized = true; return "pl";
            case "dutch":
            case "nederlands":
                recognized = true; return "nl";
            case "ukrainian":
            case "українська":
                recognized = true; return "uk";
            case "arabic":
            case "العربية":
                recognized = true; return "ar";
            case "hindi":
            case "हिन्दी":
                recognized = true; return "hi";
        }

        string[] parts = norm.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "en";

        string primary = parts[0];
        if (!KnownBcp47PrimarySubtags.Contains(primary))
        {
            return "en";
        }

        // Validate remaining subtags look like real BCP-47 script/region tokens (2-4 alnum)
        for (int i = 1; i < parts.Length; i++)
        {
            if (parts[i].Length is < 2 or > 8 || !parts[i].All(char.IsLetterOrDigit))
                return "en";
        }

        recognized = true;

        if (primary == "zh")
        {
            bool isHant = parts.Skip(1).Any(p => p is "tw" or "hk" or "mo" or "hant" or "cht");
            return isHant ? "zh-Hant" : "zh-Hans";
        }

        string mapped = primary switch
        {
            "jp" => "ja",
            "kr" => "ko",
            "in" => "id",
            _ => primary
        };

        return SupportedCanonical.Contains(mapped) ? mapped : "en";
    }

    public static bool IsSystemSentinel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string s = UnwrapQuotedString(value).Trim().Replace('-', '_').ToUpperInvariant();
        return s is "AUTO" or "SYSTEM" or "DEFAULT" or "INHERIT" or "OS" or "UNSPECIFIED"
            or "SYSTEM_DEFAULT" or "OS_DEFAULT" or "FOLLOW_SYSTEM"
            || s.EndsWith("_SYSTEM_DEFAULT", StringComparison.Ordinal)
            || s.EndsWith("_DEFAULT", StringComparison.Ordinal)
            || s.EndsWith("_INHERIT", StringComparison.Ordinal)
            || s.EndsWith("_UNSPECIFIED", StringComparison.Ordinal)
            || s.EndsWith("_AUTO", StringComparison.Ordinal);
    }

    private static bool TryParseLocaleValue(string? value, out string canonicalTag, out string rawValue)
    {
        canonicalTag = "en";
        rawValue = "";
        if (string.IsNullOrWhiteSpace(value)) return false;

        string unwrapped = UnwrapQuotedString(value).Trim();
        if (string.IsNullOrEmpty(unwrapped)) return false;
        if (unwrapped.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            unwrapped.Equals("false", StringComparison.OrdinalIgnoreCase) ||
            unwrapped.Equals("null", StringComparison.OrdinalIgnoreCase))
            return false;

        string tag = NormalizeToCanonical(unwrapped, out bool recognized);
        if (!recognized) return false;

        canonicalTag = tag;
        rawValue = unwrapped;
        return true;
    }

    private sealed record FileLocaleCandidate(
        string CanonicalTag,
        string RawValue,
        string Source,
        bool IsSystemDefault,
        DateTime LastWriteUtc
    );

    private static FileLocaleCandidate? FindNewestCandidate(
        IReadOnlyList<string> paths,
        Func<string, (bool found, bool isSystem, string tag, string raw)> reader,
        string source)
    {
        FileLocaleCandidate? best = null;
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            var (found, isSystem, tag, raw) = reader(path);
            if (!found) continue;

            DateTime mtime;
            try { mtime = File.GetLastWriteTimeUtc(path); }
            catch { mtime = DateTime.MinValue; }

            var cand = new FileLocaleCandidate(tag, raw, source, isSystem, mtime);
            if (best == null || cand.LastWriteUtc > best.LastWriteUtc)
            {
                best = cand;
            }
        }
        return best;
    }

    private static FileLocaleCandidate? PickPreferredCandidate(FileLocaleCandidate? app, FileLocaleCandidate? cfg)
    {
        if (app == null) return cfg;
        if (cfg == null) return app;
        return cfg.LastWriteUtc > app.LastWriteUtc ? cfg : app;
    }

    private static (bool found, bool isSystem, string tag, string raw) TryReadAppStorageLocale(string path)
    {
        try
        {
            using var doc = ParseSharedJson(path);
            if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object)
                return (false, false, "", "");

            var root = doc.RootElement;

            // Step 1: Prioritized well-known keys
            foreach (string key in PriorityAppStorageKeys)
            {
                if (TryGetPropertyIgnoreCase(root, key, out var el) &&
                    TryExtractFromJsonElement(el, out bool isSys, out string tag, out string raw))
                {
                    return (true, isSys, tag, raw);
                }
            }

            // Step 2: Dynamic scan for any agy.i18n.* / jetski.i18n.* / i18n.* locale setting
            foreach (var prop in root.EnumerateObject())
            {
                string name = prop.Name;
                if (!(name.StartsWith("agy.i18n.", StringComparison.OrdinalIgnoreCase) ||
                      name.StartsWith("jetski.i18n.", StringComparison.OrdinalIgnoreCase) ||
                      name.StartsWith("i18n.", StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (ContainsIgnoredFragment(name)) continue;

                if (TryExtractFromJsonElement(prop.Value, out bool isSys, out string tag, out string raw))
                {
                    return (true, isSys, tag, raw);
                }
            }
        }
        catch { }
        return (false, false, "", "");
    }

    private static (bool found, bool isSystem, string tag, string raw) TryReadConfigJsonLocale(string path)
    {
        try
        {
            using var doc = ParseSharedJson(path);
            if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object)
                return (false, false, "", "");

            var root = doc.RootElement;
            if (TryGetPropertyIgnoreCase(root, "userSettings", out var us) && us.ValueKind == JsonValueKind.Object)
            {
                var fromUser = TryReadLocaleFromSettingsObject(us);
                if (fromUser.found) return fromUser;
            }

            return TryReadLocaleFromSettingsObject(root);
        }
        catch { }
        return (false, false, "", "");
    }

    private static (bool found, bool isSystem, string tag, string raw) TryReadLocaleFromSettingsObject(JsonElement obj)
    {
        foreach (string key in PriorityConfigKeys)
        {
            if (TryGetPropertyIgnoreCase(obj, key, out var el) &&
                TryExtractFromJsonElement(el, out bool isSys, out string tag, out string raw))
            {
                return (true, isSys, tag, raw);
            }
        }

        foreach (var prop in obj.EnumerateObject())
        {
            string name = prop.Name;
            if (!(name.EndsWith("Locale", StringComparison.OrdinalIgnoreCase) ||
                  name.EndsWith("Language", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (ContainsIgnoredFragment(name)) continue;

            if (TryExtractFromJsonElement(prop.Value, out bool isSys, out string tag, out string raw))
            {
                return (true, isSys, tag, raw);
            }
        }

        return (false, false, "", "");
    }

    private static (bool found, bool isSystem, string tag, string raw) TryReadArgvLocale(string path)
    {
        try
        {
            using var doc = ParseSharedJson(path);
            if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object)
                return (false, false, "", "");

            if (TryGetPropertyIgnoreCase(doc.RootElement, "locale", out var el) &&
                TryExtractFromJsonElement(el, out bool isSys, out string tag, out string raw))
            {
                return (true, isSys, tag, raw);
            }
        }
        catch { }
        return (false, false, "", "");
    }

    private static bool TryExtractFromJsonElement(JsonElement el, out bool isSystem, out string tag, out string raw)
    {
        isSystem = false;
        tag = "";
        raw = "";

        if (el.ValueKind == JsonValueKind.String)
        {
            string? s = el.GetString();
            if (string.IsNullOrWhiteSpace(s)) return false;

            string trimmed = s.Trim();
            // Handle stringified JSON object stored in localStorage / app_storage.json
            if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
            {
                try
                {
                    using var inner = JsonDocument.Parse(trimmed, LenientJsonOpts);
                    return TryExtractFromJsonElement(inner.RootElement, out isSystem, out tag, out raw);
                }
                catch { }
            }

            if (IsSystemSentinel(trimmed))
            {
                isSystem = true;
                raw = UnwrapQuotedString(trimmed);
                return true;
            }
            return TryParseLocaleValue(trimmed, out tag, out raw);
        }

        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (string key in new[] { "locale", "language", "selectedLocale", "displayLanguage", "value" })
            {
                if (TryGetPropertyIgnoreCase(el, key, out var child) &&
                    TryExtractFromJsonElement(child, out isSystem, out tag, out raw))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static JsonDocument? ParseSharedJson(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonDocument.Parse(fs, LenientJsonOpts);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool ContainsIgnoredFragment(string name)
    {
        foreach (string frag in IgnoredKeyFragments)
        {
            if (name.Contains(frag, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string UnwrapQuotedString(string s)
    {
        string cur = s.Trim();
        while (cur.Length >= 2 && cur[0] == '"' && cur[^1] == '"')
        {
            try
            {
                string? unescaped = JsonSerializer.Deserialize<string>(cur);
                if (unescaped == null || unescaped == cur) break;
                cur = unescaped.Trim();
            }
            catch
            {
                cur = cur[1..^1].Trim();
            }
        }
        return cur;
    }

    private static string GetOsUiCultureName()
    {
        string name = CultureInfo.CurrentUICulture.Name;
        if (!string.IsNullOrWhiteSpace(name)) return name;
        name = CultureInfo.InstalledUICulture.Name;
        return string.IsNullOrWhiteSpace(name) ? "en-US" : name;
    }

    private static ResolvedLocale MakeResolved(string canonicalTag, string rawLocale, string source)
    {
        string tag = SupportedCanonical.Contains(canonicalTag) ? canonicalTag : "en";
        return new ResolvedLocale(tag, rawLocale, source, IsRtl: tag.Equals("ar", StringComparison.OrdinalIgnoreCase));
    }
}
