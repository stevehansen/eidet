using Eidet.Core.Configuration;
using Eidet.Core.Domain;
using Eidet.Core.Enrichment;
using Eidet.Core.Integrity;
using Eidet.Core.Maintenance.Stages;
using Eidet.Core.Services;
using Eidet.Core.Storage;

namespace Eidet.Core.Maintenance;

public sealed class MaintenanceOrchestrator : IMaintenanceRunner
{
    private readonly IEidetStore _store;
    private readonly MemoryService _memory;
    private readonly EnrichmentService _enrichment;
    private readonly ConsolidationEngine _consolidation;
    private readonly ReflectionEngine _reflection;
    private readonly IReadOnlyList<IMaintenanceStage> _stages;
    private DriftReviewConfig _drift;
    private readonly BudgetConfig _budget;
    private readonly DeprecateConfig _deprecate;

    public MaintenanceOrchestrator(
        IEidetStore store,
        MemoryService memory,
        EnrichmentService? enrichment = null,
        ConsolidationEngine? consolidation = null,
        IReadOnlyList<IMaintenanceStage>? stages = null,
        DriftReviewConfig? drift = null,
        ReflectionEngine? reflection = null,
        ReflectionConfig? reflectionConfig = null,
        BudgetConfig? budget = null,
        DeprecateConfig? deprecate = null)
    {
        _store = store;
        _memory = memory;
        _enrichment = enrichment ?? EnrichmentService.CreateNull();
        // The default consolidation engine shares this orchestrator's MemoryService so recall and
        // consolidation writes hit one cache.
        _consolidation = consolidation ?? new ConsolidationEngine(store, _enrichment, _memory);
        // The default reflection engine shares this MemoryService (same cache-coherence reason) but has
        // NO loose-end store — the service passes a fully-wired engine so the loose-end residue arm works.
        // `reflectionConfig` only seeds this default engine; when a `reflection` engine is supplied it
        // already carries its own config, which is the single source the stage reads (see ReflectionStage).
        _reflection = reflection ?? new ReflectionEngine(store, _enrichment, _memory, config: reflectionConfig);
        _stages = stages ?? DefaultStages();
        _drift = drift ?? new();
        _budget = budget ?? new();
        _deprecate = deprecate ?? new();
    }

    /// <summary>
    /// Applies reloaded enrichment settings to the next pass. The pipeline captured its
    /// <see cref="DriftReviewConfig"/> and the <see cref="ReflectionEngine"/> its
    /// <see cref="ReflectionConfig"/> at construction, so without this a live config reload changed
    /// what the banner and <c>/api/status</c> reported but not what ran at night. A pass already
    /// in flight finishes on the values it started with.
    /// </summary>
    public void Reconfigure(DriftReviewConfig drift, ReflectionConfig reflection)
    {
        _drift = drift;
        _reflection.Reconfigure(reflection);
    }

    private static readonly HashSet<string> CorpusMutatingStages = new(StringComparer.Ordinal)
    {
        nameof(MaintenanceStep.TtlExpiry),
        nameof(MaintenanceStep.ObservationRetention),
        nameof(MaintenanceStep.CorpusRepair),
        nameof(MaintenanceStep.DedupSweep),
        nameof(MaintenanceStep.Deprecate),
        nameof(MaintenanceStep.BudgetEviction),
        nameof(MaintenanceStep.OrphanCleanup),
        nameof(MaintenanceStep.Consolidation),
        nameof(MaintenanceStep.Reflection),
    };

    private static readonly HashSet<string> IncrementalSkippableStages = new(StringComparer.Ordinal)
    {
        nameof(MaintenanceStep.DedupSweep),
        nameof(MaintenanceStep.ForgetIntegrity),
    };

    public static IReadOnlyList<IMaintenanceStage> DefaultStages() =>
    [
        new TtlExpiryStage(),
        new ObservationRetentionStage(),
        // Before dedup: folding exact duplicates shrinks the set the similarity passes weigh, and
        // re-baselining seed importance first keeps a stale score from picking the survivor.
        new CorpusRepairStage(),
        new DedupSweepStage(),
        new ImportanceDecayStage(),
        new RoiDecayStage(),
        // Retention stages run after Importance is final (decay + ROI). Deprecate first — targeted
        // stale-procedure retirement — then BudgetEviction caps whatever survives.
        new DeprecateStage(),
        new BudgetEvictionStage(),
        new OrphanCleanupStage(),
        new EnrichmentCleanupStage(),
        new HeuristicEnrichmentBackfillStage(),
        new OllamaEnrichmentStage(),
        new DriftReviewStage(),
        new ConsolidationStage(),
        new ReflectionStage(),
        // Runs last: audits the final post-maintenance state (after TTL expiry / dedup / consolidation
        // have created their own supersessions and forgets this run).
        new ForgetIntegrityStage(),
    ];

