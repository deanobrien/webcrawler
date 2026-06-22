using System.Text.Json;

namespace WebCrawler;

/// <summary>Builds and writes manifest.json (run-level summary for log correlation).</summary>
public static class ManifestWriter
{
    public static void Write(
        string path,
        string runId,
        DateTime startUtc,
        DateTime endUtc,
        Config cfg,
        IReadOnlyList<CrawlResult> results)
    {
        var byStatus = results
            .GroupBy(r => r.HttpStatus)
            .OrderBy(g => g.Key)
            .ToDictionary(g => g.Key.ToString(), g => g.Count());

        int errorSignatureCount = results.Count(r => r.ErrorSignatureFound);
        int exceptionCount = results.Count(r => !string.IsNullOrEmpty(r.Exception));

        var slowest = results
            .OrderByDescending(r => r.TotalMs)
            .Take(20)
            .Select(r => new
            {
                url = r.Url,
                totalMs = r.TotalMs,
                httpStatus = r.HttpStatus,
                templateName = r.TemplateName
            })
            .ToList();

        var byTemplateAvgMs = results
            .Where(r => !string.IsNullOrEmpty(r.TemplateName))
            .GroupBy(r => r.TemplateName)
            .Select(g => new
            {
                template = g.Key,
                count = g.Count(),
                avgMs = (long)g.Average(r => r.TotalMs),
                maxMs = g.Max(r => r.TotalMs)
            })
            .OrderByDescending(x => x.avgMs)
            .ToList();

        var byHost = results
            .GroupBy(r => r.Host)
            .Select(hg => new
            {
                host = hg.Key,
                totalFetched = hg.Count(),
                byStatus = hg
                    .GroupBy(r => r.HttpStatus)
                    .OrderBy(g => g.Key)
                    .ToDictionary(g => g.Key.ToString(), g => g.Count()),
                errorSignatureCount = hg.Count(r => r.ErrorSignatureFound),
                exceptionCount = hg.Count(r => !string.IsNullOrEmpty(r.Exception)),
                slowest = hg
                    .OrderByDescending(r => r.TotalMs)
                    .Take(10)
                    .Select(r => new
                    {
                        url = r.Url,
                        totalMs = r.TotalMs,
                        httpStatus = r.HttpStatus,
                        templateName = r.TemplateName
                    })
                    .ToList(),
                byTemplateAvgMs = hg
                    .Where(r => !string.IsNullOrEmpty(r.TemplateName))
                    .GroupBy(r => r.TemplateName)
                    .Select(g => new
                    {
                        template = g.Key,
                        count = g.Count(),
                        avgMs = (long)g.Average(r => r.TotalMs),
                        maxMs = g.Max(r => r.TotalMs)
                    })
                    .OrderByDescending(x => x.avgMs)
                    .ToList()
            })
            .ToList();

        var manifest = new
        {
            runId,
            startUtc = startUtc.ToString("o"),
            endUtc = endUtc.ToString("o"),
            durationSec = (long)(endUtc - startUtc).TotalSeconds,
            allowedHost = cfg.AllowedHost,
            allowedHosts = cfg.EffectiveHosts(),
            config = cfg.Snapshot(),
            totalFetched = results.Count,
            byStatus,
            errorSignatureCount,
            exceptionCount,
            slowest,
            byTemplateAvgMs,
            byHost
        };

        var opts = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(path, JsonSerializer.Serialize(manifest, opts));
    }
}
