using Eidet.Core;
using Eidet.Core.Configuration;
using Eidet.Core.Enrichment;
using Eidet.Core.LooseEnds;
using Eidet.Core.LooseEnds.Promotion;
using Eidet.Core.Maintenance;
using Eidet.Core.Remote;
using Eidet.Core.Services;
using Eidet.Core.Storage;
using Eidet.Service.Mcp;
using Spectre.Console.Cli;
using Eidet.Core.Domain;

namespace Eidet.Service.Commands;

public sealed class McpCommand : AsyncCommand<McpCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandOption("--workdir <PATH>")]
        public string? WorkDir { get; set; }

        [CommandOption("--repo <REPO>")]
        public string? Repo { get; set; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellation)
    {
        EidetLog.InstallCrashHandlers("mcp");
        EidetLog.Info($"[mcp] Starting (PID {Environment.ProcessId}, workdir={settings.Repo ?? settings.WorkDir ?? Directory.GetCurrentDirectory()})");

        try
        {
            var config = ConfigManager.Load();

            var store = DocumentStoreFactory.CreateFromConfig(config);
            // When `eidet serve` is running on this host, it owns static index deployment — skipping
            // redundant IndexCreation.CreateIndexes across dozens of concurrent `eidet mcp` spawns
            // avoids hammering RavenDB's admin index endpoint every time an agent session starts.
            if (!ServiceLock.IsServiceRunning(out _))
                DatabaseProvisioner.DeployIndexes(store);
            var eidetStore = new RavenEidetStore(store, config);
            using var enrichment = EnrichmentService.CreateFromConfig(config.Enrichment);
            var hookRunner = new HookRunner(config.Hooks);
            var memorySvc = new MemoryService(eidetStore, hooks: hookRunner);

            var looseEndStore = new RavenLooseEndStore(store);
            var looseEndSvc = new LooseEndService(looseEndStore, new MemoryServicePromotionAdapter(memorySvc), TimeProvider.System);
            memorySvc.LooseEnds = looseEndSvc;
            RemoteSetup.Configure(memorySvc, config, RemoteHttp.Client);

            var intakeSvc = new IntakeService(eidetStore, memorySvc);
            var consolidationEngine = new ConsolidationEngine(eidetStore, enrichment, memorySvc);
            var reflectionEngine = new ReflectionEngine(
                eidetStore, enrichment, memorySvc, looseEndStore, config.Enrichment.Reflection);
            IMaintenanceRunner maintenanceRunner = new MaintenanceOrchestrator(
                eidetStore, memorySvc, enrichment, consolidationEngine,
                drift: config.Enrichment.DriftReview,
                reflection: reflectionEngine);

            var exportSvc = new ExportService(eidetStore, memorySvc);
            var layerSvc = new LayerService(eidetStore);
            var usageTracker = new UsageTracker(store);
            var workDir = RepoPathResolver.Resolve(settings.Repo ?? settings.WorkDir ?? Directory.GetCurrentDirectory());
            var server = new McpServer(memorySvc, intakeSvc, consolidationEngine, maintenanceRunner, looseEndSvc, workDir,
                autoIntake: config.Memory.AutoIntakeOnFirstSession, usage: usageTracker,
                export: exportSvc, layers: layerSvc,
                // An explicit --repo/--workdir is a deliberate choice; only the cwd fallback yields to client roots.
                honorClientRoots: settings.Repo is null && settings.WorkDir is null);

            try
            {
                await server.RunStdioAsync(cancellation);
            }
            finally
            {
                store.Dispose();
            }

            EidetLog.Info("[mcp] Stopped cleanly");
            return 0;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            EidetLog.Info("[mcp] Cancelled");
            return 0;
        }
        catch (Exception ex)
        {
            EidetLog.Error("[mcp] Crashed", ex);
            throw;
        }
    }
}
