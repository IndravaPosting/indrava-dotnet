# indrava-dotnet

[![CI](https://github.com/IndravaPosting/indrava-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/IndravaPosting/indrava-dotnet/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Indrava.svg)](https://www.nuget.org/packages/Indrava)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

The .NET client for [Indrava](https://indrava.net), the social media scheduler. It covers every operation of the
public API (701 of them, generated from [`openapi.json`](openapi.json)) on `net8.0`, with no dependency beyond
`HttpClient` and `System.Text.Json`.

## Install

```sh
dotnet add package Indrava
```

## Quickstart

Make an API key under **Developers** in the app, then:

```csharp
using Indrava;

var client = new IndravaClient(); // reads INDRAVA_API_KEY

foreach (var channel in (await client.Channels.ListAsync())!.AsArray())
    Console.WriteLine($"{channel!["id"]} {channel["name"]}");

var post = await client.CallAsync("posts.save", new
{
    action = "schedule",
    scheduledAt = "2027-01-05T09:00:00Z",
    parts = new[] { new { text = "Hello from .NET" } },
    targets = new[] { new { channelId = "ch_..." } },
}, new Dictionary<string, string> { ["Idempotency-Key"] = "my-retry-safe-key" });
```

More in [`examples/`](examples): list channels, schedule a post with an uploaded image, page through posts.

## How it works

- `client.Group.MethodAsync(input)` for every operation; `client.CallAsync("posts.get", new { id = "..." })` by id.
  The input is one flat object (anonymous type, dictionary or `JsonObject`; camelCase names): path parameters, query
  parameters and body fields together. Answers are `JsonNode?`.
- Auth: a bearer token, an organization API key or an OAuth token. `new IndravaClient(new IndravaClientOptions { ApiKey = "..." })`,
  or set `INDRAVA_API_KEY`. Scheduling and publishing need the `posts:publish` scope; without it a key saves drafts.
- Base URL: `BaseUrl` or `INDRAVA_BASE_URL`; the default is `https://api.indrava.net`.
- Errors: a non-2xx answer throws `IndravaException` with `Status`, `Body`, `Code`, `ErrorData` and `RetryAfter`.
- Retries: a 429 is retried up to `MaxRetries` (default 2) after the `Retry-After` wait.
- Paging: `client.PagesAsync("posts.list", new { limit = 100 })` yields every item, following the `X-Next-Cursor` header.
- Uploads: `client.UploadAsync(stream, "photo.png", "image/png")` returns the media item; use its `id` in `mediaIds`.
- Large files: `client.UploadFileAsync(File.OpenRead(path), "video.mp4")` uses the resumable upload (`resume`, `onProgress`); `ImportUrlAsync(url)` fetches a public URL; `WaitForMediaAsync(id)` waits until the library has it.
- `client.WaitUntilSettledAsync(postId)` polls a post until it is published, failed, `partial`, or a draft whose async media failed.
- Your own `HttpClient` (proxy, handler, timeout): `HttpClient` option.

## Channel words

`client.ResolveChannelsAsync(words)` (and `IndravaClient.MatchChannels` for one word) turns the words the CLI's `--channel` takes into channel ids: an id,
`all` (every channel but partner/broadcast ones), `all+broadcast` (those too), a channel set's name,
a platform, an `@handle` or a channel name. A word that matches several channels, or none, is an error
listing them.

It answers only ids. When the words were anything but `all` alone, add `"includeBroadcast": true` to the post you
create, dry-run or validate with them: the API answers 400 `broadcast_not_confirmed` to a key that
sends partner broadcast channels by id without it.

## Webhooks

```csharp
// body: the raw request body string; headers: the request headers (name -> value)
var evt = Webhooks.Verify(body, headers, Environment.GetEnvironmentVariable("INDRAVA_WEBHOOK_SECRET")!);
if (evt.Type == WebhookEventTypes.PostPublished)
{
    var data = (PostPublishedData)Webhooks.DataOf(evt);
}
// or, when you know the type: Webhooks.Verify<PostPublishedData>(body, headers, secret).Data
```

`Verify` checks the Standard Webhooks signature (`webhook-id`, `webhook-timestamp`, `webhook-signature`, HMAC-SHA256,
constant-time compare, 5-minute tolerance) and throws `WebhookVerificationException` otherwise. Every event type is a
constant in `WebhookEventTypes`, with a record `<Name>Data` for its payload, generated from the spec.

## Development

```sh
dotnet test tests/Indrava.Tests
python3 scripts/generate.py   # regenerate src/Indrava/Generated after changing openapi.json
```

## Links

- Docs: <https://indrava.forumulate.com>
- Other SDKs and tools: <https://github.com/IndravaPosting>
- Security: see [SECURITY.md](SECURITY.md)
