using MemoryMcp.Core.Models;

namespace MemoryMcp.Core.Services;

/// <summary>
/// High-level memory operations: ingest, get, update, delete, search.
/// Orchestrates chunking, embedding, and storage.
/// </summary>
public interface IMemoryService
{
    /// <summary>
    /// Ingests a new memory: chunks the content, embeds each chunk, and stores everything.
    /// When <paramref name="force"/> is false (default), performs a similarity check first
    /// and rejects the ingest if any near-duplicates exist above the configured threshold.
    /// </summary>
    /// <param name="content">The full memory content text.</param>
    /// <param name="title">Optional short title/label.</param>
    /// <param name="tags">Optional tags for categorization.</param>
    /// <param name="force">If true, bypass the duplicate check and always store.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An <see cref="IngestResult"/> indicating success or duplicate rejection
    /// with details of all similar memories found.</returns>
    Task<IngestResult> IngestAsync(string content, string? title = null, List<string>? tags = null, bool force = false, CancellationToken cancellationToken = default) =>
        this.IngestAsync(content, title, tags, force, sources: null, cancellationToken);

    /// <summary>
    /// Same as <see cref="IngestAsync(string, string?, List{string}?, bool, CancellationToken)"/> and records
    /// <paramref name="sources"/>: opaque references to where the memory came from (null or empty = none).
    /// </summary>
    Task<IngestResult> IngestAsync(string content, string? title, List<string>? tags, bool force, IReadOnlyList<string>? sources, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves a memory by its ID, including full content.
    /// </summary>
    /// <param name="memoryId">The memory identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The memory result, or null if not found.</returns>
    Task<MemoryResult?> GetAsync(string memoryId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates an existing memory. If content changes, re-chunks and re-embeds.
    /// </summary>
    /// <param name="memoryId">The memory identifier.</param>
    /// <param name="content">New content (null to leave unchanged).</param>
    /// <param name="title">New title (null to leave unchanged).</param>
    /// <param name="tags">New tags (null to leave unchanged).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The updated memory result.</returns>
    Task<MemoryResult?> UpdateAsync(string memoryId, string? content = null, string? title = null, List<string>? tags = null, CancellationToken cancellationToken = default) =>
        this.UpdateAsync(memoryId, content, title, tags, sources: null, cancellationToken);

    /// <summary>
    /// Same as <see cref="UpdateAsync(string, string?, string?, List{string}?, CancellationToken)"/> and, when
    /// <paramref name="sources"/> is not null, replaces the memory's sources with it. Null keeps the existing
    /// sources (also when the content changes). A sources-only update neither re-embeds nor changes
    /// <c>UpdatedAt</c>.
    /// </summary>
    Task<MemoryResult?> UpdateAsync(string memoryId, string? content, string? title, List<string>? tags, IReadOnlyList<string>? sources, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ids of the memories that have at least one of <paramref name="sources"/> among their sources
    /// (exact string match; "has any source").
    /// </summary>
    /// <param name="sources">The references to look for.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<IReadOnlyList<string>> FindWithAnySourceAsync(IReadOnlyCollection<string> sources, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically adds <paramref name="sources"/> to a memory's sources (each value once, at most
    /// <paramref name="maxCount"/>, oldest dropped). Does not re-embed or change <c>UpdatedAt</c>. Concurrent
    /// additions never lose each other. Returns true when the memory exists.
    /// </summary>
    Task<bool> AddSourcesAsync(string memoryId, IReadOnlyCollection<string> sources, int maxCount, CancellationToken cancellationToken = default) =>
        this.AddSourcesAsync(memoryId, sources, maxCount, null, cancellationToken);

    /// <summary>
    /// As above, but when over <paramref name="maxCount"/> values starting with one of
    /// <paramref name="evictFirstPrefixes"/> (e.g. <c>ev_</c>) are dropped before every other value, oldest first within
    /// a class; pinned-prefix values are never dropped before either. Null or empty keeps the oldest-first rule.
    /// </summary>
    Task<bool> AddSourcesAsync(string memoryId, IReadOnlyCollection<string> sources, int maxCount, IReadOnlyCollection<string>? evictFirstPrefixes, CancellationToken cancellationToken = default);

    /// <summary>Atomically removes <paramref name="sources"/> from a memory's sources. Returns true when the memory exists.</summary>
    Task<bool> RemoveSourcesAsync(string memoryId, IReadOnlyCollection<string> sources, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a memory and all its chunks.
    /// </summary>
    /// <param name="memoryId">The memory identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if the memory was found and deleted.</returns>
    Task<bool> DeleteAsync(string memoryId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes many memories as one batch (the keyword index is rewritten once, not per memory).
    /// Returns the number deleted.
    /// </summary>
    Task<int> DeleteManyAsync(IReadOnlyCollection<string> memoryIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Searches memories by semantic similarity to the query text.
    /// </summary>
    /// <param name="query">The search query text.</param>
    /// <param name="limit">Maximum number of results to return.</param>
    /// <param name="minScore">Minimum similarity score threshold (optional).</param>
    /// <param name="tags">Filter by tags: only return memories with at least one matching tag (optional).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Search results ranked by similarity.</returns>
    Task<List<SearchResult>> SearchAsync(string query, int limit = 5, float? minScore = null, List<string>? tags = null, CancellationToken cancellationToken = default);

        /// <summary>
        /// Dense-only similarity lookup for threshold-based callers (duplicate guard, consolidation,
        /// compaction, context injection). Embeds <paramref name="text"/> and returns up to
        /// <paramref name="limit"/> memories whose best-chunk cosine similarity is at least
        /// <paramref name="minScore"/>, best first, across all tags.
        /// Unlike <see cref="SearchAsync"/>, which may later fuse keyword ranking, this method always
        /// ranks by pure cosine similarity, so a threshold keeps its meaning.
        /// </summary>
        /// <param name="text">The text to compare against stored memories.</param>
        /// <param name="limit">Maximum number of memories to return (must be positive).</param>
        /// <param name="minScore">Minimum cosine similarity (-1.0 to 1.0).</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>Similar memories ordered by descending cosine similarity.</returns>
        Task<List<SearchResult>> FindSimilarAsync(string text, int limit, float minScore, CancellationToken cancellationToken = default);

        /// <summary>
        /// Same as <see cref="FindSimilarAsync(string, int, float, CancellationToken)"/> for an
        /// already-computed embedding <paramref name="vector"/>.
        /// </summary>
        /// <param name="vector">The query embedding.</param>
        /// <param name="limit">Maximum number of memories to return (must be positive).</param>
        /// <param name="minScore">Minimum cosine similarity (-1.0 to 1.0).</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>Similar memories ordered by descending cosine similarity.</returns>
        Task<List<SearchResult>> FindSimilarAsync(float[] vector, int limit, float minScore, CancellationToken cancellationToken = default);
}
