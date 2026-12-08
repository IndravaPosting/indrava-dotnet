using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Indrava;

/// <summary>
/// The Indrava API client. <c>new IndravaClient()</c> reads INDRAVA_API_KEY; every operation is
/// <c>client.Posts.ListAsync(new { limit = 10 })</c> or <c>client.CallAsync("posts.list", input)</c>.
/// The input is flat (path, query and body fields together), any object that serializes to a JSON object;
/// use camelCase names, as the API does.
/// </summary>
public sealed partial class IndravaClient
{
    public const string Version = "0.1.0";

    private static readonly Regex Placeholder = new(@"\{(\w+)\}", RegexOptions.Compiled);

    private readonly string _apiKey;
    private readonly string _baseUrl;
    private readonly int _maxRetries;
    private readonly HttpClient _http;
    private readonly Func<TimeSpan, CancellationToken, Task> _sleeper;

    public IndravaClient(IndravaClientOptions? options = null)
    {
        options ??= new IndravaClientOptions();
        var key = options.ApiKey ?? Environment.GetEnvironmentVariable("INDRAVA_API_KEY");
        if (string.IsNullOrEmpty(key))
        {
            throw new ArgumentException("No API key: pass one or set INDRAVA_API_KEY");
        }
        var baseUrl = options.BaseUrl ?? Environment.GetEnvironmentVariable("INDRAVA_BASE_URL");
        _apiKey = key;
        _baseUrl = (string.IsNullOrEmpty(baseUrl) ? "https://api.indrava.net" : baseUrl).TrimEnd('/');
        _maxRetries = options.MaxRetries;
        _http = options.HttpClient ?? new HttpClient();
        _sleeper = options.Sleeper ?? Task.Delay;
        InitGroups();
    }

    /// <summary>The HTTP request of an operation: method, path under /api/v1 with its query string, JSON body or null.</summary>
    internal static (string Method, string Path, string? Body) BuildRequest(string operation, object? input)
    {
        if (!Operations.Table.TryGetValue(operation, out var op))
        {
            throw new ArgumentException($"Unknown operation: {operation}");
        }
        var rest = input switch
        {
            null => new JsonObject(),
            JsonObject o => (JsonObject)o.DeepClone(),
            _ => JsonSerializer.SerializeToNode(input) as JsonObject ?? throw new ArgumentException("The input must serialize to a JSON object"),
        };
        var path = Placeholder.Replace(op.Path, m =>
        {
            var name = m.Groups[1].Value;
            rest.TryGetPropertyValue(name, out var v);
            rest.Remove(name);
            var text = v is null ? null : Scalar(v);
            return string.IsNullOrEmpty(text) ? throw new ArgumentException($"{operation} needs {name}") : Uri.EscapeDataString(text);
        });
        var pairs = new List<string>();
        var body = new JsonObject();
        foreach (var (name, value) in rest.ToList())
        {
            rest.Remove(name);
            if (Array.IndexOf(op.Query, name) >= 0)
            {
                Query(pairs, name, value);
            }
            else if (value is not null)
            {
                body[name] = value;
            }
        }
        if (pairs.Count > 0)
        {
            path += "?" + string.Join('&', pairs);
        }
        return (op.Method, path, op.Method != "GET" && body.Count > 0 ? body.ToJsonString() : null);
    }

    private static string Scalar(JsonNode v) =>
        v is JsonValue val && val.TryGetValue<string>(out var s) ? s : v.ToJsonString().Trim('"');

    /// <summary><c>a[]=1&amp;b[c]=2</c>: the bracket form the API reads arrays and objects from.</summary>
    private static void Query(List<string> pairs, string name, JsonNode? value)
    {
        switch (value)
        {
            case null:
                return;
            case JsonArray a:
                foreach (var item in a)
                {
                    Query(pairs, name + "[]", item);
                }
                return;
            case JsonObject o:
                foreach (var (k, item) in o)
                {
                    Query(pairs, $"{name}[{k}]", item);
                }
                return;
            default:
                pairs.Add(Uri.EscapeDataString(name) + "=" + Uri.EscapeDataString(Scalar(value)));
                return;
        }
    }

