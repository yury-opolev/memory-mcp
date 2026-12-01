using MemoryMcp.Core.Configuration;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Security;
using MemoryMcp.Core.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MemoryMcp.Core.Tests.Storage;

/// <summary>Sources: an opaque list of reference strings kept on every chunk of a memory, like Tags.</summary>
public sealed class SqliteVecMemoryStoreSourcesTests : IDisposable
{
    private readonly string tempDir;
    private readonly IOptions<MemoryMcpOptions> options;
    private SqliteVecMemoryStore store;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public SqliteVecMemoryStoreSourcesTests()
    {
        this.tempDir = Path.Combine(Path.GetTempPath(), $"memorymcp_sources_{Guid.NewGuid():N}");
        Directory.CreateDirectory(this.tempDir);
        this.options = Options.Create(new MemoryMcpOptions
        {
            DataDirectory = this.tempDir,
            MemoriesSubdirectory = "memories",
            DatabaseFileName = "test.db",
            Ollama = new OllamaOptions { Dimensions = 4 },
        });
        this.store = this.NewStore();
    }

    public void Dispose()
    {
        this.store.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(this.tempDir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    [Fact]
    public async Task InitializeAsync_ExistingDatabaseWithoutSources_AddsColumnWithEmptyDefault()
    {
        await this.store.InitializeAsync(Ct);
        await this.StoreAsync("m1", sources: ["a"]);
        this.store.Dispose();
        SqliteConnection.ClearAllPools();
        await this.ExecuteRawAsync("ALTER TABLE chunks DROP COLUMN Sources;");

        this.store = this.NewStore();
        await this.store.InitializeAsync(Ct);

        var memory = await this.store.GetMemoryAsync("m1", Ct);
        Assert.NotNull(memory);
        Assert.Empty(memory.Sources);
        await this.StoreAsync("m2", sources: ["b"]);
        Assert.Equal(["b"], (await this.store.GetMemoryAsync("m2", Ct))!.Sources);
    }

    [Fact]
    public async Task InitializeAsync_RunTwice_IsIdempotent()
    {
        await this.store.InitializeAsync(Ct);
        await this.StoreAsync("m1", sources: ["a"]);

        await this.store.InitializeAsync(Ct);

        Assert.Equal(["a"], (await this.store.GetMemoryAsync("m1", Ct))!.Sources);
    }

    [Fact]
    public async Task StoreMemoryAsync_WithSources_RoundTripsOnEveryChunk()
    {
        await this.store.InitializeAsync(Ct);

        await this.StoreAsync("m1", sources: ["ref-1", "ref-2"], chunkCount: 3);

        Assert.Equal(["ref-1", "ref-2"], (await this.store.GetMemoryAsync("m1", Ct))!.Sources);
        Assert.Equal(3, await this.CountChunksWithSourcesAsync("m1", "[\"ref-1\",\"ref-2\"]"));
    }

    [Fact]
    public async Task SetSourcesAsync_ExistingMemory_ReplacesListAndKeepsUpdatedAt()
    {
        await this.store.InitializeAsync(Ct);
        await this.StoreAsync("m1", sources: ["old"], chunkCount: 2);
        var before = (await this.store.GetMemoryAsync("m1", Ct))!.UpdatedAt;

        var found = await this.store.SetSourcesAsync("m1", ["new-1", "new-2"], Ct);

        Assert.True(found);
        var memory = (await this.store.GetMemoryAsync("m1", Ct))!;
        Assert.Equal(["new-1", "new-2"], memory.Sources);
        Assert.Equal(before, memory.UpdatedAt);
        Assert.Equal(2, await this.CountChunksWithSourcesAsync("m1", "[\"new-1\",\"new-2\"]"));
    }

    [Fact]
    public async Task SetSourcesAsync_UnknownMemory_ReturnsFalse()
    {
        await this.store.InitializeAsync(Ct);

        Assert.False(await this.store.SetSourcesAsync("missing", ["x"], Ct));
    }

    [Fact]
    public async Task AddSourcesAsync_NewAndDuplicateValues_AppendsOnceInOrder()
    {
        await this.store.InitializeAsync(Ct);
        await this.StoreAsync("m1", sources: ["a", "b"], chunkCount: 2);

        Assert.True(await this.store.AddSourcesAsync("m1", ["b", "c", "d"], 20, Ct));

        Assert.Equal(["a", "b", "c", "d"], (await this.store.GetMemoryAsync("m1", Ct))!.Sources);
        Assert.Equal(2, await this.CountChunksWithSourcesAsync("m1", "[\"a\",\"b\",\"c\",\"d\"]"));
    }

    [Fact]
    public async Task AddSourcesAsync_OverMax_DropsOldest()
    {
        await this.store.InitializeAsync(Ct);
        await this.StoreAsync("m1", sources: ["a", "b", "c"]);

        await this.store.AddSourcesAsync("m1", ["d", "e"], 4, Ct);

        Assert.Equal(["b", "c", "d", "e"], (await this.store.GetMemoryAsync("m1", Ct))!.Sources);
    }

    [Fact]
    public async Task AddSourcesAsync_PinnedPrefixMarker_IsNeverEvictedByTheCap()
    {
        await this.store.InitializeAsync(Ct);
        await this.StoreAsync("m1", sources: ["owner-edit:2026-11-28", "a", "b", "c"]);

        await this.store.AddSourcesAsync("m1", ["d", "e", "f"], 4, Ct);

        var sources = (await this.store.GetMemoryAsync("m1", Ct))!.Sources;
        Assert.Equal(new[] { "d", "e", "f", "owner-edit:2026-11-28" }, sources.Order(StringComparer.Ordinal));
        Assert.Equal(4, sources.Count);
        Assert.Equal("owner-edit:2026-11-28", sources[0]);
    }

    [Fact]
    public async Task AddSourcesAsync_EvictFirstPrefix_DropsThoseBeforeOthers()
    {
        await this.store.InitializeAsync(Ct);
        await this.StoreAsync("m1", sources: ["msg:1", "ev_1", "msg:2", "ev_2"]);

        await this.store.AddSourcesAsync("m1", ["ev_3", "msg:3"], 4, ["ev_"], Ct);

        Assert.Equal(["msg:1", "msg:2", "ev_3", "msg:3"], (await this.store.GetMemoryAsync("m1", Ct))!.Sources);
    }

    [Fact]
    public async Task AddSourcesAsync_EvictFirstPrefixOnly_NewEvidenceYieldsToOlderOthers()
    {
        await this.store.InitializeAsync(Ct);
        await this.StoreAsync("m1", sources: ["msg:1", "msg:2", "msg:3", "msg:4"]);

        await this.store.AddSourcesAsync("m1", ["ev_9"], 4, ["ev_"], Ct);

        Assert.Equal(["msg:1", "msg:2", "msg:3", "msg:4"], (await this.store.GetMemoryAsync("m1", Ct))!.Sources);
    }

    [Fact]
    public async Task AddSourcesAsync_NoEvictFirstPrefixes_KeepsOldestFirstRule()
    {
        await this.store.InitializeAsync(Ct);
        await this.StoreAsync("m1", sources: ["msg:1", "ev_1", "msg:2", "ev_2"]);

        await this.store.AddSourcesAsync("m1", ["ev_3", "msg:3"], 4, null, Ct);

        Assert.Equal(["msg:2", "ev_2", "ev_3", "msg:3"], (await this.store.GetMemoryAsync("m1", Ct))!.Sources);
    }

    [Fact]
    public async Task AddSourcesAsync_ConcurrentOwnerEditAndEvidenceOnFullMemory_KeepsMarkerAndMessages()
    {
        await this.store.InitializeAsync(Ct);
        var full = new List<string> { "msg:1", "msg:2" };
        full.AddRange(Enumerable.Range(1, 18).Select(i => $"ev_{i:D2}"));
        await this.StoreAsync("m1", sources: full);

        var adds = Enumerable.Range(0, 20)
            .Select(i => i == 10
                ? this.store.AddSourcesAsync("m1", ["owner-edit:2026-12-01"], 20, ["ev_"], Ct)
                : this.store.AddSourcesAsync("m1", [$"ev_n{i:D2}"], 20, ["ev_"], Ct))
            .ToArray();
        await Task.WhenAll(adds);

        var sources = (await this.store.GetMemoryAsync("m1", Ct))!.Sources;
        Assert.Equal(20, sources.Count);
        Assert.Contains("owner-edit:2026-12-01", sources);
        Assert.Contains("msg:1", sources);
        Assert.Contains("msg:2", sources);
    }

    [Fact]
    public async Task AddSourcesAsync_ManyMarkersBeyondTheCap_AllKept()
    {
        await this.store.InitializeAsync(Ct);
        await this.StoreAsync("m1", sources: ["owner-edit:2026-11-01", "owner-edit:2026-11-02", "a"]);

        await this.store.AddSourcesAsync("m1", ["b"], 2, Ct);

        Assert.Equal(["owner-edit:2026-11-01", "owner-edit:2026-11-02"], (await this.store.GetMemoryAsync("m1", Ct))!.Sources);
    }

    [Fact]
    public async Task AddSourcesAsync_SuccessiveAdditions_AllKept()
    {
        await this.store.InitializeAsync(Ct);
        await this.StoreAsync("m1", sources: []);

        foreach (var value in new[] { "x", "y", "z" })
        {
            await this.store.AddSourcesAsync("m1", [value], 20, Ct);
        }

        Assert.Equal(["x", "y", "z"], (await this.store.GetMemoryAsync("m1", Ct))!.Sources);
    }

    [Fact]
    public async Task AddSourcesAsync_UnknownMemory_ReturnsFalse()
    {
        await this.store.InitializeAsync(Ct);

        Assert.False(await this.store.AddSourcesAsync("missing", ["x"], 20, Ct));
    }

    [Fact]
    public async Task RemoveSourcesAsync_SomeValues_RemovesThemKeepingOrder()
    {
        await this.store.InitializeAsync(Ct);
        await this.StoreAsync("m1", sources: ["a", "b", "c", "d"], chunkCount: 2);

        Assert.True(await this.store.RemoveSourcesAsync("m1", ["b", "d", "zzz"], Ct));

        Assert.Equal(["a", "c"], (await this.store.GetMemoryAsync("m1", Ct))!.Sources);
        Assert.Equal(2, await this.CountChunksWithSourcesAsync("m1", "[\"a\",\"c\"]"));
    }

    [Fact]
    public async Task RemoveSourcesAsync_AllValues_LeavesEmptyList()
    {
        await this.store.InitializeAsync(Ct);
        await this.StoreAsync("m1", sources: ["a"]);

        await this.store.RemoveSourcesAsync("m1", ["a"], Ct);

        Assert.Empty((await this.store.GetMemoryAsync("m1", Ct))!.Sources);
    }

    [Fact]
    public async Task FindMemoryIdsWithAnySourceAsync_MixedMemories_ReturnsOnlyMatches()
    {
        await this.store.InitializeAsync(Ct);
        await this.StoreAsync("m1", sources: ["a", "b"], chunkCount: 2);
        await this.StoreAsync("m2", sources: ["c"]);
        await this.StoreAsync("m3", sources: []);

        var ids = await this.store.FindMemoryIdsWithAnySourceAsync(["b", "c", "zzz"], Ct);

        Assert.Equal(["m1", "m2"], ids.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task FindMemoryIdsWithAnySourceAsync_EmptySet_ReturnsNothing()
    {
        await this.store.InitializeAsync(Ct);
        await this.StoreAsync("m1", sources: ["a"]);

        Assert.Empty(await this.store.FindMemoryIdsWithAnySourceAsync([], Ct));
    }

    [Fact]
    public async Task SearchAsync_StoredSources_AreReturned()
    {
        await this.store.InitializeAsync(Ct);
        await this.StoreAsync("m1", sources: ["a"]);

        var results = await this.store.SearchAsync([1f, 0f, 0f, 0f], 5, cancellationToken: Ct);

        Assert.Equal(["a"], Assert.Single(results).Sources);
    }

    private SqliteVecMemoryStore NewStore() =>
        new(this.options, new NullContentEncryptor(), NullLogger<SqliteVecMemoryStore>.Instance);

    private Task StoreAsync(string memoryId, List<string> sources, int chunkCount = 1)
    {
        var now = DateTimeOffset.UtcNow;
        var chunks = Enumerable.Range(0, chunkCount).Select(i => new ChunkRecord
        {
            MemoryId = memoryId,
            ChunkIndex = i,
            StartOffset = i * 10,
            Length = 10,
            Title = "title",
            Sources = sources,
            CreatedAt = now,
            UpdatedAt = now,
        }).ToList();
        var vectors = Enumerable.Range(0, chunkCount).Select(_ => new[] { 1f, 0f, 0f, 0f }).ToList();
        return this.store.StoreMemoryAsync(memoryId, "some invented content", chunks, vectors, Ct);
    }

    private async Task ExecuteRawAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={this.options.Value.DatabasePath}");
        await connection.OpenAsync(Ct);
        SqliteVecExtension.Load(connection);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(Ct);
    }

    private async Task<long> CountChunksWithSourcesAsync(string memoryId, string sourcesJson)
    {
        await using var connection = new SqliteConnection($"Data Source={this.options.Value.DatabasePath};Mode=ReadOnly");
        await connection.OpenAsync(Ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM chunks WHERE MemoryId = @id AND Sources = @sources";
        cmd.Parameters.AddWithValue("@id", memoryId);
        cmd.Parameters.AddWithValue("@sources", sourcesJson);
        return (long)(await cmd.ExecuteScalarAsync(Ct))!;
    }
}
