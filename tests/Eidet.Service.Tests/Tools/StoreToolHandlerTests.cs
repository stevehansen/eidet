using System.Text.Json;
using Eidet.Core.Domain;
using Eidet.Core.Services;
using Eidet.Core.Storage;
using Eidet.Service.Tools;
using Eidet.Service.Tools.Handlers;

namespace Eidet.Service.Tests.Tools;

public class StoreToolHandlerTests
{
    [Fact]
    public async Task Store_ValidContent_ReturnsOkWithId()
    {
        var handler = NewHandler(out _);

        var result = await Invoke(handler, new
        {
            content = "The auth module uses JWT RS256 with a 10-minute access-token TTL",
            type = "observation",
            tags = new[] { "auth" },
            importance = 0.7,
        });

        Assert.Equal(ToolStatus.Ok, result.Status);
        Assert.Equal(1, result.ResultCount);
        Assert.Contains("Stored:", result.HumanSummary);
        Assert.NotNull(result.Payload);
    }

    [Fact]
    public async Task Store_MissingContent_ThrowsMissingArgument()
    {
        var handler = NewHandler(out _);

        await Assert.ThrowsAsync<MissingToolArgumentException>(async () =>
            await Invoke(handler, new { type = "observation" }));
    }

    [Fact]
    public async Task Store_InvalidType_ReturnsBadRequest()
    {
        var handler = NewHandler(out _);

        var result = await Invoke(handler, new
        {
            content = "Some sufficiently detailed content for the gates to accept here",
            type = "not-a-real-type",
        });

        Assert.Equal(ToolStatus.BadRequest, result.Status);
        Assert.Contains("Invalid type", result.HumanSummary);
    }

    [Fact]
    public async Task Store_PendingWithSignature_StoresBothAndSaysSo()
    {
        var handler = NewHandler(out var store);

        var result = await Invoke(handler, new
        {
            content = "A forwarded mail claims the staging host moves next week",
            type = "observation",
            pending = true,
            signature = new { algorithm = "ml-dsa-65", key_id = "writer-7", value = "AAEC", form = "f", sources = new[] { "mail" } },
        });

        Assert.Equal(ToolStatus.Ok, result.Status);
        Assert.Contains("pending", result.HumanSummary);
        var entry = store.Entries.Single();
        Assert.True(entry.Pending);
        Assert.NotNull(entry.ForgetAfter);
        Assert.Equal("writer-7", entry.Signature!.KeyId);
        Assert.Equal(["mail"], entry.Signature.Sources);
    }

    [Fact]
    public async Task Store_HalfFilledSignature_IsRejected()
    {
        var handler = NewHandler(out _);

        var result = await Invoke(handler, new
        {
            content = "Some memory with a signature that is missing its key id",
            type = "insight",
            signature = new { algorithm = "ml-dsa-65", value = "AAEC", form = "f" },
        });

        Assert.Equal(ToolStatus.Rejected, result.Status);
    }

    [Fact]
    public async Task Store_DuplicateContent_ReturnsConflictWithDuplicateId()
    {
        var handler = NewHandler(out var store);
        var content = "Redis is the caching layer with a five minute TTL on session keys";

        // First store: succeeds
        var first = await Invoke(handler, new { content, type = "insight" });
        Assert.Equal(ToolStatus.Ok, first.Status);

        // Make the next FindDuplicate return the first entry
        store.NextDuplicate = store.Entries.Single();

        var second = await Invoke(handler, new { content, type = "insight" });
        Assert.Equal(ToolStatus.Conflict, second.Status);
        Assert.NotNull(second.DuplicateId);
        Assert.Contains("Near-duplicate", second.HumanSummary);
    }

    [Fact]
    public async Task Store_SecretContent_ReturnsRejected()
    {
        var handler = NewHandler(out _);

        var result = await Invoke(handler, new
        {
            content = "AWS key is AKIAIOSFODNN7EXAMPLE — please do not check in",
            type = "observation",
        });

        Assert.Equal(ToolStatus.Rejected, result.Status);
        Assert.Contains("Blocked", result.HumanSummary, StringComparison.OrdinalIgnoreCase);
    }

    // ─── Valence: one-line `negative` sugar ─────────────

