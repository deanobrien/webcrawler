using System.Text.Json;

namespace WebCrawler;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        var cfg = Config.Load(args);
        string runId = Guid.NewGuid().ToString();
        DateTime startUtc = DateTime.UtcNow;

        // Output dir: runs\{yyyyMMdd-HHmmss}\ next to the working directory.
        string baseDir = Directory.GetCurrentDirectory();
        string runDir = Path.Combine(baseDir, "runs", startUtc.ToLocalTime().ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(runDir);
        string csvPath = Path.Combine(runDir, "results.csv");
        string manifestPath = Path.Combine(runDir, "manifest.json");

        Console.WriteLine("=== Web Crawler ===");
        Console.WriteLine($"runId          : {runId}");
        Console.WriteLine($"allowedHosts   : {string.Join(", ", cfg.EffectiveHosts())}");
        Console.WriteLine($"maxDepth       : {cfg.MaxDepth}");
        Console.WriteLine($"maxTotalPages  : {cfg.MaxTotalPages}");
        Console.WriteLine($"concurrency    : {cfg.Concurrency}");
        Console.WriteLine($"timeoutSec     : {cfg.RequestTimeoutSec}");
        Console.WriteLine($"includeSitemap : {cfg.IncludeSitemap}");
        Console.WriteLine($"outputDir      : {runDir}");
        Console.WriteLine();

        // Load seeds.
        List<Seed> seeds;
        string seedsPath = ResolveSeedsPath(cfg.SeedsFile, baseDir);
        try
        {
            string seedsJson = File.ReadAllText(seedsPath); // System.Text.Json handles BOM
            seeds = JsonSerializer.Deserialize<List<Seed>>(seedsJson,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? new List<Seed>();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FATAL could not read seeds file '{seedsPath}': {ex.Message}");
            return 2;
        }
        Console.WriteLine($"[seed] loaded {seeds.Count} seeds from {seedsPath}");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true; // do not hard-kill; let us flush the manifest
            Console.WriteLine();
            Console.WriteLine("[ctrl+c] cancellation requested - draining and flushing manifest...");
            cts.Cancel();
        };

        var writer = new ResultWriter(csvPath);
        var crawler = new Crawler(cfg, writer, runId, cts.Token);

        // Periodic-manifest writer: every ManifestIntervalSec, snapshot results and write an
        // interim manifest.json so a crash/stall mid-run never loses the data gathered so far.
        // Cancelled in the finally once the crawl completes; the FINAL write below overwrites it
        // with the complete data. Each write is wrapped so a write error never disturbs the crawl.
        using var manifestCts = new CancellationTokenSource();
        Task periodicManifest = Task.Run(async () =>
        {
            try
            {
                while (!manifestCts.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, cfg.ManifestIntervalSec)), manifestCts.Token)
                        .ConfigureAwait(false);
                    try
                    {
                        ManifestWriter.Write(manifestPath, runId, startUtc, DateTime.UtcNow, cfg, crawler.SnapshotResults());
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[manifest] WARN interim write failed: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException) { /* expected on shutdown */ }
        });

        try
        {
            await crawler.SeedAsync(seeds);
            await crawler.RunAsync();
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("[run] cancelled.");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[run] ERROR {ex.Message}");
        }
        finally
        {
            manifestCts.Cancel();
            try { await periodicManifest.ConfigureAwait(false); } catch { /* ignore */ }
            writer.Dispose();
            crawler.Dispose();
        }

        DateTime endUtc = DateTime.UtcNow;
        var results = crawler.Results;

        ManifestWriter.Write(manifestPath, runId, startUtc, endUtc, cfg, results);

        PrintSummary(results, startUtc, endUtc, runDir);
        return 0;
    }

    private static string ResolveSeedsPath(string seedsFile, string baseDir)
    {
        if (Path.IsPathRooted(seedsFile) && File.Exists(seedsFile)) return seedsFile;
        string cwd = Path.Combine(baseDir, seedsFile);
        if (File.Exists(cwd)) return cwd;
        string beside = Path.Combine(AppContext.BaseDirectory, seedsFile);
        if (File.Exists(beside)) return beside;
        return seedsFile; // let it fail with a clear message
    }

    private static void PrintSummary(IReadOnlyList<CrawlResult> results, DateTime startUtc, DateTime endUtc, string runDir)
    {
        Console.WriteLine();
        Console.WriteLine("=== Run Summary ===");
        Console.WriteLine($"duration       : {(endUtc - startUtc).TotalSeconds:F1}s");
        Console.WriteLine($"total fetched  : {results.Count}");

        var byStatus = results.GroupBy(r => r.HttpStatus).OrderBy(g => g.Key);
        Console.WriteLine("by status:");
        foreach (var g in byStatus)
        {
            string label = g.Key == 0 ? "ERR(exception)" : g.Key.ToString();
            Console.WriteLine($"  {label,-16} {g.Count()}");
        }

        var byHost = results.GroupBy(r => r.Host).OrderBy(g => g.Key);
        Console.WriteLine("by host:");
        foreach (var g in byHost)
        {
            int hostErrors = g.Count(r => r.HttpStatus == 0 || r.HttpStatus >= 400 || r.ErrorSignatureFound);
            Console.WriteLine($"  {g.Key}  fetched={g.Count()}  errors={hostErrors}");
        }

        Console.WriteLine($"error signatures : {results.Count(r => r.ErrorSignatureFound)}");
        Console.WriteLine($"exceptions       : {results.Count(r => !string.IsNullOrEmpty(r.Exception))}");

        var slowest = results.OrderByDescending(r => r.TotalMs).Take(10).ToList();
        if (slowest.Count > 0)
        {
            Console.WriteLine("slowest 10 (totalMs):");
            foreach (var r in slowest)
                Console.WriteLine($"  {r.TotalMs,8}ms  [{r.HttpStatus}]  {r.Url}");
        }

        Console.WriteLine();
        Console.WriteLine($"results.csv  -> {Path.Combine(runDir, "results.csv")}");
        Console.WriteLine($"manifest.json-> {Path.Combine(runDir, "manifest.json")}");
    }
}
