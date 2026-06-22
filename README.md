# WebCrawler

A small, self-contained .NET console web crawler. You give it a list of seed URLs
(one representative URL per page template), and it loads each one, follows links
breadth-first, optionally expands from `sitemap.xml`, and records per-page
timing / status / error diagnostics to a CSV plus a JSON manifest for later
log correlation.

The original use case was to load at least one example of **every page template**
on a CMS-driven site, so that:

1. Slow page templates surface in the timing data, even ones no real user has
   requested recently.
2. Because every template has been exercised in a known time window (and every
   request is tagged with a run id), you can then go back over the server logs /
   App Insights for that exact window and scan for silently-swallowed exceptions -
   the ones that still return a `200` to the browser.

Pure .NET BCL only - no external NuGet packages. Targets `net8.0`.

## What it does

1. Loads `seeds.json` (a page-template name + seed URL per entry) and, optionally,
   one or more `sitemap.xml` files (sitemap-index files are followed one level to
   their child sitemaps).
2. Crawls breadth-first from depth 0 (seeds) to `maxDepth`, staying on the configured
   `allowedHosts`. **Multiple hosts can be crawled in one run** - e.g. two environments
   (or a CM and a CD server) so the two can be compared. Each seed and each sitemap URL
   is host-rewritten and queued once per host.
3. For every fetch records: timestamp, runId, host, url, finalUrl, HTTP status, redirect
   flag, TTFB (ms to headers), total (ms to full body), content bytes, content type, depth,
   template name, where it was discovered from, hidden-error-signature match, and any
   exception message.
4. Streams each row to `results.csv` as it completes (crash-safe), writes an **interim
   `manifest.json` every `manifestIntervalSec` seconds** during the run, and overwrites it
   with the complete run-level `manifest.json` at the end.

## Resilience / never-hang guarantees

The crawler is hardened against the failure mode where a response returns headers but then
stalls the body read, pinning a worker forever (with low concurrency a few such hangs can
wedge the whole run):

- **Per-request hard deadline (`requestTimeoutSec`).** The `HttpClient.Timeout` is disabled
  (`InfiniteTimeSpan`); instead each fetch attempt runs under its own linked
  `CancellationTokenSource` with `CancelAfter(requestTimeoutSec)`. That token covers **both**
  `SendAsync` (headers) **and** `ReadAsByteArrayAsync` (the body read), so a request can never
  outlive `requestTimeoutSec`. A timeout is retried per `retryCount` and finally recorded as an
  exception row with message `timeout after {N}s`. Real Ctrl+C cancellation is unaffected
  (it is matched separately and recorded as `Cancelled`).
- **Stall watchdog (`stallTimeoutSec`).** A backstop in case the per-request deadline is ever
  missed: the run tracks the last time any fetch completed. If no fetch completes for
  `stallTimeoutSec` seconds while work is still pending, the crawl loop logs a `[watchdog] STALL`
  warning and breaks so the run finalises and the manifest is written.
- **Periodic manifest (`manifestIntervalSec`).** A background loop writes the current
  `manifest.json` every `manifestIntervalSec` seconds. So even a hard crash or kill leaves an
  up-to-date manifest on disk. The final write at clean exit overwrites it with the complete data.

## Run identity

Every run generates a `runId` GUID and sends it in the `User-Agent` header:

    User-Agent: WebCrawler/1.0; run={runId}

The manifest's `startUtc`/`endUtc` plus this header let a later log search filter to exactly
this run's traffic.

## Build

    dotnet build -c Release

## Run

> NOTE: a crawl needs outbound network access.

    dotnet run -c Release

or run the built binary directly:

    ./bin/Release/net8.0/WebCrawler

Output is written to `runs/{yyyyMMdd-HHmmss}/`:

- `results.csv`   - one row per fetch, appended live (header first, auto-flushed).
- `manifest.json` - run summary: config snapshot, status histogram, slowest 20,
  per-template average/max ms, error/exception counts, and the UTC time window.

Console prints `[fetched X / queued Y / errors Z]` every ~25 fetches and a final summary
table. Press Ctrl+C to stop enqueueing and flush the manifest with whatever has completed.

## seeds.json

`seeds.json` pairs a page-template name with one example URL of that template:

    [
      { "t": "Home Page",    "url": "https://www.example.com/" },
      { "t": "Article Page", "url": "https://www.example.com/blog/an-example-article/" }
    ]

How you generate the list is up to you - export it from your CMS, hand-write it, or
script it. The shipped `seeds.json` is a tiny placeholder pointing at `www.example.com`;
replace it (and the hosts in `appsettings.json`) with your own site before running.

