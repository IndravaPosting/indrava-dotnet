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
    public const string Version = "0.2.6";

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
            var (method, path, _) = BuildRequest(operation, query);
            string? next = null;
            var page = (await SendAsync(new HttpMethod(method), $"{_baseUrl}/api/v1{path}", null, () => null, cancellationToken,
                h => next = h.TryGetValues("X-Next-Cursor", out var v) ? v.FirstOrDefault() : null))?.AsArray() ?? new JsonArray();
            foreach (var item in page)
            {
                yield return item;
            }
            // the server says where the next page starts; an older one only fills the page
            if (string.IsNullOrEmpty(next) && page.Count < limit)
            {
                yield break;
            }
            query["cursor"] = string.IsNullOrEmpty(next) ? page[^1]?["id"]?.GetValue<string>() : next;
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

    /// <summary>
    /// Adds a seekable stream of any size through the resumable upload, piece by piece (straight to the storage
    /// where the server offers it), going on from where it stopped after a dropped connection.
    /// <paramref name="resume"/>: the upload id of an upload started earlier (<paramref name="onProgress"/> reports it).
    /// </summary>
    public async Task<JsonNode?> UploadFileAsync(Stream content, string name, string? clientId = null, string? resume = null,
        Action<(string UploadId, long Sent, long Size)>? onProgress = null, CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken;
        var size = content.Length;
        var root = $"{_baseUrl}/media/uploads";
        Task<JsonNode?> Uploads(HttpMethod m, string path, Func<HttpContent?>? body = null, IDictionary<string, string>? h = null) =>
            SendAsync(m, root + path, h, body ?? (() => null), ct);
        string id;
        long offset = 0, chunk = 16L * 1024 * 1024;
        var direct = false;
        if (resume is not null)
        {
            id = resume;
            offset = (await Uploads(HttpMethod.Get, $"/{id}"))!["offset"]!.GetValue<long>();
            // a piece is 16 MB on every server so far; direct is found out by asking for a piece address
            try
            {
                await Uploads(HttpMethod.Get, $"/{id}/part?offset={offset}");
                direct = true;
            }
            catch (IndravaException e) when (e.Status < 500 && e.Status != 429)
            {
            }
        }
        else
        {
            var start = new JsonObject { ["name"] = name, ["size"] = size };
            if (clientId is not null)
            {
                start["clientId"] = clientId;
            }
            var made = (await Uploads(HttpMethod.Post, "", () => new StringContent(start.ToJsonString(), Encoding.UTF8, "application/json")))!;
            id = made["id"]!.GetValue<string>();
            chunk = made["chunkBytes"]?.GetValue<long>() ?? chunk;
            direct = made["direct"]?.GetValue<bool>() ?? false;
        }
        var failures = 0;
        while (offset < size)
        {
            var piece = new byte[Math.Min(chunk, size - offset)];
            content.Position = offset;
            await content.ReadExactlyAsync(piece, ct).ConfigureAwait(false);
            try
            {
                if (direct)
                {
                    var url = (await Uploads(HttpMethod.Get, $"/{id}/part?offset={offset}"))!["url"]!.GetValue<string>();
                    // a presigned address: our bearer must not go to the store
                    await SendAsync(HttpMethod.Put, url, null, () => new ByteArrayContent(piece), ct, bearer: false);
                    offset += piece.Length;
                }
                else
                {
                    try
                    {
                        var at = await Uploads(HttpMethod.Patch, $"/{id}", () =>
                        {
                            var c = new ByteArrayContent(piece);
                            c.Headers.ContentType = new MediaTypeHeaderValue("application/offset+octet-stream");
                            return c;
                        }, new Dictionary<string, string> { ["Upload-Offset"] = offset.ToString() });
                        offset = at?["offset"]?.GetValue<long>() ?? offset + piece.Length;
                    }
                    catch (IndravaException e) when (e.Status == 409)
                    {
                        // the server has more or less than we thought; it says how much
                        offset = e.Body?["offset"]?.GetValue<long>() ?? offset;
                    }
                }
                failures = 0;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && (e is HttpRequestException || e is IndravaException { Status: >= 500 or 429 }))
            {
                if (++failures > 5)
                {
                    throw;
                }
                await _sleeper(TimeSpan.FromSeconds(Math.Pow(2, failures)), ct).ConfigureAwait(false);
                // where the server is now: a piece that arrived before the line dropped is not sent again
                offset = (await Uploads(HttpMethod.Get, $"/{id}"))!["offset"]!.GetValue<long>();
            }
            onProgress?.Invoke((id, offset, size));
        }
        return await Uploads(HttpMethod.Post, $"/{id}/complete").ConfigureAwait(false);
    }

    /// <summary>Adds a file from a public address (<c>POST /media/import</c>); <paramref name="input"/> holds the other fields.</summary>
    public Task<JsonNode?> ImportUrlAsync(string url, object? input = null, CancellationToken cancellationToken = default)
    {
        var body = input is null ? new JsonObject() : JsonSerializer.SerializeToNode(input) as JsonObject ?? new JsonObject();
        body["url"] = url;
        return CallAsync("media.importUrl", body, null, cancellationToken);
    }

    /// <summary>The media item once the library has it: waits while <c>GET /media/{id}</c> answers 404.</summary>
    public Task<JsonNode?> WaitForMediaAsync(string id, TimeSpan? timeout = null, TimeSpan? interval = null, CancellationToken cancellationToken = default) =>
        WaitForAsync($"media {id}", async () =>
        {
            try
            {
                return await CallAsync("media.get", new { id }, null, cancellationToken).ConfigureAwait(false);
            }
            catch (IndravaException e) when (e.Status == 404)
            {
                return null;
            }
        }, timeout, interval, cancellationToken);

    private static readonly string[] Settled = ["published", "failed", "partial"];

    /// <summary>
    /// The post once every channel is done: published, failed, partly published, or a draft again after its
    /// <c>mediaAsync</c> files failed. Polls <c>GET /posts/{id}</c> with a pause growing from 2 s to 30 s;
    /// throws <see cref="TimeoutException"/> after <paramref name="timeout"/> (default 10 minutes).
    /// </summary>
    public Task<JsonNode?> WaitUntilSettledAsync(string postId, TimeSpan? timeout = null, TimeSpan? interval = null, CancellationToken cancellationToken = default) =>
        WaitForAsync($"post {postId}", async () =>
        {
            var p = await CallAsync("posts.get", new { id = postId }, null, cancellationToken).ConfigureAwait(false);
            var status = p?["status"]?.GetValue<string>();
            // a draft with a problem: its mediaAsync files could not be fetched
            return Settled.Contains(status) || (status == "draft" && p?["draftProblem"] is not null) ? p : null;
        }, timeout, interval, cancellationToken);

    private static string NoAt(string s) => s.StartsWith('@') ? s[1..] : s;

    private static bool Same(JsonNode? a, string b) =>
        a is JsonValue v && v.TryGetValue<string>(out var t) && t.Length > 0
        && string.Equals(NoAt(t), NoAt(b), StringComparison.OrdinalIgnoreCase);

    private static string Text(JsonNode? n, string key) => n?[key] is JsonValue v && v.TryGetValue<string>(out var t) ? t : "";

    /// <summary>
    /// Channel ids for one word as the CLI's <c>--channel</c> takes it: an id, <c>all</c> (every channel but
    /// partner/broadcast ones), <c>all+broadcast</c> (those too), a channel set's name
    /// (all its channels), or one channel by platform (<c>instagram</c>), <c>@handle</c> or name. Throws
    /// <see cref="ArgumentException"/> when the word matches several channels (or none), listing them.
    /// </summary>
    /// <param name="channels">The answer of <c>channels.list</c>.</param>
    /// <param name="sets">The answer of <c>channelSets.list</c>.</param>
    public static IReadOnlyList<string> MatchChannels(string word, JsonArray channels, JsonArray sets)
    {
        var all = channels.ToList();
        // a broadcast channel fans out to partners: only "all+broadcast" or its own name sends there
        if (word == "all")
        {
            return all.Where(c => c?["broadcast"]?.GetValueKind() != System.Text.Json.JsonValueKind.True).Select(c => Text(c, "id")).ToList();
        }
        if (word == "all+broadcast")
        {
            return all.Select(c => Text(c, "id")).ToList();
        }
        if (all.Any(c => Text(c, "id") == word))
        {
            return new[] { word };
        }
        var set = sets.FirstOrDefault(x => Same(x?["name"], word));
        if (set is not null)
        {
            return set["channelIds"]!.AsArray().Select(i => i!.GetValue<string>()).ToList();
        }
        var found = word.StartsWith('@')
            ? all.Where(c => Same(c?["handle"], word)).ToList()
            : all.Where(c => Text(c, "provider") == word).ToList() is { Count: > 0 } byProvider
                ? byProvider
                : all.Where(c => Same(c?["name"], word) || Same(c?["handle"], word)).ToList();
        if (found.Count == 1)
        {
            return new[] { Text(found[0], "id") };
        }
        throw new ArgumentException(found.Count == 0
            ? $"No channel matches \"{word}\""
            : $"\"{word}\" matches {found.Count} channels: {string.Join(", ", found.Select(c => $"{Text(c, "id")} ({Text(c, "provider")} {Text(c, "name")})"))}");
    }

    /// <summary>Channel ids for words as <see cref="MatchChannels"/> takes them, without duplicates.
    /// Only ids come back: when the words were anything but <c>all</c> alone, add <c>"includeBroadcast": true</c>
    /// to the post, or the API answers 400 <c>broadcast_not_confirmed</c> for a partner channel.</summary>
    public async Task<IReadOnlyList<string>> ResolveChannelsAsync(IEnumerable<string> words, CancellationToken cancellationToken = default)
    {
        var channels = (await CallAsync("channels.list", new { status = "active" }, null, cancellationToken).ConfigureAwait(false))!.AsArray();
        JsonArray sets;
        try
        {
            sets = (await CallAsync("channelSets.list", null, null, cancellationToken).ConfigureAwait(false))?.AsArray() ?? new JsonArray();
        }
        catch (IndravaException)
        {
            sets = new JsonArray();
        }
        return words.SelectMany(w => MatchChannels(w, channels, sets)).Distinct().ToList();
    }

    private async Task<JsonNode?> WaitForAsync(string what, Func<Task<JsonNode?>> poll, TimeSpan? timeout, TimeSpan? interval, CancellationToken ct)
    {
        var until = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromMinutes(10));
        for (var wait = interval ?? TimeSpan.FromSeconds(2); ; wait = TimeSpan.FromTicks(Math.Min((long)(wait.Ticks * 1.5), TimeSpan.FromSeconds(30).Ticks)))
        {
            var found = await poll().ConfigureAwait(false);
            if (found is not null)
            {
                return found;
            }
            if (DateTimeOffset.UtcNow + wait > until)
            {
                throw new TimeoutException($"Timed out waiting for {what}");
            }
            await _sleeper(wait, ct).ConfigureAwait(false);
        }
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, string url, IDictionary<string, string>? headers, Func<HttpContent?> content, CancellationToken ct,
        Action<HttpResponseHeaders>? onHeaders = null, bool bearer = true)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, url) { Content = content() };
            if (bearer)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            }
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
                onHeaders?.Invoke(response.Headers);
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
