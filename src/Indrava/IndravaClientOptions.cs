namespace Indrava;

/// <summary>Settings of <see cref="IndravaClient"/>; everything is optional.</summary>
public sealed class IndravaClientOptions
{
    /// <summary>An API key or OAuth access token. Default: the INDRAVA_API_KEY environment variable.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The API origin without /api/v1. Default: INDRAVA_BASE_URL, else https://api.indrava.net.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>How often a 429 is retried after its Retry-After. Default 2.</summary>
    public int MaxRetries { get; set; } = 2;

    /// <summary>Your own HttpClient (proxy, handler, test double). Its Timeout applies.</summary>
    public HttpClient? HttpClient { get; set; }

    /// <summary>Replaces the wait between retries (tests).</summary>
    public Func<TimeSpan, CancellationToken, Task>? Sleeper { get; set; }
}
