using System.Diagnostics;
using Eidet.Core.Configuration;
using Eidet.Core.Domain;
using Eidet.Core.Maintenance;
using Eidet.Core.Storage;
using Eidet.Core.Update;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;

namespace Eidet.Core.Services;

/// <summary>
/// Persisted task scheduler backed by RavenDB documents with the Refresh feature.
/// Replaces the in-memory MaintenanceScheduler with state that survives restarts.
///
/// How it works:
/// 1. On startup, ensures ScheduledTask documents exist for each task type
/// 2. Sets @refresh metadata to NextRunAt — RavenDB removes @refresh at the scheduled time
/// 3. A polling loop detects tasks whose NextRunAt has passed and executes them
/// 4. After execution, sets the next @refresh and updates the document
///
/// The Refresh feature acts as a persistent alarm clock: it modifies the document at
/// the scheduled time (removing @refresh), which survives service restarts. On startup,
/// the service checks for any overdue tasks and runs them immediately.
/// </summary>
public sealed class ScheduledTaskService : IDisposable
{
    private readonly IDocumentStore _documentStore;
    private readonly IEidetStore _eidetStore;
    private readonly IMaintenanceRunner _maintenance;
    private readonly ConsolidationEngine _consolidation;
    private readonly MaintenanceConfig _config;
    private readonly UpdateConfig _update;
    private readonly UpdateChecker _updateChecker;
    private readonly IUpdateInstaller? _updateInstaller;
    private CancellationTokenSource? _cts;
    private Task? _pollingTask;

    /// <summary>Polling interval to check for due tasks. Short since Refresh does the heavy lifting.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

    /// <summary>Initial delay before first poll to let the service and machine settle after boot.</summary>
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(3);

    public ScheduledTaskService(
        IDocumentStore documentStore,
        IEidetStore eidetStore,
        IMaintenanceRunner maintenance,
        ConsolidationEngine consolidation,
        MaintenanceConfig config,
        UpdateConfig? update = null,
        IUpdateInstaller? updateInstaller = null,
        UpdateChecker? updateChecker = null)
    {
        _documentStore = documentStore;
        _eidetStore = eidetStore;
        _maintenance = maintenance;
        _consolidation = consolidation;
        _config = config;
        _update = update ?? new UpdateConfig();
        _updateInstaller = updateInstaller;
        _updateChecker = updateChecker ?? new UpdateChecker();
    }

    /// <summary>
    /// Ensures task documents exist and starts the background polling loop.
    /// </summary>
    public async Task StartAsync(CancellationToken ct)
    {
        await EnsureTaskDocumentsAsync(ct);
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _pollingTask = Task.Run(() => PollLoopAsync(_cts.Token), _cts.Token);
    }

    /// <summary>
    /// Returns the current state of all scheduled tasks.
    /// </summary>
    public async Task<List<ScheduledTask>> GetTasksAsync(CancellationToken ct = default)
    {
        using var session = _documentStore.OpenAsyncSession();
        var tasks = new List<ScheduledTask>();

        foreach (var type in Enum.GetValues<ScheduledTaskType>())
        {
            var task = await session.LoadAsync<ScheduledTask>(ScheduledTask.MakeId(type), ct);
            if (task is not null)
                tasks.Add(task);
        }

        return tasks;
    }

    /// <summary>
    /// Ensures a ScheduledTask document exists for each task type.
    /// If the document already exists, updates the interval from config but preserves run history.
    /// Sets @refresh on any task that's due or doesn't have one set.
    /// </summary>
    private async Task EnsureTaskDocumentsAsync(CancellationToken ct)
    {
        using var session = _documentStore.OpenAsyncSession();
        var now = DateTime.UtcNow;

        await EnsureTaskAsync(session, ScheduledTaskType.Maintenance, _config.IntervalHours, now, ct);
        await EnsureTaskAsync(session, ScheduledTaskType.Consolidation, _config.ConsolidationIntervalHours, now, ct);

        // The update task exists only while checking is on. Turning `update.check` off therefore
        // stops the nightly network call at the source rather than relying on a runtime guard.
        if (_update.Check)
            await EnsureTaskAsync(session, ScheduledTaskType.UpdateCheck, 24, now, ct);

        await session.SaveChangesAsync(ct);
    }

