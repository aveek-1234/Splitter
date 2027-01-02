using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Splitter.Api.Convex;

namespace Splitter.Api.Tests;

internal sealed record SentRequest(string Method, string Path, string Body)
{
    public JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Body);
}

/// <summary>Records each request and answers with whatever the test supplies.</summary>
internal sealed class FakeHttp(Func<SentRequest, (HttpStatusCode Status, string Body)> respond) : HttpMessageHandler
{
    public List<SentRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var sent = new SentRequest(request.Method.Method, request.RequestUri!.AbsolutePath, body);
        Requests.Add(sent);
        var (status, responseBody) = respond(sent);
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
        };
    }

    public static FakeHttp Ok(string body = "{}") => new(_ => (HttpStatusCode.OK, body));

    /// <summary>An Ollama that returns one vector per input.</summary>
    public static FakeHttp Ollama() => new(request =>
    {
        var count = request.Json.GetProperty("input").GetArrayLength();
        return (HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            embeddings = Enumerable.Repeat(new[] { 0.1f, 0.2f }, count),
        }));
    });
}

internal sealed class FakeConvex(Func<string, string> respond) : IConvexClient
{
    public List<(string Path, string Args, string? Token)> Calls { get; } = [];

    private Task<JsonElement> Reply(string path, object? args, string? token)
    {
        Calls.Add((path, JsonSerializer.Serialize(args), token));
        return Task.FromResult(JsonSerializer.Deserialize<JsonElement>(respond(path)));
    }

    public Task<JsonElement> QueryAsync(string path, object? args, string? bearerToken, CancellationToken cancellationToken = default) => Reply(path, args, bearerToken);
    public Task<JsonElement> MutationAsync(string path, object? args, string? bearerToken, CancellationToken cancellationToken = default) => Reply(path, args, bearerToken);
    public Task<JsonElement> ActionAsync(string path, object? args, string? bearerToken, CancellationToken cancellationToken = default) => Reply(path, args, bearerToken);
    public Task<JsonElement> QueryAsServerAsync(string path, object args, CancellationToken cancellationToken = default) => Reply(path, args, null);
    public Task<JsonElement> MutationAsServerAsync(string path, object args, CancellationToken cancellationToken = default) => Reply(path, args, null);
    public Task<JsonElement> ActionAsServerAsync(string path, object args, CancellationToken cancellationToken = default) => Reply(path, args, null);
}

internal static class TestConfig
{
    public static IConfiguration Create() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Groq:ApiKey"] = "test-key",
            ["Qdrant:Collection"] = "test",
        })
        .Build();
}