## Configuration

Config is read from `appsettings.json` (next to the exe or in the working directory) and
can be overridden per-key on the command line with `--key value`.

| Key                | Default                                    | Meaning |
|--------------------|--------------------------------------------|---------|
| `seedsFile`        | `seeds.json`                               | Path to the seed list. |
| `allowedHost`      | `www.example.com`                          | Single-host legacy key. Ignored when `allowedHosts` is non-empty, except as the fallback when `allowedHosts` is empty. |
| `allowedHosts`     | `["www.example.com"]`                      | The set of hosts crawled in one run (trimmed, lowercased, de-duplicated). |
| `maxDepth`         | `2`                                        | BFS depth; seeds are depth 0. |
| `maxTotalPages`    | `2000`                                     | **Per-host** ceiling on total fetches (each host gets its own full budget). |
| `concurrency`      | `3`                                        | Parallel fetches / max connections per server. Keep this low (2-3) - high concurrency can self-inflict slowness on the target server and skew timing measurements. |
| `requestTimeoutSec`| `120`                                      | Per-request **hard deadline** covering headers + body read (enforced via a per-attempt linked CTS, not `HttpClient.Timeout`). A request can never outlive this. Timeouts are retried per `retryCount` then recorded as `timeout after {N}s`. |
| `includeSitemap`   | `true`                                     | Seed from sitemap(s) as well as `seeds.json`. |
| `sitemapUrls`      | `["https://www.example.com/sitemap.xml"]`  | Sitemaps to seed from (index files followed). |
| `retryCount`       | `1`                                        | Retries on network/timeout only (not HTTP error status). |
| `stallTimeoutSec`  | `300`                                      | No-progress watchdog: if no fetch completes for this long while work is pending, the crawl loop breaks so the run finalises. |
| `manifestIntervalSec` | `60`                                    | Interval at which an interim `manifest.json` is written during the run. |
| `skipExtensions`   | (asset/binary extensions)                  | Links ending in these path extensions are not followed. |
| `errorSignatures`  | (server error strings)                     | Case-insensitive substrings flagged in 200-OK HTML bodies (hidden errors). Tune these to your platform. |

### CLI override examples

    dotnet run -c Release -- --maxDepth 1 --concurrency 5
    dotnet run -c Release -- --maxTotalPages 3 --maxDepth 0 --includeSitemap false
    dotnet run -c Release -- --sitemapUrls "https://host/sitemap.xml,https://host/sitemap2.xml"
    dotnet run -c Release -- --allowedHosts "host-a.example.com,host-b.example.com"
    dotnet run -c Release -- --allowedHost host-b.example.com

(`sitemapUrls` and `allowedHosts` take a comma-separated list on the CLI. Passing
`--allowedHost x` forces a SINGLE-host crawl - it overrides `allowedHosts` to just `[x]`.
Seeds and sitemap URLs are host-rewritten to each host at runtime, so the configured
`seeds.json` / `sitemapUrls` need only reference one host.)

## URL normalization / dedupe

URLs are deduped on a normalized key: lowercase scheme+host, default ports dropped,
`#fragment` stripped, query string kept, and a single trailing path slash removed
(trailing-slash-insensitive). The original URL is still requested.

## Output schema (results.csv)

`timestampUtc, runId, host, url, finalUrl, httpStatus, redirected, ttfbMs, totalMs,
contentBytes, contentType, depth, templateName, discoveredFrom, errorSignatureFound,
errorSignatureMatched, exception`

- `host` is the crawled host for the row. It lets you split/compare hosts in one CSV.
- `httpStatus` is `0` when the request threw (see `exception`).
- `discoveredFrom` is `seed`, `sitemap`, or the parent page URL.
- `errorSignatureFound`/`errorSignatureMatched` flag hidden errors that still return 200.

## Output schema (manifest.json)

The manifest keeps top-level aggregate fields (`byStatus`, `slowest`, `byTemplateAvgMs`,
`errorSignatureCount`, `exceptionCount`, `totalFetched`, ...) as the **overall / all-hosts**
view, plus:

- `allowedHosts` - the effective set of hosts crawled this run (alongside the legacy
  `allowedHost`).
- `byHost` - an array, one entry per crawled host, each with `host`, `totalFetched`,
  `byStatus`, `errorSignatureCount`, `exceptionCount`, `slowest` (top 10), and
  `byTemplateAvgMs`. This is the per-host breakdown used to compare environments.
