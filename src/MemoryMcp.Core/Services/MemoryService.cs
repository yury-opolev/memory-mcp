using MemoryMcp.Core.Configuration;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MemoryMcp.Core.Services;

/// <summary>
/// Orchestrates chunking, embedding, and storage for memory operations.
/// Uses <see cref="IOptionsMonitor{TOptions}"/> so that <see cref="MemoryMcpOptions.DuplicateThreshold"/>
/// and other options can be updated at runtime without restarting the service.
/// </summary>
public class MemoryService : IMemoryService
{
    private readonly IChunkingService chunking;
    private readonly IEmbeddingService embedding;
    private readonly IMemoryStore store;
    private readonly IOptionsMonitor<MemoryMcpOptions> optionsMonitor;
    private readonly ILogger<MemoryService> logger;

    public MemoryService(
        IChunkingService chunking,
        IEmbeddingService embedding,
        IMemoryStore store,
        IOptionsMonitor<MemoryMcpOptions> optionsMonitor,
        ILogger<MemoryService> logger)
    {
        this.chunking = chunking;
        this.embedding = embedding;
        this.store = store;
        this.optionsMonitor = optionsMonitor;
        this.logger = logger;
    }

    public Task<IngestResult> IngestAsync(string content, string? title = null, List<string>? tags = null, bool force = false, CancellationToken cancellationToken = default) =>
        this.IngestAsync(content, title, tags, force, sources: null, cancellationToken);

    public async Task<IngestResult> IngestAsync(string content, string? title, List<string>? tags, bool force, IReadOnlyList<string>? sources, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new ArgumentException("Content cannot be empty.", nameof(content));
        }

        // Read current options on each call so runtime changes take effect immediately.
        var currentOptions = this.optionsMonitor.CurrentValue;
        float[]? contentVector = null;

        // Duplicate guard: check for near-identical existing memories
        if (!force && currentOptions.DuplicateThreshold > 0 && currentOptions.DuplicateSearchLimit > 0)
        {
            contentVector = await this.embedding.EmbedAsync(content, cancellationToken);
            var similar = await this.FindSimilarAsync(
                contentVector,
                currentOptions.DuplicateSearchLimit,
                currentOptions.DuplicateThreshold,
                cancellationToken);

            if (similar.Count > 0)
            {
                var highestScore = similar[0].Score;
                this.logger.LogWarning(
                    "Duplicate guard rejected ingest: {Count} similar memories found (highest score: {Score:F3}).",
                    similar.Count,
                    highestScore);

                return new IngestResult
                {
                    Success = false,
                    RejectionReason = $"Found {similar.Count} existing memories above similarity threshold ({currentOptions.DuplicateThreshold:F2}). " +
                        $"Highest similarity: {highestScore:F3}. " +
                        "Use force=true to override, or update the existing memory instead.",
                    SimilarMemories = similar.Select(s => new SimilarMemory
                    {
                        MemoryId = s.MemoryId,
                        Title = s.Title,
                        Content = s.Content,
                        Score = s.Score,
                    }).ToList(),
                };
            }
        }

        var memoryId = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;
        var resolvedTags = tags ?? [];
        var resolvedSources = sources?.ToList() ?? [];

        // Chunk the content
        var chunkInfos = this.chunking.Chunk(content);
        this.logger.LogDebug("Memory {MemoryId}: content split into {ChunkCount} chunks.", memoryId, chunkInfos.Count);

        // Embed chunks. Optimization: reuse the embedding from the dedup check for single-chunk content.
        IReadOnlyList<float[]> vectors;
        if (chunkInfos.Count == 1 && contentVector is not null)
        {
            vectors = [contentVector];
        }
        else
        {
            var chunkTexts = chunkInfos.Select(c => c.Text).ToList();
            vectors = await this.embedding.EmbedBatchAsync(chunkTexts, cancellationToken);
        }

        // Build chunk records
        var chunks = chunkInfos.Select(ci => new ChunkRecord
        {
            MemoryId = memoryId,
            ChunkIndex = ci.ChunkIndex,
            StartOffset = ci.StartOffset,
            Length = ci.Length,
            Title = title,
            Tags = resolvedTags,
            Sources = resolvedSources,
            CreatedAt = now,
            UpdatedAt = now,
        }).ToList();

        // Store everything
        await this.store.StoreMemoryAsync(memoryId, content, chunks, vectors.ToList(), cancellationToken);