    [Fact]
    public async Task Store_NegativeTrue_NoType_StoresRefutingHeuristicWithDeadEndTag()
    {
        var handler = NewHandler(out var store);

        var result = await Invoke(handler, new
        {
            content = "Tried Npgsql connection pooling under load — it deadlocks, so do not enable it here",
            negative = true,
        });

        Assert.Equal(ToolStatus.Ok, result.Status);
        var entry = Assert.Single(store.Entries);
        Assert.Equal(Valence.Refuting, entry.Valence);
        Assert.Equal(MemoryType.Heuristic, entry.Type);   // no type + non-neutral valence ⇒ near-immortal heuristic
        Assert.Equal(0.7f, entry.Importance, precision: 5);
        Assert.Contains("dead-end", entry.Tags, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Store_ExplicitValence_OverridesNegative()
    {
        var handler = NewHandler(out var store);

        var result = await Invoke(handler, new
        {
            content = "Postgres advisory locks work but serialize the entire worker pool — use sparingly",
            negative = true,
            valence = "cautionary",
        });

        Assert.Equal(ToolStatus.Ok, result.Status);
        var entry = Assert.Single(store.Entries);
        // Explicit valence wins over the negative shorthand.
        Assert.Equal(Valence.Cautionary, entry.Valence);
        Assert.Equal(MemoryType.Heuristic, entry.Type);
    }

    [Fact]
    public async Task Store_ExplicitRefuting_NoNegative_GetsSameDeadEndConveniencesAsSugar()
    {
        var handler = NewHandler(out var store);

        // Full parity: recording a dead-end via explicit valence (no `negative`) must be as
        // discoverable and long-lived as the negative:true one-liner — same tag, same importance.
        var result = await Invoke(handler, new
        {
            content = "Tried a global static HttpClient for Ollama calls — socket exhaustion under burst, do not reuse it",
            valence = "refuting",
        });

        Assert.Equal(ToolStatus.Ok, result.Status);
        var entry = Assert.Single(store.Entries);
        Assert.Equal(Valence.Refuting, entry.Valence);
        Assert.Equal(MemoryType.Heuristic, entry.Type);
        Assert.Equal(0.7f, entry.Importance, precision: 5);
        Assert.Contains("dead-end", entry.Tags, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Store_ConflictingHighTrustIncumbent_ReportsQuarantined()
    {
        var handler = NewHandler(out var store);
        store.NearDuplicates.Add(new MemoryEntry
        {
            Id = "memories/test-repo/insight/incumbent1",
            RepoId = "test-repo",
            Type = MemoryType.Insight,
            Valence = Valence.Affirming,
            Provenance = MemoryProvenance.UserStated,
            Content = "Npgsql connection pooling is stable under load and should stay enabled",
        });

        var result = await Invoke(handler, new
        {
            content = "Npgsql connection pooling deadlocks under load — do not enable it here",
            valence = "refuting",
        });

        Assert.Equal(ToolStatus.Ok, result.Status);
        Assert.Contains("quarantined", result.HumanSummary, StringComparison.OrdinalIgnoreCase);
        var payload = JsonSerializer.SerializeToElement(result.Payload);
        Assert.True(payload.GetProperty("quarantined").GetBoolean());
    }

    [Fact]
    public async Task Store_NoConflict_PayloadReportsNotQuarantined()
    {
        var handler = NewHandler(out _);

        var result = await Invoke(handler, new
        {
            content = "The auth module uses JWT RS256 with a 10-minute access-token TTL",
            type = "observation",
        });

        Assert.Equal(ToolStatus.Ok, result.Status);
        var payload = JsonSerializer.SerializeToElement(result.Payload);
        Assert.False(payload.GetProperty("quarantined").GetBoolean());
    }

    [Fact]
    public async Task Store_NoType_NoNegative_NoValence_ReturnsBadRequestTypeRequired()
    {
        var handler = NewHandler(out _);

        var result = await Invoke(handler, new
        {
            content = "Some sufficiently detailed content with no type and no valence set at all",
        });

        Assert.Equal(ToolStatus.BadRequest, result.Status);
        Assert.Contains("type is required", result.HumanSummary);
    }

    // ─── Functional stage (#38) ───────────────────────────────────────

    [Fact]
    public async Task Store_Stage_ThreadsToEntry()
    {
        var handler = NewHandler(out var store);

        var result = await Invoke(handler, new
        {
            content = "Run the failing test in isolation before touching the fix path",
            type = "procedure",
            stage = "test",
        });

        Assert.Equal(ToolStatus.Ok, result.Status);
        Assert.Equal(FunctionalStage.Test, Assert.Single(store.Entries).Stage);
    }

    [Fact]
    public async Task Store_NoStage_DefaultsToNone()
    {
        var handler = NewHandler(out var store);

        var result = await Invoke(handler, new
        {
            content = "The auth module uses JWT RS256 with a 10-minute access-token TTL",
            type = "insight",
        });

        Assert.Equal(ToolStatus.Ok, result.Status);
        Assert.Equal(FunctionalStage.None, Assert.Single(store.Entries).Stage);
    }

    private static StoreToolHandler NewHandler(out CapturingStore store)
    {
        store = new CapturingStore();
        var svc = new MemoryService(store);
        return new StoreToolHandler(svc);
    }

    private static Task<ToolResult> Invoke(StoreToolHandler handler, object args) =>
        handler.ExecuteAsync(new ToolRequest(
            "eidet_store",
            "test-repo",
            JsonSerializer.SerializeToElement(args),
            "test",
            CancellationToken.None));

    private sealed class CapturingStore : IEidetStore
    {
        public List<MemoryEntry> Entries { get; } = [];
        public MemoryEntry? NextDuplicate { get; set; }
        public List<MemoryEntry> NearDuplicates { get; } = [];

        public Task<IReadOnlyList<MemoryEntry>> FindNearDuplicatesAsync(
            string repoId, MemoryEntry entry, float minSimilarity, int max, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MemoryEntry>>(NearDuplicates);

        public Task<bool> TestConnectionAsync(CancellationToken ct = default) => Task.FromResult(true);

        public Task<MemoryEntry?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Entries.FirstOrDefault(e => e.Id == id));

        public Task<string> StoreAsync(MemoryEntry entry, CancellationToken ct = default)
        {
            Entries.Add(entry);
            return Task.FromResult(entry.Id);
        }

        public Task UpdateAsync(MemoryEntry entry, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> ForgetAsync(string id, CancellationToken ct = default) => Task.FromResult(false);

        public Task<List<MemoryEntry>> FullTextSearchAsync(IReadOnlyList<string> repoIds, MemoryQuery query, CancellationToken ct = default) =>
            Task.FromResult(new List<MemoryEntry>());
        public Task<List<MemoryEntry>> VectorSearchAsync(IReadOnlyList<string> repoIds, MemoryQuery query, CancellationToken ct = default) =>
            Task.FromResult(new List<MemoryEntry>());

        public Task<MemoryEntry?> FindDuplicateAsync(string repoId, string content, float threshold, CancellationToken ct = default)
        {
            var dup = NextDuplicate;
            NextDuplicate = null;
            return Task.FromResult(dup);
        }

        public Task<Dictionary<MemoryType, int>> GetCountsByTypeAsync(string repoId, CancellationToken ct = default) =>
            Task.FromResult(new Dictionary<MemoryType, int>());
        public Task<List<MemoryEntry>> GetTopScoredAsync(string repoId, MemoryType[] types, int limit, CancellationToken ct = default) =>
            Task.FromResult(new List<MemoryEntry>());
        public Task<DatabaseInfo?> GetDatabaseInfoAsync(CancellationToken ct = default) => Task.FromResult<DatabaseInfo?>(null);
        public Task EnsureIndexesAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<List<string>> GetDistinctRepoIdsAsync(CancellationToken ct = default) => Task.FromResult(new List<string>());
        public Task<List<MemoryEntry>> BrowseAsync(string repoId, int skip, int take, MemoryType? type = null, CancellationToken ct = default) =>
            Task.FromResult(new List<MemoryEntry>());
        public Task<string> StoreMountedLayerAsync(MemoryLayer layer, CancellationToken ct = default) => Task.FromResult("");
        public Task<bool> UnmountLayerAsync(string layerId, CancellationToken ct = default) => Task.FromResult(false);
        public Task<List<MemoryLayer>> GetMountedLayersAsync(string repoId, CancellationToken ct = default) =>
            Task.FromResult(new List<MemoryLayer>());
        public Task<MemoryLayer?> GetLayerAsync(string layerId, CancellationToken ct = default) =>
            Task.FromResult<MemoryLayer?>(null);
        public Task<List<MemoryEntry>> GetByLayerIdAsync(string layerId, CancellationToken ct = default) =>
            Task.FromResult(new List<MemoryEntry>());
        public Task<bool> HardDeleteAsync(string id, CancellationToken ct = default) => Task.FromResult(false);
    }
}