    private async Task EnsureTaskAsync(
        IAsyncDocumentSession session, ScheduledTaskType type, int intervalHours, DateTime now, CancellationToken ct)
    {
        var id = ScheduledTask.MakeId(type);
        var task = await session.LoadAsync<ScheduledTask>(id, ct);

        if (task is null)
        {
            // First time — create the document, schedule first run after a short delay
            task = new ScheduledTask
            {
                Id = id,
                TaskType = type,
                IntervalHours = intervalHours,
                NextRunAt = FirstRunAt(type, now),
                Status = ScheduledTaskStatus.Pending,
                CreatedAt = now,
            };
            await session.StoreAsync(task, id, ct);
        }
        else
        {
            // Update interval from config (in case it changed)
            task.IntervalHours = intervalHours;

            // A stored NextRunAt carries the phase of whatever schedule wrote it, including the
            // drifted one this grid replaces — re-anchor future runs immediately, and defer an overdue
            // run to the next anchor unless catch-up is enabled or the max missed window has elapsed.
            if (type == ScheduledTaskType.Maintenance)
            {
                task.NextRunAt = ResolveMaintenanceNextRunOnStartup(
                    task.NextRunAt, task.LastCompletedAt, task.CreatedAt,
                    _config.ScheduledTime, task.IntervalHours,
                    _config.CatchUpOnStartup, _config.MaxMissedHoursBeforeCatchUp, now);
            }

            // If it was running when the service died, reset to pending
            if (task.Status == ScheduledTaskStatus.Running)
            {
                task.Status = ScheduledTaskStatus.Pending;
                task.LastError = "Service restarted while task was running";
            }
        }

        // Set @refresh so RavenDB modifies the document at NextRunAt
        SetRefresh(session, task);
    }

    private static void SetRefresh(IAsyncDocumentSession session, ScheduledTask task)
    {
        var meta = session.Advanced.GetMetadataFor(task);
        meta["@refresh"] = task.NextRunAt.ToString("o");
    }

    /// <summary>
    /// When a freshly created task should first fire. Interval tasks stagger themselves a few
    /// minutes after startup; the update check waits for its configured hour instead, so
    /// installing Eidet does not immediately reach out to NuGet.
    /// </summary>
    private DateTime FirstRunAt(ScheduledTaskType type, DateTime nowUtc) => type switch
    {
        ScheduledTaskType.UpdateCheck => NextLocalTimeUtc(_update.ScheduledTime, nowUtc),
        ScheduledTaskType.Maintenance => nowUtc + TimeSpan.FromMinutes(5),
        _ => nowUtc + TimeSpan.FromMinutes(2),
    };

    /// <summary>
    /// When a task should run after the one that just finished. Neither of the two nightly tasks
    /// counts from completion: the update check is pinned to a wall-clock hour, and maintenance
    /// lands on a grid anchored to one. "Now + 24h" is not a daily schedule — it is a daily
    /// schedule plus however long the run took, compounding until the pass walks into the workday.
    /// Consolidation, which is short and runs several times a day, keeps the plain interval.
    /// </summary>
    private DateTime NextRunAfter(ScheduledTask task, DateTime nowUtc) => task.TaskType switch
    {
        ScheduledTaskType.UpdateCheck => NextLocalTimeUtc(_update.ScheduledTime, nowUtc),
        ScheduledTaskType.Maintenance => NextOnGridUtc(_config.ScheduledTime, task.IntervalHours, nowUtc),
        _ => nowUtc + TimeSpan.FromHours(task.IntervalHours),
    };

