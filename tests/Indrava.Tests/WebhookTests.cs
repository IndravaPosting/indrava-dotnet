using System.Text.Json;
using Indrava;
using Xunit;

namespace Indrava.Tests;

public sealed class WebhookTests
{
    private const string Secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";
    private const string Body = "{\"test\": 2432232314}";
    private const string Signature = "v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=";
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1614265330);

    private static Dictionary<string, string> Headers(string signature = Signature) => new()
    {
        ["Webhook-Id"] = "msg_p5jXN8AQM9LWM0D4loKWxJek",
        ["webhook-timestamp"] = "1614265330",
        ["webhook-signature"] = signature,
    };

    // The vector's body is not an event envelope: check the signature path only.
    private static void Check(string body, Dictionary<string, string> headers, DateTimeOffset now)
    {
        try
        {
            Webhooks.Verify(body, headers, Secret, now: now);
        }
        catch (JsonException)
        {
        }
    }

    [Fact]
    public void ValidSignaturePasses() => Check(Body, Headers(), Now);

    [Fact]
    public void SecondListedSignaturePasses() => Check(Body, Headers("v1,AAAA " + Signature), Now);

    [Fact]
    public void WrongBodyFails() =>
        Assert.Throws<WebhookVerificationException>(() => Check("{\"test\": 1}", Headers(), Now));

    [Fact]
    public void StaleTimestampFails() =>
        Assert.Throws<WebhookVerificationException>(() => Check(Body, Headers(), Now.AddMinutes(6)));

    [Fact]
    public void MissingHeaderFails()
    {
        var headers = Headers();
        headers.Remove("webhook-signature");
        Assert.Throws<WebhookVerificationException>(() => Check(Body, headers, Now));
    }

    [Fact]
    public void ParsesTypedEvent()
    {
        var body = "{\"id\":\"evt_1\",\"type\":\"post.published\",\"timestamp\":\"2026-12-11T10:00:00.000Z\",\"organization_id\":\"org_1\",\"data\":{\"postId\":\"post_1\"}}";
        var key = Convert.FromBase64String(Secret[6..]);
        var sig = Convert.ToBase64String(System.Security.Cryptography.HMACSHA256.HashData(key, System.Text.Encoding.UTF8.GetBytes($"msg_p5jXN8AQM9LWM0D4loKWxJek.1614265330.{body}")));
        var evt = Webhooks.Verify(body, Headers("v1," + sig), Secret, now: Now);
        Assert.Equal(WebhookEventTypes.PostPublished, evt.Type);
        Assert.Equal("post_1", Assert.IsType<PostPublishedData>(Webhooks.DataOf(evt)).PostId);
        Assert.Equal("post_1", Webhooks.Verify<PostPublishedData>(body, Headers("v1," + sig), Secret, now: Now).Data.PostId);
        Assert.Equal(44, WebhookEventTypes.All.Count);
    }
}