        this.logger.LogInformation("Ingested memory {MemoryId} with {ChunkCount} chunks.", memoryId, chunks.Count);
        return new IngestResult { Success = true, MemoryId = memoryId };
    }

    public async Task<MemoryResult?> GetAsync(string memoryId, CancellationToken cancellationToken = default)
    {
        return await this.store.GetMemoryAsync(memoryId, cancellationToken);
    }

    public Task<MemoryResult?> UpdateAsync(string memoryId, string? content = null, string? title = null, List<string>? tags = null, CancellationToken cancellationToken = default) =>
        this.UpdateAsync(memoryId, content, title, tags, sources: null, cancellationToken);

    public async Task<MemoryResult?> UpdateAsync(string memoryId, string? content, string? title, List<string>? tags, IReadOnlyList<string>? sources, CancellationToken cancellationToken = default)
    {
        if (!await this.store.ExistsAsync(memoryId, cancellationToken))
        {
            return null;
        }

        if (content is not null)
        {
            // Content changed: need to re-chunk and re-embed.
            // Get existing metadata to preserve title/tags if not being updated.
            var existing = await this.store.GetMemoryAsync(memoryId, cancellationToken);
            if (existing is null)
            {
                return null;
            }

            var resolvedTitle = title ?? existing.Title;
            var resolvedTags = tags ?? existing.Tags;
            var resolvedSources = sources?.ToList() ?? existing.Sources;
            var now = DateTimeOffset.UtcNow;

            // Delete old chunks and vectors
            await this.store.DeleteMemoryAsync(memoryId, cancellationToken);

            // Re-chunk
            var chunkInfos = this.chunking.Chunk(content);
            this.logger.LogDebug("Memory {MemoryId}: re-chunked into {ChunkCount} chunks.", memoryId, chunkInfos.Count);

            // Re-embed
            var chunkTexts = chunkInfos.Select(c => c.Text).ToList();
            var vectors = await this.embedding.EmbedBatchAsync(chunkTexts, cancellationToken);

            // Build new chunk records
            var chunks = chunkInfos.Select(ci => new ChunkRecord
            {
                MemoryId = memoryId,
                ChunkIndex = ci.ChunkIndex,
                StartOffset = ci.StartOffset,
                Length = ci.Length,
                Title = resolvedTitle,
                Tags = resolvedTags,
                Sources = resolvedSources,
                CreatedAt = existing.CreatedAt,
                UpdatedAt = now,
            }).ToList();

            // Store
            await this.store.StoreMemoryAsync(memoryId, content, chunks, vectors.ToList(), cancellationToken);
            this.logger.LogInformation("Updated memory {MemoryId} content with {ChunkCount} chunks.", memoryId, chunks.Count);
        }
        else
        {
            // Metadata-only update (title, tags and/or sources)
            if (title is not null || tags is not null || sources is null)
            {
                var now = DateTimeOffset.UtcNow;
                await this.store.UpdateMetadataAsync(memoryId, title, tags, now, cancellationToken);
            }

            if (sources is not null)
            {
                await this.store.SetSourcesAsync(memoryId, sources, cancellationToken);
            }

            this.logger.LogInformation("Updated memory {MemoryId} metadata.", memoryId);
        }

        return await this.store.GetMemoryAsync(memoryId, cancellationToken);
    }

    public Task<IReadOnlyList<string>> FindWithAnySourceAsync(IReadOnlyCollection<string> sources, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return this.store.FindMemoryIdsWithAnySourceAsync(sources, cancellationToken);
    }

    public Task<bool> AddSourcesAsync(string memoryId, IReadOnlyCollection<string> sources, int maxCount, CancellationToken cancellationToken = default) =>
        this.AddSourcesAsync(memoryId, sources, maxCount, null, cancellationToken);

    public Task<bool> AddSourcesAsync(string memoryId, IReadOnlyCollection<string> sources, int maxCount, IReadOnlyCollection<string>? evictFirstPrefixes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return sources.Count == 0
            ? this.store.ExistsAsync(memoryId, cancellationToken)
            : this.store.AddSourcesAsync(memoryId, sources, maxCount, evictFirstPrefixes, cancellationToken);
    }

    public Task<bool> RemoveSourcesAsync(string memoryId, IReadOnlyCollection<string> sources, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return sources.Count == 0
            ? this.store.ExistsAsync(memoryId, cancellationToken)
            : this.store.RemoveSourcesAsync(memoryId, sources, cancellationToken);
    }

    public async Task<bool> DeleteAsync(string memoryId, CancellationToken cancellationToken = default)
    {
        var deleted = await this.store.DeleteMemoryAsync(memoryId, cancellationToken);
        if (deleted)
        {
            this.logger.LogInformation("Deleted memory {MemoryId}.", memoryId);
        }
        return deleted;
    }

    public async Task<int> DeleteManyAsync(IReadOnlyCollection<string> memoryIds, CancellationToken cancellationToken = default)
    {
        var deleted = await this.store.DeleteMemoriesAsync(memoryIds, cancellationToken);
        this.logger.LogInformation("Deleted {Count} memories in one batch.", deleted);
        return deleted;
    }

    public async Task<List<SearchResult>> SearchAsync(string query, int limit = 5, float? minScore = null, List<string>? tags = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException("Query cannot be empty.", nameof(query));
        }

        // Embed the query
        var queryVector = await this.embedding.EmbedAsync(query, cancellationToken);

        // Search
        return await this.store.SearchAsync(queryVector, limit, minScore, tags, cancellationToken);
    }

    public async Task<List<SearchResult>> FindSimilarAsync(string text, int limit, float minScore, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("Text cannot be empty.", nameof(text));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        var vector = await this.embedding.EmbedAsync(text, cancellationToken);
        return await this.FindSimilarAsync(vector, limit, minScore, cancellationToken);
    }

    public Task<List<SearchResult>> FindSimilarAsync(float[] vector, int limit, float minScore, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(vector);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        // The store's vector search is an exact cosine scan; no tag filter, no keyword fusion.
        return this.store.SearchAsync(vector, limit, minScore, tags: null, cancellationToken);
    }
}
