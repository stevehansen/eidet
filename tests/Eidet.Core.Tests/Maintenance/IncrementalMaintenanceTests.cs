using Eidet.Core.Domain;
using Eidet.Core.Maintenance;
using Eidet.Core.Memory;
using Eidet.Core.Services;
using Eidet.Core.Tests.Services;

namespace Eidet.Core.Tests.Maintenance;

public class IncrementalMaintenanceTests
{
    private const string Repo = "incr-repo";

    private static MemoryEntry Live(string content, DateTime createdAt, string source = "claude-session",
        MemoryProvenance provenance = MemoryProvenance.AgentInferred) => new()
    {
        Id = MemoryIdGenerator.Generate(Repo, MemoryType.Insight, content, createdAt),
        RepoId = Repo,
        Type = MemoryType.Insight,
        Content = content,
        Source = source,
        Provenance = provenance,
        CreatedAt = createdAt,
        Validity = new Validity { ValidFrom = createdAt },
        IsLatest = true,
        Importance = 0.6f,
    };

    private static MaintenanceOrchestrator OrchestratorFor(CountingProbeStore store) =>
        new(store, new MemoryService(store));

    [Fact]
    public async Task FirstIncrementalRun_RunsVectorStages_AndStampsWatermark()
    {
        var store = new CountingProbeStore();
        await store.StoreAsync(Live("initial settled memory", DateTime.UtcNow.AddDays(-2)));
        var orch = OrchestratorFor(store);

        Assert.Null(await store.GetLastMaintainedAtAsync(Repo));

        var report = await orch.RunAsync(new MaintenanceRequest { RepoId = Repo, Incremental = true });

        Assert.Contains(report.Stages, s => s.Name == nameof(MaintenanceStep.DedupSweep));
        Assert.Contains(report.Stages, s => s.Name == nameof(MaintenanceStep.ForgetIntegrity));
        Assert.NotNull(await store.GetLastMaintainedAtAsync(Repo));
    }

    [Fact]
    public async Task SecondIncrementalRun_WhenUnchanged_SkipsVectorStages()
    {
        var store = new CountingProbeStore();
        await store.StoreAsync(Live("settled fact one", DateTime.UtcNow.AddDays(-2)));
        await store.StoreAsync(Live("settled fact two", DateTime.UtcNow.AddDays(-2)));
        var orch = OrchestratorFor(store);

        await orch.RunAsync(new MaintenanceRequest { RepoId = Repo, Incremental = true });
        store.ResetCounts();

        var second = await orch.RunAsync(new MaintenanceRequest { RepoId = Repo, Incremental = true });

        Assert.DoesNotContain(second.Stages, s => s.Name == nameof(MaintenanceStep.DedupSweep));
        Assert.DoesNotContain(second.Stages, s => s.Name == nameof(MaintenanceStep.ForgetIntegrity));
        Assert.Equal(0, store.NearDuplicateCalls);
        Assert.Equal(0, store.GetInvalidatedCalls);
    }

    [Fact]
    public async Task NewMemoryAfterWatermark_ReRunsVectorStages()
    {
        var store = new CountingProbeStore();
        await store.StoreAsync(Live("older settled fact", DateTime.UtcNow.AddDays(-2)));
        var orch = OrchestratorFor(store);

        await orch.RunAsync(new MaintenanceRequest { RepoId = Repo, Incremental = true });
        await Task.Delay(10);
        await store.StoreAsync(Live("brand new fact", DateTime.UtcNow));

        var next = await orch.RunAsync(new MaintenanceRequest { RepoId = Repo, Incremental = true });

        Assert.Contains(next.Stages, s => s.Name == nameof(MaintenanceStep.DedupSweep));
        Assert.Contains(next.Stages, s => s.Name == nameof(MaintenanceStep.ForgetIntegrity));
    }

    [Fact]
    public async Task ForgetAfterWatermark_ReRunsVectorStages()
    {
        var store = new CountingProbeStore();
        var entry = Live("fact that will be forgotten", DateTime.UtcNow.AddDays(-2));
        await store.StoreAsync(entry);
        var orch = OrchestratorFor(store);

        await orch.RunAsync(new MaintenanceRequest { RepoId = Repo, Incremental = true });
        await Task.Delay(10);
        await store.ForgetAsync(entry.Id);

        var next = await orch.RunAsync(new MaintenanceRequest { RepoId = Repo, Incremental = true });

        Assert.Contains(next.Stages, s => s.Name == nameof(MaintenanceStep.DedupSweep));
        Assert.Contains(next.Stages, s => s.Name == nameof(MaintenanceStep.ForgetIntegrity));
    }

