using MemoryMcp.Core.Models;

namespace MemoryMcp.Core.Storage;

/// <summary>
/// Persistence layer for memory chunks, vectors, and content files.
/// </summary>
public interface IMemoryStore
{
    /// <summary>
    /// Initializes the database schema and directories. Must be called once at startup.
    /// </summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores chunks and their vectors for a memory, and writes the content file.
    /// </summary>
    /// <param name="memoryId">The memory identifier.</param>
    /// <param name="content">The full memory content (written to file).</param>
    /// <param name="chunks">The chunk records to store.</param>
    /// <param name="vectors">The embedding vectors, one per chunk (same order as chunks).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task StoreMemoryAsync(string memoryId, string content, List<ChunkRecord> chunks, List<float[]> vectors, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves a memory by its ID. Returns metadata from the first chunk and content from file.
    /// </summary>
    /// <param name="memoryId">The memory identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The memory result, or null if not found.</returns>
    Task<MemoryResult?> GetMemoryAsync(string memoryId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates metadata (title, tags) for all chunks of a memory.
    /// </summary>
    /// <param name="memoryId">The memory identifier.</param>
    /// <param name="title">New title (null to leave unchanged).</param>
    /// <param name="tags">New tags (null to leave unchanged).</param>
    /// <param name="updatedAt">The update timestamp.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task UpdateMetadataAsync(string memoryId, string? title, List<string>? tags, DateTimeOffset updatedAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the sources of every chunk of a memory. The list is opaque to the store. Does not change
    /// <c>UpdatedAt</c>: recording where a memory came from is not an edit of the memory.
    /// </summary>
    /// <param name="memoryId">The memory identifier.</param>
    /// <param name="sources">The new list (may be empty).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when the memory exists.</returns>
    Task<bool> SetSourcesAsync(string memoryId, IReadOnlyList<string> sources, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically appends <paramref name="sources"/> to a memory's sources in one statement: each value kept
    /// once at its first position, then only the newest <paramref name="maxCount"/> kept (oldest dropped).
    /// Does not change <c>UpdatedAt</c>. Concurrent additions never lose each other.
    /// </summary>
    /// <returns>True when the memory exists.</returns>
    Task<bool> AddSourcesAsync(string memoryId, IReadOnlyCollection<string> sources, int maxCount, CancellationToken cancellationToken = default) =>
        this.AddSourcesAsync(memoryId, sources, maxCount, null, cancellationToken);

    /// <summary>
    /// <see cref="AddSourcesAsync(string, IReadOnlyCollection{string}, int, CancellationToken)"/> with a cap that
    /// evicts by class: when over <paramref name="maxCount"/>, values starting with one of
    /// <paramref name="evictFirstPrefixes"/> are dropped before every other value (oldest first within a class);
    /// pinned-prefix values are never dropped before either. Still one atomic statement. Null or empty keeps the
    /// oldest-first rule.
    /// </summary>
    /// <returns>True when the memory exists.</returns>
    Task<bool> AddSourcesAsync(string memoryId, IReadOnlyCollection<string> sources, int maxCount, IReadOnlyCollection<string>? evictFirstPrefixes, CancellationToken cancellationToken = default);

    /// <summary>Atomically removes every value in <paramref name="sources"/> from a memory's sources (order kept).</summary>
    /// <returns>True when the memory exists.</returns>
    Task<bool> RemoveSourcesAsync(string memoryId, IReadOnlyCollection<string> sources, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ids of the memories whose sources contain at least one of <paramref name="sources"/> (exact,
    /// case-sensitive string match). Empty when <paramref name="sources"/> is empty.
    /// </summary>
    /// <param name="sources">The references to look for.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<IReadOnlyList<string>> FindMemoryIdsWithAnySourceAsync(IReadOnlyCollection<string> sources, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes all chunks, vectors, and the content file for a memory.
    /// </summary>
    /// <param name="memoryId">The memory identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if the memory existed and was deleted, false if not found.</returns>
    Task<bool> DeleteMemoryAsync(string memoryId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes many memories as one batch. The erasure guarantee of <see cref="DeleteMemoryAsync"/> holds
    /// when the call returns, but the keyword index is rewritten and the WAL truncated once for the whole
    /// batch instead of once per memory.
    /// </summary>
    /// <param name="memoryIds">The memory identifiers; unknown ones are skipped.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of memories that existed and were deleted.</returns>
    Task<int> DeleteMemoriesAsync(IReadOnlyCollection<string> memoryIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Exact cosine search: scores every chunk that passes the filters (filters are applied before
    /// scoring, so any filter keeps exact recall) and returns memories grouped by ID with the best
    /// chunk score per memory. Ranking is always pure vector similarity.
    /// </summary>
    /// <param name="queryVector">The query embedding vector.</param>
    /// <param name="limit">Maximum number of unique memories to return.</param>
    /// <param name="minScore">Minimum similarity score threshold (optional).</param>
    /// <param name="tags">If provided, only return memories that have at least one of these tags.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Search results ordered by descending similarity score.</returns>
    Task<List<SearchResult>> SearchAsync(float[] queryVector, int limit, float? minScore = null, List<string>? tags = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Exact cosine search like <see cref="SearchAsync"/> with every <paramref name="filter"/> (tags and
    /// excluded ids) applied before scoring, so excluded memories never take a result slot.
    /// </summary>
    /// <param name="queryVector">The query embedding vector.</param>
    /// <param name="limit">Maximum number of unique memories to return.</param>
    /// <param name="minScore">Minimum similarity score threshold (optional).</param>
    /// <param name="filter">Tags and excluded ids.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Search results ordered by descending similarity score.</returns>
    Task<List<SearchResult>> SearchDenseAsync(float[] queryVector, int limit, float? minScore, MemorySearchFilter filter, CancellationToken cancellationToken = default);

    /// <summary>
    /// Why the keyword (FTS5 BM25) index cannot be used — e.g. the linked SQLite engine lacks FTS5
    /// <c>contentless_delete</c> — or null when it is available.
    /// </summary>
    string? KeywordIndexUnavailableReason { get; }

    /// <summary>
    /// BM25 search of the keyword index (folded title and content of each memory) with
    /// <paramref name="filter"/> applied before ranking. Empty when the index is unavailable.
    /// </summary>
    /// <param name="matchExpression">An FTS5 MATCH expression (see <see cref="Retrieval.KeywordQuery.Build"/>).</param>
    /// <param name="limit">Maximum number of memories to return.</param>
    /// <param name="filter">Tags and excluded ids.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Memories ordered by descending BM25 relevance.</returns>
    Task<List<KeywordHit>> KeywordSearchAsync(string matchExpression, int limit, MemorySearchFilter filter, CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-creates every keyword index row from the stored titles and content files (migration and
    /// version changes). Returns the number of indexed memories; 0 when the index is unavailable.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<int> RebuildKeywordIndexAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks whether a memory with the given ID exists.
    /// </summary>
    /// <param name="memoryId">The memory identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if the memory exists.</returns>
    Task<bool> ExistsAsync(string memoryId, CancellationToken cancellationToken = default);
}
