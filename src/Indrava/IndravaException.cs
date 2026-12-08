using System.Text.Json.Nodes;

namespace Indrava;

/// <summary>The API refused or failed. <see cref="Code"/> is the API's own (<c>FORBIDDEN</c>, <c>PLAN_LIMIT_REACHED</c>, ...).</summary>
public sealed class IndravaException : Exception
{
    public IndravaException(int status, JsonNode? body, TimeSpan? retryAfter = null)
        : base(body is JsonObject o && o["message"] is JsonValue m && m.TryGetValue<string>(out var text) ? text : $"The API answered {status}")
    {
        Status = status;
        Body = body;
        RetryAfter = retryAfter;
    }

    /// <summary>The HTTP status.</summary>
    public int Status { get; }

    /// <summary>The decoded error body, or null when empty.</summary>
    public JsonNode? Body { get; }

    /// <summary>How long to wait, on a 429 that said so.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>The API's error code, when it sent one.</summary>
    public string? Code => Body?["code"]?.GetValue<string>();

    /// <summary>The API's extra detail of the error, when it sent any.</summary>
    public JsonNode? ErrorData => Body?["data"];
}