    [Fact]
    public async Task ManualRun_AlwaysRunsVectorStages_EvenWhenUnchanged()
    {
        var store = new CountingProbeStore();
        await store.StoreAsync(Live("settled fact", DateTime.UtcNow.AddDays(-2)));
        var orch = OrchestratorFor(store);

        await orch.RunAsync(new MaintenanceRequest { RepoId = Repo, Incremental = true });

        var manual = await orch.RunAsync(new MaintenanceRequest { RepoId = Repo, Incremental = false });

        Assert.Contains(manual.Stages, s => s.Name == nameof(MaintenanceStep.DedupSweep));
        Assert.Contains(manual.Stages, s => s.Name == nameof(MaintenanceStep.ForgetIntegrity));
    }

    [Fact]
    public async Task EarlierMutatingStageInSamePass_PreventsSkippingVectorStages()
    {
        var store = new CountingProbeStore();
        var expired = Live("memory past its forget-after timestamp", DateTime.UtcNow.AddDays(-10));
        expired.ForgetAfter = DateTime.UtcNow.AddHours(-1);
        await store.StoreAsync(expired);
        var orch = OrchestratorFor(store);

        // Pretend the repo was already clean before this pass.
        await store.SetLastMaintainedAtAsync(Repo, DateTime.UtcNow.AddHours(-2));

        var report = await orch.RunAsync(new MaintenanceRequest { RepoId = Repo, Incremental = true });

        Assert.True(report.AffectedBy(MaintenanceStep.TtlExpiry) > 0);
        Assert.Contains(report.Stages, s => s.Name == nameof(MaintenanceStep.DedupSweep));
        Assert.Contains(report.Stages, s => s.Name == nameof(MaintenanceStep.ForgetIntegrity));
    }

    [Fact]
    public async Task ForgetIntegrityRepair_DoesNotStampWatermark()
    {
        var store = new CountingProbeStore();
        await store.StoreAsync(Live("needs provenance repair", DateTime.UtcNow.AddDays(-2),
            source: "intake", provenance: MemoryProvenance.Unknown));
        var orch = OrchestratorFor(store);

        var report = await orch.RunAsync(new MaintenanceRequest { RepoId = Repo, Incremental = true });

        Assert.True(report.AffectedBy(MaintenanceStep.ForgetIntegrity) > 0);
        Assert.Null(await store.GetLastMaintainedAtAsync(Repo));
    }

    [Fact]
    public async Task FailingStage_DoesNotStampWatermark()
    {
        var store = new CountingProbeStore();
        await store.StoreAsync(Live("fact", DateTime.UtcNow.AddDays(-2)));
        var orch = new MaintenanceOrchestrator(
            store,
            new MemoryService(store),
            stages: [new FailingStage("Boom")]);

        var report = await orch.RunAsync(new MaintenanceRequest { RepoId = Repo, Incremental = true });

        Assert.NotEmpty(report.Failures);
        Assert.Null(await store.GetLastMaintainedAtAsync(Repo));
    }

    private sealed class FailingStage(string name) : IMaintenanceStage
    {
        public string Name => name;
        public Task<StageOutcome> ExecuteAsync(MaintenanceContext ctx, CancellationToken ct) =>
            throw new InvalidOperationException("stage failure");
    }

    private sealed class CountingProbeStore : InMemoryEidetStore
    {
        public int NearDuplicateCalls { get; private set; }
        public int GetInvalidatedCalls { get; private set; }

        public void ResetCounts()
        {
            NearDuplicateCalls = 0;
            GetInvalidatedCalls = 0;
        }

        public override Task<IReadOnlyList<MemoryEntry>> FindNearDuplicatesAsync(
            string repoId, MemoryEntry entry, float minSimilarity, int max, CancellationToken ct = default)
        {
            NearDuplicateCalls++;
            return Task.FromResult<IReadOnlyList<MemoryEntry>>([]);
        }

        public override Task<IReadOnlyList<MemoryEntry>> GetInvalidatedAsync(
            string repoId, int max, CancellationToken ct = default)
        {
            GetInvalidatedCalls++;
            return base.GetInvalidatedAsync(repoId, max, ct);
        }
    }
}
