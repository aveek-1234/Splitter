using System.Text.Json;

namespace Splitter.Api.Ai;

public sealed class QdrantClient
{
    private readonly HttpClient _http;
    private readonly string _collection;

    public QdrantClient(HttpClient http, IConfiguration configuration)
    {
        _http = http;
        var baseUrl = (configuration["Qdrant:Url"]
            ?? Environment.GetEnvironmentVariable("QDRANT_URL")
            ?? "http://localhost:6333").TrimEnd('/');
        _http.BaseAddress = new Uri(baseUrl + "/");
        _collection = configuration["Qdrant:Collection"]
            ?? Environment.GetEnvironmentVariable("QDRANT_COLLECTION")
            ?? "splitter_embeddings";
    }

    public string Collection => _collection;

    public async Task EnsureCollectionAsync(CancellationToken cancellationToken = default)
    {
        using var existing = await _http.GetAsync($"collections/{Uri.EscapeDataString(_collection)}", cancellationToken);
        if (!existing.IsSuccessStatusCode)
        {
            using var create = await _http.PutAsJsonAsync(
                $"collections/{Uri.EscapeDataString(_collection)}",
                new
                {
                    vectors = new { size = 768, distance = "Cosine" },
                },
                cancellationToken);

            // Conflict means another job created it first.
            if (create.StatusCode != System.Net.HttpStatusCode.Conflict)
            {
                await EnsureSuccessAsync(create, "collection setup", cancellationToken);
            }
        }

        // Every search filters on participantIds. Creating an index that exists is a no-op.
        using var index = await _http.PutAsJsonAsync(
            $"collections/{Uri.EscapeDataString(_collection)}/index?wait=true",
            new { field_name = "participantIds", field_schema = "keyword" },
            cancellationToken);
        await EnsureSuccessAsync(index, "index setup", cancellationToken);
    }

    /// <summary>Finds the closest records that <paramref name="userId"/> is part of.</summary>
    public async Task<List<QdrantSearchHit>> SearchAsync(
        float[] vector,
        string userId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        // Without a user the search would cover everyone's records.
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        using var response = await _http.PostAsJsonAsync(
            $"collections/{Uri.EscapeDataString(_collection)}/points/search",
            new
            {
                vector,
                filter = new
                {
                    must = new[]
                    {
                        new { key = "participantIds", match = new { value = userId } },
                    },
                },
                limit,
                with_payload = true,
            },
            cancellationToken);

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Qdrant search failed: {(int)response.StatusCode} {body}");
        }

        using var document = JsonDocument.Parse(body);
        var hits = new List<QdrantSearchHit>();
        if (!document.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Array)
        {
            return hits;
        }

        foreach (var item in result.EnumerateArray())
        {
            var score = item.TryGetProperty("score", out var scoreEl) ? scoreEl.GetDouble() : 0;
            var payload = item.TryGetProperty("payload", out var payloadEl) ? payloadEl.Clone() : default;
            hits.Add(new QdrantSearchHit(score, payload));
        }

        return hits;
    }

    public async Task UpsertAsync(IReadOnlyList<QdrantPoint> points, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PutAsJsonAsync(
            $"collections/{Uri.EscapeDataString(_collection)}/points?wait=true",
            new
            {
                points = points.Select(point => new
                {
                    id = point.Id,
                    vector = point.Vector,
                    payload = point.Payload,
                }),
            },
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"Qdrant upsert failed: {(int)response.StatusCode} {text}");
        }
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
        => DeletePointsAsync(new { points = new[] { id } }, cancellationToken);

    /// <summary>Removes every point that was not saved at or after <paramref name="since"/>.</summary>
    public Task DeleteNotIndexedSinceAsync(DateTimeOffset since, CancellationToken cancellationToken = default)
        => DeletePointsAsync(
            new
            {
                filter = new
                {
                    // must_not also matches older points that have no indexedAt at all.
                    must_not = new[]
                    {
                        new { key = "indexedAt", range = new { gte = since.ToUnixTimeMilliseconds() } },
                    },
                },
            },
            cancellationToken);

    private async Task DeletePointsAsync(object selector, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync(
            $"collections/{Uri.EscapeDataString(_collection)}/points/delete?wait=true",
            selector,
            cancellationToken);
        await EnsureSuccessAsync(response, "delete", cancellationToken);
    }

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        string operation,
        CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"Qdrant {operation} failed: {(int)response.StatusCode} {text}");
        }
    }
}

public sealed record QdrantSearchHit(double Score, JsonElement Payload);

public sealed record QdrantPoint(string Id, float[] Vector, object Payload);
