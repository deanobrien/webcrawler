using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace WebCrawler;

/// <summary>
/// Bounded-concurrency BFS crawler over one or more allowed hosts. Records timing/status
/// for every fetch, expands HTML links up to maxDepth, and respects maxTotalPages per host.
/// </summary>
public sealed partial class Crawler
{
    private readonly Config _cfg;
    private readonly ResultWriter _writer;
    private readonly string _runId;
    private readonly HttpClient _http;
    private readonly CancellationToken _cancel;

    // Global dedupe set keyed by normalized URL.
    private readonly ConcurrentDictionary<string, byte> _seen = new(StringComparer.OrdinalIgnoreCase);

    // Work queue + an in-flight counter so we know when the BFS is drained.
    private readonly ConcurrentQueue<CrawlItem> _queue = new();
    private int _enqueuedTotal;   // global counter, used for the progress print only
    // Per-host enqueue counter: MaxTotalPages is now a PER-HOST ceiling so each host gets full coverage.
    private readonly ConcurrentDictionary<string, int> _enqueuedPerHost = new(StringComparer.OrdinalIgnoreCase);
    private int _pending;         // queued-but-not-yet-completed
    private int _fetched;         // completed fetches (success or failure)
    private int _errors;          // exception or HTTP >= 400 or error signature

    public List<CrawlResult> Results { get; } = new();
    private readonly object _resultsLock = new();

    // Stall watchdog: last time a fetch completed (i.e. _fetched increased). Updated in
    // ProcessAsync; read by the RunAsync no-progress watchdog. UTC ticks via Interlocked
    // so it can be written from worker threads without a lock.
    private long _lastProgressUtcTicks = DateTime.UtcNow.Ticks;
    private DateTime LastProgressUtc => new DateTime(Volatile.Read(ref _lastProgressUtcTicks), DateTimeKind.Utc);

