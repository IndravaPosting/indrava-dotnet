// dotnet run --project examples -- channels | schedule <channelId> <image.png> | posts
using Indrava;

var client = new IndravaClient(); // INDRAVA_API_KEY

switch (args.FirstOrDefault())
{
    case "channels":
        foreach (var channel in (await client.Channels.ListAsync())!.AsArray())
        {
            Console.WriteLine($"{channel!["id"]}  {channel["name"]}");
        }
        break;

    case "schedule":
        await using (var file = File.OpenRead(args[2]))
        {
            var media = await client.UploadAsync(file, Path.GetFileName(args[2]), "image/png");
            var post = await client.CallAsync("posts.save", new
            {
                action = "schedule",
                scheduledAt = DateTimeOffset.UtcNow.AddDays(1),
                parts = new[] { new { text = "Hello from the .NET SDK", mediaIds = new[] { media!["id"]!.GetValue<string>() } } },
                targets = new[] { new { channelId = args[1] } },
            }, new Dictionary<string, string> { ["Idempotency-Key"] = Guid.NewGuid().ToString() });
            Console.WriteLine($"Created {post!["id"]}");
        }
        break;

    case "posts":
        await foreach (var post in client.PagesAsync("posts.list", new { status = new[] { "scheduled" }, limit = 50 }))
        {
            Console.WriteLine($"{post!["id"]}  {post["status"]}");
        }
        break;

    default:
        Console.WriteLine("usage: channels | schedule <channelId> <image.png> | posts");
        break;
}