    /// <summary>Calls an operation by its id and returns the decoded JSON (null for an empty answer).</summary>
    /// <param name="headers">Extra headers, e.g. <c>Idempotency-Key</c> for <c>posts.save</c>.</param>
    /// <exception cref="IndravaException">On a non-2xx answer.</exception>
    public Task<JsonNode?> CallAsync(string operation, object? input = null, IDictionary<string, string>? headers = null, CancellationToken cancellationToken = default)
    {
        var (method, path, body) = BuildRequest(operation, input);
        return SendAsync(new HttpMethod(method), $"{_baseUrl}/api/v1{path}", headers,
            () => body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"), cancellationToken);
    }

    /// <summary>Every item of a list that pages with <c>cursor</c> (<c>posts.list</c>, <c>media.list</c>), page after page.</summary>
    public async IAsyncEnumerable<JsonNode?> PagesAsync(string operation, object? input = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var query = input is null ? new JsonObject() : JsonSerializer.SerializeToNode(input) as JsonObject ?? throw new ArgumentException("The input must serialize to a JSON object");
        var limit = query["limit"]?.GetValue<int>() ?? 100;
        query["limit"] = limit;
        while (true)
        {
            var page = (await CallAsync(operation, query, null, cancellationToken))?.AsArray() ?? new JsonArray();
            foreach (var item in page)
            {
                yield return item;
            }
            if (page.Count < limit)
            {
                yield break;
            }
            query["cursor"] = page[^1]?["id"]?.GetValue<string>();
        }
    }

    /// <summary>Adds a file to the media library; the answer's <c>id</c> goes into a post part's <c>mediaIds</c>.</summary>
    public Task<JsonNode?> UploadAsync(Stream content, string name, string contentType = "application/octet-stream", string? clientId = null, CancellationToken cancellationToken = default)
    {
        var safe = name.Replace('"', '_').Replace('\r', '_').Replace('\n', '_');
        // outside /api/v1: the one route that takes a file instead of JSON
        var query = clientId is null ? "" : "?clientId=" + Uri.EscapeDataString(clientId);
        return SendAsync(HttpMethod.Post, $"{_baseUrl}/media/upload{query}", null, () =>
        {
            content.Position = content.CanSeek ? 0 : content.Position;
            var file = new StreamContent(content);
            file.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            return new MultipartFormDataContent { { file, "file", safe } };
        }, cancellationToken);
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, string url, IDictionary<string, string>? headers, Func<HttpContent?> content, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, url) { Content = content() };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.UserAgent.ParseAdd("indrava-dotnet/" + Version);
            foreach (var (k, v) in headers ?? new Dictionary<string, string>())
            {
                request.Headers.TryAddWithoutValidation(k, v);
            }
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            JsonNode? decoded = null;
            if (text.Length > 0)
            {
                try
                {
                    decoded = JsonNode.Parse(text);
                }
                catch (JsonException)
                {
                    decoded = new JsonObject { ["message"] = text[..Math.Min(500, text.Length)] };
                }
            }
            if (response.IsSuccessStatusCode)
            {
                return decoded;
            }
            TimeSpan? wait = null;
            if ((int)response.StatusCode == 429)
            {
                var ra = response.Headers.RetryAfter;
                wait = ra?.Delta ?? (ra?.Date is { } at ? at - DateTimeOffset.UtcNow : null);
                if (attempt < _maxRetries)
                {
                    var pause = wait ?? TimeSpan.FromSeconds(1);
                    await _sleeper(pause < TimeSpan.Zero ? TimeSpan.Zero : pause > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : pause, ct).ConfigureAwait(false);
                    continue;
                }
            }
            throw new IndravaException((int)response.StatusCode, decoded, wait);
        }
    }
}