    /// <summary>
    /// Decides what <see cref="ScheduledTask.NextRunAt"/> a persisted maintenance task gets on startup.
    /// Future runs re-anchor to the grid; overdue runs stay overdue only when immediate catch-up is
    /// enabled or the task has gone at least <paramref name="maxMissedHoursBeforeCatchUp"/> hours
    /// without completing (0 disables forced catch-up).
    /// </summary>
    internal static DateTime ResolveMaintenanceNextRunOnStartup(
        DateTime nextRunAt, DateTime? lastCompletedAt, DateTime createdAt,
        TimeOnly anchor, int intervalHours,
        bool catchUpOnStartup, int maxMissedHoursBeforeCatchUp,
        DateTime nowUtc)
    {
        if (nextRunAt > nowUtc)
            return NextOnGridUtc(anchor, intervalHours, nowUtc);

        if (catchUpOnStartup)
            return nextRunAt;

        if (maxMissedHoursBeforeCatchUp > 0)
        {
            var baseline = lastCompletedAt ?? createdAt;
            if (nowUtc - baseline >= TimeSpan.FromHours(maxMissedHoursBeforeCatchUp))
                return nextRunAt;
        }

        return NextOnGridUtc(anchor, intervalHours, nowUtc);
    }

    /// <summary>
    /// The next slot on the fixed grid of <paramref name="intervalHours"/> steps anchored at
    /// <paramref name="anchor"/> local time. Pure, so the walk-forward cases are testable without
    /// waiting for a clock.
    ///
    /// A long run costs its own slot and nothing more: the following slot is where the anchor says
    /// it is, not where the run happened to finish. Interval is clamped to a week so a nonsense
    /// config value cannot turn the loops below into a long walk.
    /// </summary>
    internal static DateTime NextOnGridUtc(TimeOnly anchor, int intervalHours, DateTime nowUtc)
    {
        var interval = TimeSpan.FromHours(Math.Clamp(intervalHours, 1, 24 * 7));
        var nowLocal = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc).ToLocalTime();
        var slot = nowLocal.Date + anchor.ToTimeSpan();
        while (slot > nowLocal) slot -= interval;  // today's anchor can still be ahead of us
        while (slot <= nowLocal) slot += interval;
        return DateTime.SpecifyKind(slot, DateTimeKind.Local).ToUniversalTime();
    }

    /// <summary>
    /// The next occurrence of a local wall-clock time, as UTC. Pure, so the rollover and
    /// already-past-today cases are testable without waiting for a clock.
    /// </summary>
    internal static DateTime NextLocalTimeUtc(TimeOnly at, DateTime nowUtc)
    {
        var nowLocal = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc).ToLocalTime();
        var todayAt = nowLocal.Date + at.ToTimeSpan();
        var next = todayAt > nowLocal ? todayAt : todayAt.AddDays(1);
        return DateTime.SpecifyKind(next, DateTimeKind.Local).ToUniversalTime();
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        // Initial delay to let the service stabilize
        try { await Task.Delay(StartupDelay, ct); }
        catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await CheckAndRunDueTasksAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                EidetLog.Error("ScheduledTaskService poll error", ex);
            }

            try { await Task.Delay(PollInterval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task CheckAndRunDueTasksAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;

        foreach (var type in Enum.GetValues<ScheduledTaskType>())
        {
            if (ct.IsCancellationRequested) break;

            using var session = _documentStore.OpenAsyncSession();
            var id = ScheduledTask.MakeId(type);
            var task = await session.LoadAsync<ScheduledTask>(id, ct);

            if (task is null) continue;
            if (task.Status == ScheduledTaskStatus.Running) continue; // Already running
            if (task.NextRunAt > now) continue; // Not due yet

            // A task document left behind by a previous config stays put but stays idle.
            if (type == ScheduledTaskType.UpdateCheck && !_update.Check) continue;

            // Task is due — execute it
            await ExecuteTaskAsync(session, task, ct);
        }
    }

    private async Task ExecuteTaskAsync(IAsyncDocumentSession session, ScheduledTask task, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var now = DateTime.UtcNow;

        // Mark as running
        task.Status = ScheduledTaskStatus.Running;
        task.LastRunAt = now;
        task.LastError = null;
        await session.SaveChangesAsync(ct);

        // Set by the update branch. Deferred until after the document is saved because installing
        // kills this process: anything still buffered at that point is lost, and the task would
        // come back up looking like it had been Running since the previous night.
        string? installAfterSave = null;

        try
        {
            if (task.TaskType == ScheduledTaskType.UpdateCheck)
            {
                installAfterSave = await RunUpdateCheckAsync(ct);
            }
            else
            {
                // Get all repos and run the task for each
                var repoIds = await _eidetStore.GetDistinctRepoIdsAsync(ct);
                var interRepoDelay = TimeSpan.FromMilliseconds(Math.Clamp(_config.InterRepoDelayMs, 0, 10_000));

                for (var i = 0; i < repoIds.Count; i++)
                {
                    if (ct.IsCancellationRequested) break;
                    var repoId = repoIds[i];

                    switch (task.TaskType)
                    {
                        case ScheduledTaskType.Maintenance:
                            var report = await _maintenance.RunAsync(
                                new MaintenanceRequest { RepoId = repoId, Incremental = true }, ct);
                            EidetLog.Info($"[maintenance] {repoId}: {report}");
                            foreach (var failure in report.Failures)
                                EidetLog.Warn($"[maintenance] {repoId}: stage {failure.Name} failed: {failure.Error}");
                            break;

                        case ScheduledTaskType.Consolidation:
                            await _consolidation.ConsolidateAsync(repoId, ct: ct);
                            break;
                    }

                    if (interRepoDelay > TimeSpan.Zero && i + 1 < repoIds.Count && !ct.IsCancellationRequested)
                        await Task.Delay(interRepoDelay, ct);
                }
            }

            sw.Stop();
            task.Status = ScheduledTaskStatus.Completed;
            task.LastCompletedAt = DateTime.UtcNow;
            task.LastDurationMs = sw.ElapsedMilliseconds;
            task.RunCount++;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            task.Status = ScheduledTaskStatus.Pending;
            task.LastError = "Cancelled due to shutdown";
        }
        catch (Exception ex)
        {
            sw.Stop();
            task.Status = ScheduledTaskStatus.Failed;
            task.LastDurationMs = sw.ElapsedMilliseconds;
            task.LastError = ex.Message;
            task.ErrorCount++;
            EidetLog.Error($"Scheduled task {task.TaskType} failed", ex);
        }

        // Schedule next run
        task.NextRunAt = NextRunAfter(task, DateTime.UtcNow);
        SetRefresh(session, task);
        await session.SaveChangesAsync(ct);

        if (installAfterSave is not null && _updateInstaller is not null)
        {
            EidetLog.Info($"[update] installing v{installAfterSave} — the service will restart");
            await _updateInstaller.LaunchAsync(installAfterSave, ct);
        }
    }

    /// <summary>
    /// Refreshes the cached update status — which is what every "new version available" notice
    /// reads — and returns the version to install, or null to leave it at the notice. Only the
    /// caller installs, and only after persisting, because the install ends this process.
    /// </summary>
    private async Task<string?> RunUpdateCheckAsync(CancellationToken ct)
    {
        var status = await _updateChecker.CheckAsync(EidetVersion.Current, ct);
        if (status is null)
        {
            EidetLog.Info("[update] could not reach NuGet; keeping the previous check result");
            return null;
        }

        if (!status.UpdateAvailable)
            return null;

        EidetLog.Info($"[update] v{status.Latest} available (running v{EidetVersion.Current})");

        if (!_update.AutoUpdate || _updateInstaller is null)
            return null;

        var flavor = InstallFlavorDetector.Detect();
        if (flavor != InstallFlavor.DotnetTool)
        {
            EidetLog.Info($"[update] auto-update skipped — {flavor} installs are replaced as a whole, not in place");
            return null;
        }

        var minimumAge = TimeSpan.FromHours(Math.Max(0, _update.MinimumAgeHours));
        if (!status.IsInstallable(minimumAge, DateTimeOffset.UtcNow))
        {
            EidetLog.Info($"[update] v{status.Latest} held back — younger than {_update.MinimumAgeHours}h " +
                          $"(published {status.LatestPublishedAt?.ToString("u") ?? "unknown"})");
            return null;
        }

        return status.Latest;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { _pollingTask?.Wait(TimeSpan.FromSeconds(5)); }
        catch { /* shutting down */ }
        _cts?.Dispose();
    }
}