    public Task<MaintenanceReport> RunAsync(string repoPathOrId, CancellationToken ct = default) =>
        RunAsync(new MaintenanceRequest { RepoId = RepoIdNormalizer.Normalize(repoPathOrId) }, ct);

    public Task<MaintenanceReport> RunAsync(MaintenanceRequest request, CancellationToken ct = default) =>
        // One bulk scope per run: every direct-writing stage and both dual-use engines write
        // through `write`, so the touched scopes are invalidated exactly once in the finally.
        _memory.RunBulkAsync(async write =>
        {
            // Normalize here too (idempotent): the string overload already does, but a direct
            // MaintenanceRequest caller might pass a raw path — un-normalized it misses the corpus.
            var repoId = RepoIdNormalizer.Normalize(request.RepoId);
            var passStartedAt = DateTime.UtcNow;
            // One object per memory for the whole pass. Stages read overlapping pages and write whole
            // documents, so without this a late stage's write reverts an early stage's field edit —
            // see SharedEntryStore for the failure this removes.
            var shared = new SharedEntryStore(_store);
            var dedup = new DedupEngine(shared, _memory, _enrichment);
            var report = new MaintenanceReport { RepoId = repoId };

            // Built once per run: every field is run-constant, and stages share one Now and one
            // Items scratch dictionary (the documented stage-to-stage contract).
            var ctx = new MaintenanceContext
            {
                Store = shared,
                Write = write,
                Enrichment = _enrichment,
                Consolidation = _consolidation,
                Reflection = _reflection,
                Dedup = dedup,
                // Deliberately the RAW store: the auditor's question is whether the persisted state
                // hides what it should, so it must not read this pass's in-flight instances.
                Auditor = new IntegrityAuditor(_memory, _store),
                RepoId = repoId,
                // Single derivation site: null ⇒ derive so the CLI path can't decay an inactive repo.
                IsRepoActive = request.IsRepoActive ?? _memory.IsRepoActive(repoId),
                ObservationRetentionDays = request.ObservationRetentionDays,
                Drift = _drift,
                Budget = _budget,
                Deprecate = _deprecate,
            };

            // Map the requested enum sets to stage names once. Comparing by name (never parsing
            // stage.Name) keeps selection total: a stage whose name has no MaintenanceStep member
            // simply never matches an Only filter, rather than throwing and aborting the run.
            var onlyNames = request.OnlyStages is { Count: > 0 } only
                ? only.Select(s => s.ToString()).ToHashSet(StringComparer.Ordinal) : null;
            var skipNames = request.SkipStages is { Count: > 0 } skip
                ? skip.Select(s => s.ToString()).ToHashSet(StringComparer.Ordinal) : null;

            var corpusUnchanged = false;
            if (request.Incremental && _store is not null && onlyNames is null)
            {
                var lastMaintainedAt = await _store.GetLastMaintainedAtAsync(repoId, ct);
                if (lastMaintainedAt is { } watermark)
                {
                    var latestChange = await _store.GetLatestCorpusChangeAtAsync(repoId, ct);
                    corpusUnchanged = latestChange is null || latestChange <= watermark;
                }
            }

            var mutatedThisPass = false;
            var skippedVectorStage = false;

            foreach (var stage in _stages)
            {
                if (ct.IsCancellationRequested) break;

                if (onlyNames is not null && !onlyNames.Contains(stage.Name)) continue;
                if (skipNames is not null && skipNames.Contains(stage.Name)) continue;

                if (request.Incremental && corpusUnchanged && !mutatedThisPass && onlyNames is null
                    && IncrementalSkippableStages.Contains(stage.Name))
                {
                    skippedVectorStage = true;
                    continue;
                }

                try
                {
                    var outcome = await stage.ExecuteAsync(ctx, ct);
                    report.Stages.Add(outcome);
                    if (outcome.Succeeded && outcome.Affected > 0 && CorpusMutatingStages.Contains(stage.Name))
                        mutatedThisPass = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    report.Stages.Add(new StageOutcome(stage.Name, 0, ex.Message));
                }
            }

            if (_store is not null
                && !ct.IsCancellationRequested
                && onlyNames is null
                && skipNames is null
                && !skippedVectorStage
                && !report.Failures.Any()
                && report.AffectedBy(MaintenanceStep.ForgetIntegrity) == 0)
            {
                await _store.SetLastMaintainedAtAsync(repoId, passStartedAt, ct);
            }

            report.CompletedAt = DateTime.UtcNow;
            return report;
        }, new BulkOptions { OperationName = "maintenance" }, ct);
}
