using System.Text.Json;
using System.Text.Json.Serialization;

namespace WebCrawler;

/// <summary>
/// Crawler configuration. Loaded from appsettings.json, then overridden by --key value CLI args.
/// </summary>
public sealed class Config
{
    public string SeedsFile { get; set; } = "seeds.json";
    public string AllowedHost { get; set; } = "www.example.com";
    public List<string> AllowedHosts { get; set; } = new() { "www.example.com" };
    public int MaxDepth { get; set; } = 2;
    public int MaxTotalPages { get; set; } = 2000;
    public int Concurrency { get; set; } = 3;
    public int RequestTimeoutSec { get; set; } = 120;
    public bool IncludeSitemap { get; set; } = true;
    public List<string> SitemapUrls { get; set; } = new() { "https://www.example.com/sitemap.xml" };
    public int RetryCount { get; set; } = 1;

    /// <summary>No-progress watchdog: if no fetch completes for this many seconds while work is
    /// still pending, the crawl loop breaks so the run finalises (manifest is still written).</summary>
    public int StallTimeoutSec { get; set; } = 300;

    /// <summary>Interval (seconds) at which an interim manifest.json is written during the run so a
    /// crash/stall never loses the data gathered so far. The final manifest still overwrites it.</summary>
    public int ManifestIntervalSec { get; set; } = 60;

    public List<string> SkipExtensions { get; set; } = new()
    {
        ".jpg", ".jpeg", ".png", ".gif", ".svg", ".webp", ".css", ".js", ".pdf",
        ".zip", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".ico",
        ".woff", ".woff2", ".ttf", ".eot", ".mp4", ".mp3", ".rss", ".xml", ".json"
    };

    public List<string> ErrorSignatures { get; set; } = new()
    {
        "Server Error", "An error has occurred", "Could not resolve",
        "Runtime Error", "HTTP Error 500", "500 - Internal server error"
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>
    /// Loads config from appsettings.json (if present) then applies --key value CLI overrides.
    /// </summary>
    public static Config Load(string[] args)
    {
        var cfg = new Config();

        // appsettings.json is searched next to the exe and in the current directory.
        string? settingsPath = FindSettingsFile();
        if (settingsPath is not null)
        {
            try
            {
                string json = File.ReadAllText(settingsPath);
                var loaded = JsonSerializer.Deserialize<Config>(json, JsonOpts);
                if (loaded is not null)
                    cfg = loaded;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[config] WARN failed to read {settingsPath}: {ex.Message}. Using defaults.");
            }
        }

        cfg.ApplyCliOverrides(args);
        return cfg;
    }

    private static string? FindSettingsFile()
    {
        string beside = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        if (File.Exists(beside)) return beside;
        string cwd = Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json");
        if (File.Exists(cwd)) return cwd;
        return null;
    }

    private void ApplyCliOverrides(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith("--")) continue;
            string key = a.Substring(2);
            if (i + 1 >= args.Length) break;
            string val = args[++i];

            switch (key.ToLowerInvariant())
            {
                case "seedsfile": SeedsFile = val; break;
                case "allowedhost": AllowedHost = val; AllowedHosts = new() { val }; break;
                case "allowedhosts": AllowedHosts = val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(); break;
                case "maxdepth": MaxDepth = ParseInt(val, MaxDepth); break;
                case "maxtotalpages": MaxTotalPages = ParseInt(val, MaxTotalPages); break;
                case "concurrency": Concurrency = ParseInt(val, Concurrency); break;
                case "requesttimeoutsec": RequestTimeoutSec = ParseInt(val, RequestTimeoutSec); break;
                case "includesitemap": IncludeSitemap = ParseBool(val, IncludeSitemap); break;
                case "retrycount": RetryCount = ParseInt(val, RetryCount); break;
                case "stalltimeoutsec": StallTimeoutSec = ParseInt(val, StallTimeoutSec); break;
                case "manifestintervalsec": ManifestIntervalSec = ParseInt(val, ManifestIntervalSec); break;
                case "sitemapurls": SitemapUrls = val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(); break;
                default:
                    Console.Error.WriteLine($"[config] WARN unknown CLI key --{key} (ignored).");
                    break;
            }
        }
    }

    private static int ParseInt(string s, int fallback) => int.TryParse(s, out int v) ? v : fallback;
    private static bool ParseBool(string s, bool fallback) => bool.TryParse(s, out bool v) ? v : fallback;

    /// <summary>
    /// The effective set of hosts to crawl: AllowedHosts (trimmed, lowercased, non-empty, distinct)
    /// if it has any entries, otherwise a single-element list built from AllowedHost.
    /// </summary>
    public IReadOnlyList<string> EffectiveHosts()
    {
        var hosts = AllowedHosts
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim().ToLowerInvariant())
            .Where(h => h.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return hosts.Count > 0 ? hosts : new List<string> { AllowedHost.ToLowerInvariant() };
    }

    /// <summary>True if <paramref name="host"/> (case-insensitive) is one of the effective hosts.</summary>
    public bool IsAllowedHost(string host) =>
        EffectiveHosts().Any(h => string.Equals(h, host, StringComparison.OrdinalIgnoreCase));

    /// <summary>Snapshot dictionary for the manifest.</summary>
    public Dictionary<string, object> Snapshot() => new()
    {
        ["seedsFile"] = SeedsFile,
        ["allowedHost"] = AllowedHost,
        ["allowedHosts"] = EffectiveHosts(),
        ["maxDepth"] = MaxDepth,
        ["maxTotalPages"] = MaxTotalPages,
        ["concurrency"] = Concurrency,
        ["requestTimeoutSec"] = RequestTimeoutSec,
        ["includeSitemap"] = IncludeSitemap,
        ["sitemapUrls"] = SitemapUrls,
        ["retryCount"] = RetryCount,
        ["stallTimeoutSec"] = StallTimeoutSec,
        ["manifestIntervalSec"] = ManifestIntervalSec,
        ["skipExtensions"] = SkipExtensions,
        ["errorSignatures"] = ErrorSignatures
    };
}