    [GeneratedRegex("href\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)')", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex HrefRegex();

    [GeneratedRegex("<loc>\\s*(.*?)\\s*</loc>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled)]
    private static partial Regex LocRegex();

    public Crawler(Config cfg, ResultWriter writer, string runId, CancellationToken cancel)
    {
        _cfg = cfg;
        _writer = writer;
        _runId = runId;
        _cancel = cancel;

        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            CookieContainer = new CookieContainer(),
            UseCookies = true,
            MaxConnectionsPerServer = cfg.Concurrency,
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(cfg.RequestTimeoutSec)
        };

        _http = new HttpClient(handler)
        {
            // The per-request hard deadline is now enforced via a linked CTS inside FetchAsync
            // (see CancelAfter), so it also covers the response BODY read. A blanket HttpClient
            // timeout would only cover up to ResponseHeadersRead and would leave a stalled body
            // read pinning a worker forever. Disable it here and rely on the per-request CTS.
            Timeout = System.Threading.Timeout.InfiniteTimeSpan
        };
        _http.DefaultRequestHeaders.UserAgent.Clear();
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"WebCrawler/1.0; run={runId}");
    }

    /// <summary>Normalizes a URL for dedupe: lowercase host, strip fragment, keep query,
    /// remove a single trailing slash from the path (trailing-slash-insensitive).</summary>
    public static string Normalize(Uri uri)
    {
        var b = new UriBuilder(uri) { Fragment = "" };
        b.Host = b.Host.ToLowerInvariant();
        b.Scheme = b.Scheme.ToLowerInvariant();
        string path = b.Path;
        if (path.Length > 1 && path.EndsWith('/'))
            path = path.TrimEnd('/');
        b.Path = path;

        // Drop default ports for a stable key.
        string portPart = (b.Scheme == "https" && b.Port == 443) || (b.Scheme == "http" && b.Port == 80)
            ? "" : (b.Port > 0 ? ":" + b.Port : "");
        string query = string.IsNullOrEmpty(b.Query) ? "" : b.Query;
        return $"{b.Scheme}://{b.Host}{portPart}{path}{query}";
    }

    /// <summary>Try to enqueue an item if not already seen and under the page cap.</summary>
    private bool TryEnqueue(string rawUrl, int depth, string template, string discoveredFrom)
    {
        if (_cancel.IsCancellationRequested) return false;
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != "http" && uri.Scheme != "https") return false;
        if (!_cfg.IsAllowedHost(uri.Host)) return false;

        string key = Normalize(uri);
        if (!_seen.TryAdd(key, 0)) return false;

        // Per-host ceiling on total fetches (each host gets its own full MaxTotalPages budget).
        string host = uri.Host.ToLowerInvariant();
        int newHostTotal = _enqueuedPerHost.AddOrUpdate(host, 1, (_, c) => c + 1);
        if (newHostTotal > _cfg.MaxTotalPages)
        {
            _enqueuedPerHost.AddOrUpdate(host, 0, (_, c) => c - 1);
            return false;
        }

        Interlocked.Increment(ref _enqueuedTotal); // global counter for the progress line

        Interlocked.Increment(ref _pending);
        _queue.Enqueue(new CrawlItem
        {
            Url = uri.ToString(),
            Depth = depth,
            TemplateName = template,
            DiscoveredFrom = discoveredFrom,
            Host = host
        });
        return true;
    }

    /// <summary>Returns <paramref name="rawUrl"/> with its host replaced by <paramref name="host"/>,
    /// preserving scheme/path/query. Returns the original string if it cannot be parsed.</summary>
    private static string RewriteHost(string rawUrl, string host)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)) return rawUrl;
        try
        {
            var b = new UriBuilder(uri) { Host = host };
            return b.Uri.ToString();
        }
        catch
        {
            return rawUrl;
        }
    }

    /// <summary>Seeds the queue from seeds.json and (optionally) sitemap(s), for EACH effective host.</summary>
    public async Task SeedAsync(IEnumerable<Seed> seeds)
    {
        var hosts = _cfg.EffectiveHosts();

        foreach (var s in seeds)
        {
            if (string.IsNullOrWhiteSpace(s.url)) continue;
            foreach (var host in hosts)
                TryEnqueue(RewriteHost(s.url, host), 0, s.t ?? "", "seed");
        }

        if (_cfg.IncludeSitemap)
        {
            // Build the per-host sitemap URL list, de-duplicated so we never fetch the same one twice.
            var sitemapUrls = new List<string>();
            var seenSitemaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var host in hosts)
            {
                foreach (var sm in _cfg.SitemapUrls)
                {
                    string rewritten = RewriteHost(sm, host);
                    if (seenSitemaps.Add(rewritten))
                        sitemapUrls.Add(rewritten);
                }
            }

            foreach (var sm in sitemapUrls)
            {
                try
                {
                    await SeedFromSitemapAsync(sm, 0).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[sitemap] WARN {sm}: {ex.Message}");
                }
            }
        }

        Console.WriteLine($"[seed] queued {_pending} URLs (seeds + sitemap).");
    }

    /// <summary>Fetches a sitemap; if it is a sitemap-index, recurses into child sitemaps
    /// (one level). Otherwise enqueues all same-host &lt;loc&gt; URLs at depth 0.</summary>
    private async Task SeedFromSitemapAsync(string sitemapUrl, int recursionDepth)
    {
        if (recursionDepth > 2) return; // guard against pathological nesting
        if (!Uri.TryCreate(sitemapUrl, UriKind.Absolute, out var uri)) return;

        string xml;
        try
        {
            using var resp = await _http.GetAsync(uri, _cancel).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Console.Error.WriteLine($"[sitemap] {sitemapUrl} -> HTTP {(int)resp.StatusCode}");
                return;
            }
            xml = await resp.Content.ReadAsStringAsync(_cancel).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[sitemap] fetch failed {sitemapUrl}: {ex.Message}");
            return;
        }

        bool isIndex = xml.Contains("<sitemapindex", StringComparison.OrdinalIgnoreCase);
        var locs = LocRegex().Matches(xml)
            .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value.Trim()))
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .ToList();

        if (isIndex)
        {
            foreach (var child in locs)
                await SeedFromSitemapAsync(child, recursionDepth + 1).ConfigureAwait(false);
        }
        else
        {
            foreach (var loc in locs)
                TryEnqueue(loc, 0, "", "sitemap");
        }
    }

    /// <summary>Runs the worker loops until the queue drains or cancellation is requested.</summary>
    public async Task RunAsync()
    {
        int workers = Math.Max(1, _cfg.Concurrency);
        using var slot = new SemaphoreSlim(workers, workers);
        var inFlight = new List<Task>();

        // Initialise the stall watchdog clock at the start of the run.
        Volatile.Write(ref _lastProgressUtcTicks, DateTime.UtcNow.Ticks);

        // Drive the queue: keep launching bounded workers until nothing pending.
        while (!_cancel.IsCancellationRequested)
        {
            if (_queue.TryDequeue(out var item))
            {
                await slot.WaitAsync(_cancel).ConfigureAwait(false);
                inFlight.Add(Task.Run(async () =>
                {
                    try { await ProcessAsync(item).ConfigureAwait(false); }
                    finally
                    {
                        slot.Release();
                        Interlocked.Decrement(ref _pending);
                    }
                }, _cancel));
            }
            else
            {
                // Nothing to dequeue. If nothing is pending either, we are done.
                int pending = Volatile.Read(ref _pending);
                if (pending == 0) break;

                // No-progress watchdog: if no fetch has completed for StallTimeoutSec while work
                // is still pending, the run is wedged (e.g. all workers stuck). Warn and break so
                // the run finalises and the manifest is written. With the per-request CTS (Change 1)
                // any in-flight tasks self-terminate within RequestTimeoutSec, so the final
                // Task.WhenAll below will not hang. We do NOT cts.Cancel() — that would falsely
                // mark in-flight fetches as cancelled.
                double stalledSec = (DateTime.UtcNow - LastProgressUtc).TotalSeconds;
                if (stalledSec > _cfg.StallTimeoutSec)
                {
                    Console.Error.WriteLine(
                        $"[watchdog] STALL: no fetch completed for {stalledSec:F0}s " +
                        $"(StallTimeoutSec={_cfg.StallTimeoutSec}), {pending} pending. " +
                        $"Breaking out of the crawl loop so the run finalises.");
                    break;
                }

                await Task.Delay(50, _cancel).ConfigureAwait(false);
            }

            inFlight.RemoveAll(t => t.IsCompleted);
        }

        try { await Task.WhenAll(inFlight).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* expected on Ctrl+C */ }
    }

    private async Task ProcessAsync(CrawlItem item)
    {
        CrawlResult result = await FetchAsync(item).ConfigureAwait(false);

        _writer.WriteRow(result);
        lock (_resultsLock) Results.Add(result);

        if (result.HttpStatus == 0 || result.HttpStatus >= 400 || result.ErrorSignatureFound)
            Interlocked.Increment(ref _errors);

        int done = Interlocked.Increment(ref _fetched);
        // Record progress for the stall watchdog (a fetch just completed).
        Volatile.Write(ref _lastProgressUtcTicks, DateTime.UtcNow.Ticks);
        if (done % 25 == 0)
            Console.WriteLine($"[fetched {done} / queued {Volatile.Read(ref _enqueuedTotal)} / errors {Volatile.Read(ref _errors)}]");
    }

    private async Task<CrawlResult> FetchAsync(CrawlItem item)
    {
        int attempt = 0;
        Exception? lastNetworkEx = null;

        while (attempt <= _cfg.RetryCount)
        {
            attempt++;
            var sw = Stopwatch.StartNew();

            // Per-attempt hard deadline. Linked to _cancel so Ctrl+C still works, but with its
            // own CancelAfter so the WHOLE request (headers + body read) is bounded. A response
            // that returns headers then stalls the body will now be cancelled by reqCts instead
            // of pinning this worker forever.
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(_cancel);
            reqCts.CancelAfter(TimeSpan.FromSeconds(_cfg.RequestTimeoutSec));

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, item.Url);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token)
                    .ConfigureAwait(false);

                long ttfb = sw.ElapsedMilliseconds;

                byte[] body = await resp.Content.ReadAsByteArrayAsync(reqCts.Token).ConfigureAwait(false);
                long total = sw.ElapsedMilliseconds;

                string contentType = resp.Content.Headers.ContentType?.ToString() ?? "";
                string finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? item.Url;

                bool isHtml = contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase);
                string html = isHtml ? DecodeBody(body, resp) : "";

                // Hidden-error scan (only meaningful for HTML).
                string matchedSig = "";
                if (isHtml && html.Length > 0)
                {
                    foreach (var sig in _cfg.ErrorSignatures)
                    {
                        if (html.Contains(sig, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedSig = sig;
                            break;
                        }
                    }
                }

                // BFS expansion (HTML + within depth + under cap).
                if (isHtml && item.Depth < _cfg.MaxDepth && !_cancel.IsCancellationRequested)
                    ExpandLinks(html, finalUrl, item.Depth + 1, item.Url);

                return new CrawlResult
                {
                    TimestampUtc = DateTime.UtcNow,
                    RunId = _runId,
                    Host = item.Host,
                    Url = item.Url,
                    FinalUrl = finalUrl,
                    HttpStatus = (int)resp.StatusCode,
                    Redirected = !string.Equals(finalUrl, item.Url, StringComparison.Ordinal),
                    TtfbMs = ttfb,
                    TotalMs = total,
                    ContentBytes = body.LongLength,
                    ContentType = contentType,
                    Depth = item.Depth,
                    TemplateName = item.TemplateName,
                    DiscoveredFrom = item.DiscoveredFrom,
                    ErrorSignatureFound = matchedSig.Length > 0,
                    ErrorSignatureMatched = matchedSig
                };
            }
            catch (OperationCanceledException) when (_cancel.IsCancellationRequested)
            {
                // Real cancellation (Ctrl+C) - do not retry, surface as exception row.
                return ExceptionResult(item, "Cancelled", sw.ElapsedMilliseconds);
            }
            catch (Exception ex) // network/timeout - eligible for retry
            {
                // A per-request timeout surfaces here (NOT in the catch above, whose `when` guard
                // checks _cancel, which is false for a timeout). Give it a clear message instead
                // of the raw OperationCanceledException text. Everything else is unchanged.
                bool isTimeout = reqCts.IsCancellationRequested && !_cancel.IsCancellationRequested;
                string message = isTimeout ? $"timeout after {_cfg.RequestTimeoutSec}s" : ex.Message;

                lastNetworkEx = isTimeout ? new TimeoutException(message) : ex;
                if (attempt <= _cfg.RetryCount)
                    continue;
                return ExceptionResult(item, message, sw.ElapsedMilliseconds);
            }
        }

        return ExceptionResult(item, lastNetworkEx?.Message ?? "unknown error", 0);
    }

    private CrawlResult ExceptionResult(CrawlItem item, string message, long elapsed) => new()
    {
        TimestampUtc = DateTime.UtcNow,
        RunId = _runId,
        Host = item.Host,
        Url = item.Url,
        FinalUrl = item.Url,
        HttpStatus = 0,
        Redirected = false,
        TtfbMs = 0,
        TotalMs = elapsed,
        ContentBytes = 0,
        ContentType = "",
        Depth = item.Depth,
        TemplateName = item.TemplateName,
        DiscoveredFrom = item.DiscoveredFrom,
        ErrorSignatureFound = false,
        ErrorSignatureMatched = "",
        Exception = message
    };

    private static string DecodeBody(byte[] body, HttpResponseMessage resp)
    {
        // Honour charset if present; default to UTF-8.
        string? charset = resp.Content.Headers.ContentType?.CharSet;
        try
        {
            if (!string.IsNullOrWhiteSpace(charset))
                return Encoding.GetEncoding(charset.Trim('"')).GetString(body);
        }
        catch { /* fall through to UTF-8 */ }
        return Encoding.UTF8.GetString(body);
    }

    private void ExpandLinks(string html, string baseUrl, int childDepth, string parentUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri)) return;

        foreach (Match m in HrefRegex().Matches(html))
        {
            string href = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            href = href.Trim();
            if (href.Length == 0) continue;

            // Drop fragments / non-navigational schemes.
            if (href.StartsWith("#")) continue;
            if (href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) continue;
            if (href.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)) continue;
            if (href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)) continue;

            if (!Uri.TryCreate(baseUri, href, out var abs)) continue;
            if (abs.Scheme != "http" && abs.Scheme != "https") continue;
            if (!_cfg.IsAllowedHost(abs.Host)) continue;

            // Skip by extension on the path.
            string path = abs.AbsolutePath.ToLowerInvariant();
            if (_cfg.SkipExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                continue;

            TryEnqueue(abs.ToString(), childDepth, "", parentUrl);
        }
    }

    public int FetchedCount => Volatile.Read(ref _fetched);

    /// <summary>Returns a snapshot copy of the results so far, taken under the results lock.
    /// Used by the periodic-manifest writer so a crash/stall never loses the run.</summary>
    public IReadOnlyList<CrawlResult> SnapshotResults()
    {
        lock (_resultsLock) return Results.ToList();
    }

    public void Dispose() => _http.Dispose();
}
