using Splitter.Api.Ai;
using Splitter.Api.Convex;
using System.Text.Json;

namespace Splitter.Api.Jobs;

public sealed class EmbeddingJobs
{
    private const int ReindexBatchSize = 20;

    private readonly IConvexClient _convex;
    private readonly OllamaClient _ollama;
    private readonly QdrantClient _qdrant;
    private readonly ILogger<EmbeddingJobs> _logger;

    public EmbeddingJobs(
        IConvexClient convex,
        OllamaClient ollama,
        QdrantClient qdrant,
        ILogger<EmbeddingJobs> logger)
    {
        _convex = convex;
        _ollama = ollama;
        _qdrant = qdrant;
        _logger = logger;
    }

    public Task UpsertAsync(string sourceTable, string sourceId)
        => UpsertAsync(sourceTable, sourceId, CancellationToken.None);

    public async Task UpsertAsync(string sourceTable, string sourceId, CancellationToken cancellationToken)
    {
        await _qdrant.EnsureCollectionAsync(cancellationToken);
        var document = await _convex.QueryAsServerAsync(
            "embeddings:getEmbeddableDocument",
            new { sourceTable, sourceId },
            cancellationToken);

        if (document.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            _logger.LogInformation("No embeddable document for {Table}:{Id}", sourceTable, sourceId);
            return;
        }

        var text = document.GetProperty("text").GetString() ?? string.Empty;
        var embeddings = await _ollama.EmbedDocumentsAsync(new[] { text }, cancellationToken);
        var point = BuildPoint(document, embeddings[0]);
        await _qdrant.UpsertAsync(new[] { point }, cancellationToken);
    }

    public Task DeleteAsync(string sourceTable, string sourceId)
        => DeleteAsync(sourceTable, sourceId, CancellationToken.None);

    public async Task DeleteAsync(string sourceTable, string sourceId, CancellationToken cancellationToken)
    {
        var id = UuidV5.Create(UuidV5.DnsNamespace, $"{sourceTable}:{sourceId}").ToString();
        await _qdrant.DeleteAsync(id, cancellationToken);
    }

    /// <summary>
    /// Saves every record again, then removes points whose record no longer exists.
    /// Also recovers jobs lost in a restart, because Hangfire's queue is in memory.
    /// </summary>
    public async Task ReindexAsync(CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.UtcNow;
        await _qdrant.EnsureCollectionAsync(cancellationToken);
        var documents = await _convex.QueryAsServerAsync("embeddings:getAllEmbeddableDocuments", new { }, cancellationToken);
        if (documents.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Convex did not return a list of documents to index.");
        }

        var count = 0;
        foreach (var batch in documents.EnumerateArray().Chunk(ReindexBatchSize))
        {
            var texts = batch.Select(doc => doc.GetProperty("text").GetString() ?? string.Empty).ToList();
            var embeddings = await _ollama.EmbedDocumentsAsync(texts, cancellationToken);
            var points = batch.Select((doc, index) => BuildPoint(doc, embeddings[index])).ToList();
            await _qdrant.UpsertAsync(points, cancellationToken);
            count += points.Count;
        }

        // Reached only if every batch was saved, so a failed run never removes anything.
        await _qdrant.DeleteNotIndexedSinceAsync(startedAt, cancellationToken);
        _logger.LogInformation("Reindexed {Count} records for chatbot search", count);
    }

    private static QdrantPoint BuildPoint(JsonElement document, float[] embedding)
    {
        var sourceTable = document.GetProperty("sourceTable").GetString();
        var sourceId = document.GetProperty("sourceId").GetString();
        var participantIds = document.TryGetProperty("participantIds", out var ids) && ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Select(id => id.GetString()).Where(id => !string.IsNullOrWhiteSpace(id)).ToArray()
            : [];
        if (participantIds.Length == 0)
        {
            // Searches are limited by participant, so a record must say who it belongs to.
            throw new InvalidOperationException($"{sourceTable}:{sourceId} has no participantIds.");
        }

        var id = UuidV5.Create(UuidV5.DnsNamespace, $"{sourceTable}:{sourceId}").ToString();
        // Only IDs are kept here; the chatbot loads the record itself from Convex.
        return new QdrantPoint(id, embedding, new
        {
            sourceTable,
            sourceId,
            participantIds,
            indexedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        });
    }
}
