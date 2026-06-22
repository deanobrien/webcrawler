using System.Globalization;
using System.Text;

namespace WebCrawler;

/// <summary>
/// Streams CSV rows to disk as each fetch completes (header first, AutoFlush on),
/// so a crash still leaves a usable partial results.csv.
/// Thread-safe: WriteRow is guarded by a lock.
/// </summary>
public sealed class ResultWriter : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly object _lock = new();

    public ResultWriter(string csvPath)
    {
        _writer = new StreamWriter(csvPath, append: false, new UTF8Encoding(false))
        {
            AutoFlush = true
        };
        WriteHeader();
    }

    private void WriteHeader()
    {
        _writer.WriteLine(string.Join(",",
            "timestampUtc", "runId", "host", "url", "finalUrl", "httpStatus", "redirected",
            "ttfbMs", "totalMs", "contentBytes", "contentType", "depth", "templateName",
            "discoveredFrom", "errorSignatureFound", "errorSignatureMatched", "exception"));
    }

    public void WriteRow(CrawlResult r)
    {
        string line = string.Join(",",
            Q(r.TimestampUtc.ToString("o", CultureInfo.InvariantCulture)),
            Q(r.RunId),
            Q(r.Host),
            Q(r.Url),
            Q(r.FinalUrl),
            r.HttpStatus.ToString(CultureInfo.InvariantCulture),
            r.Redirected ? "true" : "false",
            r.TtfbMs.ToString(CultureInfo.InvariantCulture),
            r.TotalMs.ToString(CultureInfo.InvariantCulture),
            r.ContentBytes.ToString(CultureInfo.InvariantCulture),
            Q(r.ContentType),
            r.Depth.ToString(CultureInfo.InvariantCulture),
            Q(r.TemplateName),
            Q(r.DiscoveredFrom),
            r.ErrorSignatureFound ? "true" : "false",
            Q(r.ErrorSignatureMatched),
            Q(r.Exception));

        lock (_lock)
        {
            _writer.WriteLine(line);
        }
    }

    /// <summary>RFC 4180 CSV quoting: wrap in quotes and double any embedded quotes
    /// whenever the value contains a comma, quote, or newline.</summary>
    private static string Q(string? value)
    {
        value ??= "";
        bool needsQuote = value.Contains('"') || value.Contains(',') ||
                          value.Contains('\n') || value.Contains('\r');
        if (!needsQuote) return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _writer.Flush();
            _writer.Dispose();
        }
    }
}
