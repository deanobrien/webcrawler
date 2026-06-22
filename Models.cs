namespace WebCrawler;

/// <summary>A URL queued for crawling, carrying its BFS metadata.</summary>
public sealed class CrawlItem
{
    public required string Url { get; init; }
    public int Depth { get; init; }
    public string TemplateName { get; init; } = "";
    public string DiscoveredFrom { get; init; } = "seed";
    public string Host { get; init; } = "";
}

/// <summary>One completed fetch result (one CSV row).</summary>
public sealed class CrawlResult
{
    public DateTime TimestampUtc { get; init; }
    public string RunId { get; init; } = "";
    public string Host { get; init; } = "";
    public string Url { get; init; } = "";
    public string FinalUrl { get; init; } = "";
    public int HttpStatus { get; init; }
    public bool Redirected { get; init; }
    public long TtfbMs { get; init; }
    public long TotalMs { get; init; }
    public long ContentBytes { get; init; }
    public string ContentType { get; init; } = "";
    public int Depth { get; init; }
    public string TemplateName { get; init; } = "";
    public string DiscoveredFrom { get; init; } = "";
    public bool ErrorSignatureFound { get; init; }
    public string ErrorSignatureMatched { get; init; } = "";
    public string Exception { get; init; } = "";
}

/// <summary>A seed entry from seeds.json.</summary>
public sealed class Seed
{
    public string t { get; set; } = "";
    public string url { get; set; } = "";
}
