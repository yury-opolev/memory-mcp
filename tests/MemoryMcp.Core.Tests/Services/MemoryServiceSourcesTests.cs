using MemoryMcp.Core.Configuration;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;
using MemoryMcp.Core.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace MemoryMcp.Core.Tests.Services;

/// <summary>Ingest/update carry opaque sources; a content update without sources keeps them.</summary>
public sealed class MemoryServiceSourcesTests
{
    private readonly IChunkingService chunking = Substitute.For<IChunkingService>();
    private readonly IEmbeddingService embedding = Substitute.For<IEmbeddingService>();
    private readonly IMemoryStore store = Substitute.For<IMemoryStore>();
    private readonly MemoryService service;

    public MemoryServiceSourcesTests()
    {
        var monitor = Substitute.For<IOptionsMonitor<MemoryMcpOptions>>();
        monitor.CurrentValue.Returns(new MemoryMcpOptions { DuplicateThreshold = 0 });
        this.service = new MemoryService(this.chunking, this.embedding, this.store, monitor, NullLogger<MemoryService>.Instance);
        this.chunking.Chunk(Arg.Any<string>()).Returns(call => [new ChunkInfo { ChunkIndex = 0, Text = call.Arg<string>(), Length = 1 }]);
        this.embedding.EmbedBatchAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>()).Returns([new float[4]]);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IngestAsync_WithSources_StoresThemOnEveryChunk()
    {
        var result = await this.service.IngestAsync("invented fact", "t", null, force: true, ["ref-1", "ref-2"], Ct);

        Assert.True(result.Success);
        await this.store.Received(1).StoreMemoryAsync(
            result.MemoryId!,
            "invented fact",
            Arg.Is<List<ChunkRecord>>(chunks => chunks.All(c => c.Sources.SequenceEqual(new[] { "ref-1", "ref-2" }))),
            Arg.Any<List<float[]>>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task IngestAsync_WithoutSources_StoresEmptyList()
    {
        var result = await this.service.IngestAsync("invented fact", force: true, cancellationToken: Ct);

        await this.store.Received(1).StoreMemoryAsync(
            result.MemoryId!, Arg.Any<string>(), Arg.Is<List<ChunkRecord>>(chunks => chunks[0].Sources.Count == 0), Arg.Any<List<float[]>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateAsync_ContentWithoutSources_KeepsExisting()
    {
        this.GivenExisting("m1", ["kept"]);

        await this.service.UpdateAsync("m1", content: "new invented content", cancellationToken: Ct);

        await this.store.Received(1).StoreMemoryAsync(
            "m1", "new invented content", Arg.Is<List<ChunkRecord>>(chunks => chunks[0].Sources.SequenceEqual(new[] { "kept" })), Arg.Any<List<float[]>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateAsync_ContentWithSources_ReplacesThem()
    {
        this.GivenExisting("m1", ["old"]);

        await this.service.UpdateAsync("m1", "new invented content", null, null, ["new"], Ct);

        await this.store.Received(1).StoreMemoryAsync(
            "m1", "new invented content", Arg.Is<List<ChunkRecord>>(chunks => chunks[0].Sources.SequenceEqual(new[] { "new" })), Arg.Any<List<float[]>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateAsync_SourcesOnly_ReplacesWithoutReembeddingOrTouchingMetadata()
    {
        this.GivenExisting("m1", ["old"]);

        await this.service.UpdateAsync("m1", null, null, null, ["a", "b"], Ct);

        await this.store.Received(1).SetSourcesAsync("m1", Arg.Is<IReadOnlyList<string>>(s => s.SequenceEqual(new[] { "a", "b" })), Arg.Any<CancellationToken>());
        await this.store.DidNotReceiveWithAnyArgs().UpdateMetadataAsync(default!, default, default, default, Ct);
        await this.embedding.DidNotReceiveWithAnyArgs().EmbedBatchAsync(default!, Ct);
    }

    [Fact]
    public async Task UpdateAsync_TitleOnly_LeavesSourcesAlone()
    {
        this.GivenExisting("m1", ["old"]);

        await this.service.UpdateAsync("m1", title: "new title", cancellationToken: Ct);

        await this.store.DidNotReceiveWithAnyArgs().SetSourcesAsync(default!, default!, Ct);
        await this.store.Received(1).UpdateMetadataAsync("m1", "new title", null, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AddSourcesAsync_Values_DelegatesAtomicUnionToStore()
    {
        this.store.AddSourcesAsync("m1", Arg.Any<IReadOnlyCollection<string>>(), 20, Arg.Any<IReadOnlyCollection<string>?>(), Arg.Any<CancellationToken>()).Returns(true);

        Assert.True(await this.service.AddSourcesAsync("m1", ["a"], 20, Ct));

        await this.store.Received(1).AddSourcesAsync("m1", Arg.Is<IReadOnlyCollection<string>>(s => s.Single() == "a"), 20, Arg.Any<IReadOnlyCollection<string>?>(), Arg.Any<CancellationToken>());
        await this.store.DidNotReceiveWithAnyArgs().SetSourcesAsync(default!, default!, Ct);
    }
    [Fact]
    public async Task AddSourcesAsync_EvictFirstPrefixes_PassedToStore()
    {
        this.store.AddSourcesAsync("m1", Arg.Any<IReadOnlyCollection<string>>(), 20, Arg.Any<IReadOnlyCollection<string>?>(), Arg.Any<CancellationToken>()).Returns(true);

        await this.service.AddSourcesAsync("m1", ["a"], 20, ["ev_"], Ct);

        await this.store.Received(1).AddSourcesAsync("m1", Arg.Any<IReadOnlyCollection<string>>(), 20, Arg.Is<IReadOnlyCollection<string>?>(p => p != null && p.Single() == "ev_"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RemoveSourcesAsync_Values_DelegatesToStore()
    {
        this.store.RemoveSourcesAsync("m1", Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(true);

        Assert.True(await this.service.RemoveSourcesAsync("m1", ["a"], Ct));
    }

    [Fact]
    public async Task FindWithAnySourceAsync_DelegatesToStore()
    {
        this.store.FindMemoryIdsWithAnySourceAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(["m1"]);

        var ids = await this.service.FindWithAnySourceAsync(["ref-1"], Ct);

        Assert.Equal(["m1"], ids);
    }

    private void GivenExisting(string memoryId, List<string> sources)
    {
        this.store.ExistsAsync(memoryId, Arg.Any<CancellationToken>()).Returns(true);
        this.store.GetMemoryAsync(memoryId, Arg.Any<CancellationToken>())
            .Returns(new MemoryResult { MemoryId = memoryId, Content = "old invented content", Sources = sources });
    }
}
