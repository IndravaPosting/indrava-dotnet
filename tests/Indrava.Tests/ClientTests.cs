using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Indrava;
using Xunit;

namespace Indrava.Tests;

public sealed class FakeHandler : HttpMessageHandler
{
    public sealed record Seen(HttpMethod Method, string Uri, string? Auth, string? ContentType, string? Idempotency, string Body);

    public List<Seen> Requests { get; } = new();
    public Dictionary<string, string> NextHeaders { get; } = new();
    public Queue<(int Status, string Body, string? RetryAfter)> Answers { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(new Seen(
            request.Method,
            request.RequestUri!.PathAndQuery,
            request.Headers.Authorization?.ToString(),
            request.Content?.Headers.ContentType?.ToString(),
            request.Headers.TryGetValues("Idempotency-Key", out var k) ? k.Single() : null,
            request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
        var (status, body, retryAfter) = Answers.Dequeue();
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (NextHeaders.Count > 0)
        {
            foreach (var (hk, hv) in NextHeaders)
            {
                response.Headers.TryAddWithoutValidation(hk, hv);
            }
            NextHeaders.Clear();
        }
        if (retryAfter is not null)
        {
            response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        }
        return response;
    }
}

public class ClientTests
{
    private readonly FakeHandler _handler = new();
    private readonly List<TimeSpan> _slept = new();

    private IndravaClient Client() => new(new IndravaClientOptions
    {
        ApiKey = "secret",
        BaseUrl = "https://example.test/",
        HttpClient = new HttpClient(_handler),
        Sleeper = (d, _) =>
        {
            _slept.Add(d);
            return Task.CompletedTask;
        },
    });

    private void Answer(int status, string body, string? retryAfter = null) => _handler.Answers.Enqueue((status, body, retryAfter));

    [Fact]
    public void EveryOperationHasAMethod()
    {
        var count = typeof(IndravaClient).Assembly.GetTypes()
            .Where(t => t.Name.EndsWith("Api") && t.IsPublic)
            .Sum(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Length);
        Assert.Equal(Operations.Table.Count, count);
        Assert.True(count > 200);
    }

    [Fact]
    public void BuildsRequests()
    {
        Assert.Equal(("GET", "/posts/a%2Fb", (string?)null), IndravaClient.BuildRequest("posts.get", new { id = "a/b" }));
        var (_, path, _) = IndravaClient.BuildRequest("posts.list", new { status = new[] { "draft", "failed" }, limit = 5 });
        Assert.Contains("status%5B%5D=draft", path);
        Assert.Contains("limit=5", path);
        var (_, _, body) = IndravaClient.BuildRequest("posts.save", new { action = "draft", parts = Array.Empty<object>(), targets = Array.Empty<object>() });
        Assert.Equal("draft", JsonNode.Parse(body!)!["action"]!.GetValue<string>());
        Assert.Throws<ArgumentException>(() => IndravaClient.BuildRequest("posts.get", new { }));
        Assert.Throws<ArgumentException>(() => IndravaClient.BuildRequest("nope.nope", null));
    }

    [Fact]
    public async Task SendsBearerAndJson()
    {
        Answer(200, """{"id":"p1"}""");
        var result = await Client().CallAsync("posts.save", new { action = "draft", parts = Array.Empty<object>(), targets = Array.Empty<object>() },
            new Dictionary<string, string> { ["Idempotency-Key"] = "k1" });
        Assert.Equal("p1", result!["id"]!.GetValue<string>());
        var seen = _handler.Requests[0];
        Assert.Equal(HttpMethod.Post, seen.Method);
        Assert.Equal("/api/v1/posts", seen.Uri);
        Assert.Equal("Bearer secret", seen.Auth);
        Assert.Equal("k1", seen.Idempotency);
        Assert.StartsWith("application/json", seen.ContentType);
    }

    [Fact]
    public async Task ErrorCarriesStatusAndBody()
    {
        Answer(402, """{"code":"PLAN_LIMIT_REACHED","message":"Upgrade"}""");
        var e = await Assert.ThrowsAsync<IndravaException>(() => Client().Posts.GetAsync(new { id = "x" }));
        Assert.Equal(402, e.Status);
        Assert.Equal("PLAN_LIMIT_REACHED", e.Code);
        Assert.Equal("Upgrade", e.Message);
    }

    [Fact]
    public async Task RetriesOn429WithRetryAfter()
    {
        Answer(429, "{}", "3");
        Answer(200, """{"ok":true}""");
        var result = await Client().Info.MeAsync();
        Assert.True(result!["ok"]!.GetValue<bool>());
        Assert.Equal(new[] { TimeSpan.FromSeconds(3) }, _slept);
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task GivesUpAfterMaxRetries()
    {
        for (var i = 0; i < 3; i++)
        {
            Answer(429, "{}", "1");
        }
        var e = await Assert.ThrowsAsync<IndravaException>(() => Client().Info.MeAsync());
        Assert.Equal(429, e.Status);
        Assert.Equal(TimeSpan.FromSeconds(1), e.RetryAfter);
        Assert.Equal(3, _handler.Requests.Count);
    }

    [Fact]
    public async Task PagesFollowTheCursor()
    {
        Answer(200, """[{"id":"a"},{"id":"b"}]""");
        Answer(200, """[{"id":"c"}]""");
        var ids = new List<string>();
        await foreach (var p in Client().PagesAsync("posts.list", new { limit = 2 }))
        {
            ids.Add(p!["id"]!.GetValue<string>());
        }
        Assert.Equal(new[] { "a", "b", "c" }, ids);
        Assert.Contains("cursor=b", _handler.Requests[1].Uri);
    }

    [Fact]
    public async Task UploadIsMultipartOutsideTheApiPrefix()
    {
        Answer(200, """{"id":"m1"}""");
        await Client().UploadAsync(new MemoryStream(Encoding.UTF8.GetBytes("bytes")), "a\"b.png", "image/png", "c1");
        var seen = _handler.Requests[0];
        Assert.Equal("/media/upload?clientId=c1", seen.Uri);
        Assert.StartsWith("multipart/form-data; boundary=", seen.ContentType);
        Assert.Contains("a_b.png", seen.Body);
    }

    [Fact]
    public async Task PagesFollowXNextCursor()
    {
        _handler.NextHeaders["X-Next-Cursor"] = "srv";
        Answer(200, """[{"id":"a"}]""");
        Answer(200, """[{"id":"b"}]""");
        var ids = new List<string>();
        await foreach (var p in Client().PagesAsync("posts.list", new { limit = 5 }))
        {
            ids.Add(p!["id"]!.GetValue<string>());
        }
        Assert.Equal(new[] { "a", "b" }, ids);
        Assert.Contains("cursor=srv", _handler.Requests[1].Uri);
    }

    [Fact]
    public async Task WaitUntilSettledPollsUntilDone()
    {
        Answer(200, """{"id":"p","status":"publishing"}""");
        Answer(200, """{"id":"p","status":"partial"}""");
        var post = await Client().WaitUntilSettledAsync("p");
        Assert.Equal("partial", post!["status"]!.GetValue<string>());
        Assert.Equal(new[] { TimeSpan.FromSeconds(2) }, _slept);
        await Assert.ThrowsAsync<TimeoutException>(() =>
        {
            Answer(200, """{"id":"p","status":"scheduled"}""");
            return Client().WaitUntilSettledAsync("p", TimeSpan.FromSeconds(1));
        });
    }

    [Fact]
    public void MatchChannelsByIdSetPlatformHandleOrName()
    {
        var chs = JsonNode.Parse("""[{"id":"c1","name":"Crossly","provider":"instagram","handle":"crosslycommerce"},{"id":"c2","name":"Crossly","provider":"tiktok","handle":null},{"id":"c3","name":"Partners","provider":"discord-broadcast","broadcast":true}]""")!.AsArray();
        var sets = JsonNode.Parse("""[{"name":"Launch","channelIds":["c2"]}]""")!.AsArray();
        Assert.Equal(new[] { "c1" }, IndravaClient.MatchChannels("@crosslycommerce", chs, sets));
        Assert.Equal(new[] { "c2" }, IndravaClient.MatchChannels("tiktok", chs, sets));
        Assert.Equal(new[] { "c2" }, IndravaClient.MatchChannels("launch", chs, sets));
        Assert.Equal(new[] { "c1", "c2" }, IndravaClient.MatchChannels("all", chs, sets));
        Assert.Equal(new[] { "c1", "c2", "c3" }, IndravaClient.MatchChannels("all+broadcast", chs, sets));
        Assert.Equal(new[] { "c3" }, IndravaClient.MatchChannels("partners", chs, sets));
        Assert.Contains("matches 2", Assert.Throws<ArgumentException>(() => IndravaClient.MatchChannels("crossly", chs, sets)).Message);
        Assert.Contains("No channel", Assert.Throws<ArgumentException>(() => IndravaClient.MatchChannels("x", chs, sets)).Message);
    }

    [Fact]
    public async Task ResolveChannelsCallsChannelsAndSets()
    {
        Answer(200, """[{"id":"c1","name":"A","provider":"x","handle":"a"}]""");
        Answer(200, """[{"id":"s","name":"S","channelIds":["c1"]}]""");
        Assert.Equal(new[] { "c1" }, await Client().ResolveChannelsAsync(new[] { "x", "S", "@a" }));
        Assert.Contains("status=active", _handler.Requests[0].Uri);
    }

    [Fact]
    public async Task WaitForMediaWaitsOut404()
    {
        Answer(404, """{"code":"NOT_FOUND"}""");
        Answer(200, """{"id":"m"}""");
        Assert.Equal("m", (await Client().WaitForMediaAsync("m"))!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task ImportUrlPostsTheUrl()
    {
        Answer(200, """{"id":"m"}""");
        await Client().ImportUrlAsync("https://x.test/a.png", new { clientId = "c" });
        Assert.Equal("/api/v1/media/import", _handler.Requests[0].Uri);
        Assert.Contains("\"url\":\"https://x.test/a.png\"", _handler.Requests[0].Body);
    }

    [Fact]
    public async Task UploadFileSendsPiecesAndResyncsOn409()
    {
        Answer(200, """{"id":"u1","chunkBytes":4,"direct":false}""");
        Answer(200, """{"offset":4}""");
        Answer(409, """{"offset":8}""");
        Answer(200, """{"offset":10}""");
        Answer(200, """{"id":"m1"}""");
        var sent = new List<long>();
        var media = await Client().UploadFileAsync(new MemoryStream(new byte[10]), "v.mp4", onProgress: p => sent.Add(p.Sent));
        Assert.Equal("m1", media!["id"]!.GetValue<string>());
        Assert.Equal(new long[] { 4, 8, 10 }, sent);
        Assert.Equal("/media/uploads", _handler.Requests[0].Uri);
        Assert.Equal(HttpMethod.Patch, _handler.Requests[1].Method);
        Assert.Equal("/media/uploads/u1/complete", _handler.Requests[4].Uri);
    }

    [Fact]
    public async Task UploadFileDirectPutsWithoutBearer()
    {
        Answer(200, """{"id":"u1","chunkBytes":8,"direct":true}""");
        Answer(200, """{"url":"https://store.test/put"}""");
        Answer(200, "");
        Answer(200, """{"id":"m1"}""");
        await Client().UploadFileAsync(new MemoryStream(new byte[5]), "v.mp4");
        Assert.Equal(HttpMethod.Put, _handler.Requests[2].Method);
        Assert.Null(_handler.Requests[2].Auth);
    }

    [Fact]
    public async Task EmptyAnswerIsNull()
    {
        Answer(204, "");
        Assert.Null(await Client().CallAsync("info.me"));
    }
}
