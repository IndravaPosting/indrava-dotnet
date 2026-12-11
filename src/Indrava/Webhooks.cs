using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Indrava;

/// <summary>A webhook delivery: the envelope Indrava sends, with its payload in <see cref="Data"/>.</summary>
public sealed record WebhookEvent<TData>(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("timestamp")] DateTimeOffset Timestamp,
    [property: JsonPropertyName("organization_id")] string OrganizationId,
    [property: JsonPropertyName("data")] TData Data);

/// <summary>A webhook delivery whose signature, timestamp or headers did not check out.</summary>
public sealed class WebhookVerificationException(string message) : Exception(message);

/// <summary>Verifies webhook deliveries (Standard Webhooks: <c>webhook-id</c>, <c>webhook-timestamp</c>, <c>webhook-signature</c>).</summary>
public static class Webhooks
{
    /// <summary>How far the delivery's timestamp may be from now.</summary>
    public static readonly TimeSpan DefaultTolerance = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Checks the signature of a delivery against the endpoint's secret (<c>whsec_...</c>) and parses it.
    /// Pass the raw request body, unchanged. Read <c>Data</c> with <see cref="DataOf"/> or call <see cref="Verify{TData}"/>.
    /// </summary>
    /// <exception cref="WebhookVerificationException">The delivery is not authentic or too old.</exception>
    public static WebhookEvent<JsonElement> Verify(string body, IEnumerable<KeyValuePair<string, string>> headers, string secret, TimeSpan? tolerance = null, DateTimeOffset? now = null) =>
        Verify<JsonElement>(body, headers, secret, tolerance, now);

    /// <summary>As <see cref="Verify"/>, with <c>data</c> read into <typeparamref name="TData"/> (e.g. <see cref="PostPublishedData"/>).</summary>
    public static WebhookEvent<TData> Verify<TData>(string body, IEnumerable<KeyValuePair<string, string>> headers, string secret, TimeSpan? tolerance = null, DateTimeOffset? now = null)
    {
        string Header(string name) =>
            headers.FirstOrDefault(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Value
            ?? throw new WebhookVerificationException($"Missing {name} header");
        var id = Header("webhook-id");
        var timestamp = Header("webhook-timestamp");
        var signatures = Header("webhook-signature");

        if (!long.TryParse(timestamp, out var seconds))
        {
            throw new WebhookVerificationException("Invalid webhook-timestamp header");
        }
        var age = (now ?? DateTimeOffset.UtcNow) - DateTimeOffset.FromUnixTimeSeconds(seconds);
        if (age.Duration() > (tolerance ?? DefaultTolerance))
        {
            throw new WebhookVerificationException("Webhook timestamp is outside the tolerance");
        }

        var key = Convert.FromBase64String(secret.StartsWith("whsec_", StringComparison.Ordinal) ? secret[6..] : secret);
        var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}"));
        // Several signatures are listed while the secret rotates: any one may match.
        var valid = signatures.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(entry =>
        {
            var parts = entry.Split(',', 2);
            if (parts.Length != 2 || parts[0] != "v1")
            {
                return false;
            }
            var given = new byte[32];
            return Convert.TryFromBase64String(parts[1], given, out var n) && n == 32 && CryptographicOperations.FixedTimeEquals(given, expected);
        });
        if (!valid)
        {
            throw new WebhookVerificationException("No matching webhook signature");
        }
        return JsonSerializer.Deserialize<WebhookEvent<TData>>(body)
            ?? throw new WebhookVerificationException("Empty webhook body");
    }

    /// <summary>The event's <c>data</c> as its typed record (<see cref="WebhookEventTypes.DataTypes"/>), or the raw JSON for a type this version does not know.</summary>
    public static object DataOf(WebhookEvent<JsonElement> evt) =>
        WebhookEventTypes.DataTypes.TryGetValue(evt.Type, out var type) ? evt.Data.Deserialize(type)! : evt.Data;
}
