using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Splitter.Api.Ai;
using Splitter.Api.Jobs;

namespace Splitter.Api.Tests;

public class EmbeddingJobsTests
{
    private const string Scuba =
        """{"sourceTable":"expenses","sourceId":"e1","text":"Scuba diving.","participantIds":["user-a","user-b"]}""";

    private static EmbeddingJobs Jobs(string convexReply, FakeHttp qdrant, FakeHttp? ollama = null) => new(
        new FakeConvex(_ => convexReply),
        new OllamaClient(new HttpClient(ollama ?? FakeHttp.Ollama()), TestConfig.Create()),
        new QdrantClient(new HttpClient(qdrant), TestConfig.Create()),
        NullLogger<EmbeddingJobs>.Instance);

    private static bool IsUpsert(SentRequest request) => request.Method == "PUT" && request.Path.EndsWith("/points");

    private static bool IsDelete(SentRequest request) => request.Path.EndsWith("/points/delete");

    [Fact]
    public async Task Saved_point_has_participants_and_no_personal_text()
    {
        var qdrant = FakeHttp.Ok();
        var ollama = FakeHttp.Ollama();

        await Jobs(Scuba, qdrant, ollama).UpsertAsync("expenses", "e1");

        var payload = qdrant.Requests.Single(IsUpsert).Json.GetProperty("points")[0].GetProperty("payload");
        Assert.Equal(["user-a", "user-b"], payload.GetProperty("participantIds").EnumerateArray().Select(id => id.GetString()));
        Assert.False(payload.TryGetProperty("text", out _));
        Assert.Equal("search_document: Scuba diving.", ollama.Requests.Single().Json.GetProperty("input")[0].GetString());
    }

    [Theory]
    [InlineData("""{"sourceTable":"expenses","sourceId":"e1","text":"x"}""")]
    [InlineData("""{"sourceTable":"expenses","sourceId":"e1","text":"x","participantIds":[]}""")]
    public async Task Record_without_participants_is_not_saved(string document)
    {
        var qdrant = FakeHttp.Ok();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Jobs(document, qdrant).UpsertAsync("expenses", "e1"));
        Assert.DoesNotContain(qdrant.Requests, IsUpsert);
    }

    [Fact]
    public async Task Reindex_saves_everything_then_removes_old_points()
    {
        var qdrant = FakeHttp.Ok();

        await Jobs($"[{Scuba}]", qdrant).ReindexAsync(CancellationToken.None);

        var upsert = qdrant.Requests.FindIndex(IsUpsert);
        var delete = qdrant.Requests.FindIndex(IsDelete);
        Assert.InRange(upsert, 0, delete - 1);

        // The points just saved must be newer than the cut-off.
        var indexedAt = qdrant.Requests[upsert].Json.GetProperty("points")[0].GetProperty("payload").GetProperty("indexedAt").GetInt64();
        var cutOff = qdrant.Requests[delete].Json.GetProperty("filter").GetProperty("must_not")[0].GetProperty("range").GetProperty("gte").GetInt64();
        Assert.True(indexedAt >= cutOff);
    }

    [Fact]
    public async Task Failed_reindex_removes_nothing()
    {
        // 21 records make two batches; the second one fails.
        var documents = JsonSerializer.Serialize(
            Enumerable.Repeat(JsonSerializer.Deserialize<JsonElement>(Scuba), 21));
        var upserts = 0;
        var qdrant = new FakeHttp(request => IsUpsert(request) && ++upserts == 2
            ? (HttpStatusCode.InternalServerError, "down")
            : (HttpStatusCode.OK, "{}"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Jobs(documents, qdrant).ReindexAsync(CancellationToken.None));
        Assert.Equal(2, upserts);
        Assert.DoesNotContain(qdrant.Requests, IsDelete);
    }
}
