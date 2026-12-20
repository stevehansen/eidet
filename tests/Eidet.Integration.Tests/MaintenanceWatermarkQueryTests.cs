using Eidet.Core.Domain;
using Eidet.Integration.Tests.Fixtures;

namespace Eidet.Integration.Tests;

public class MaintenanceWatermarkQueryTests : IClassFixture<EidetApiFixture>
{
    private readonly EidetApiFixture _fixture;

    public MaintenanceWatermarkQueryTests(EidetApiFixture fixture) => _fixture = fixture;

    private static MemoryEntry Entry(string repoId, string id, DateTime createdAt, DateTime? validUntil = null) => new()
    {
        Id = $"memories/{repoId}/insight/{id}",
        RepoId = repoId,
        Type = MemoryType.Insight,
        Content = $"maintenance watermark content {id}",
        Summary = "seeded",
        CreatedAt = createdAt,
        Validity = new Validity { ValidFrom = createdAt, ValidUntil = validUntil },
        IsLatest = validUntil is null,
        Source = "claude-session",
        Provenance = MemoryProvenance.AgentInferred,
    };

    private async Task<DateTime?> WaitForLatestChangeAsync(string repoId, DateTime expected)
    {
        DateTime? latest = null;
        for (var i = 0; i < 60; i++)
        {
            latest = await _fixture.Store.GetLatestCorpusChangeAtAsync(repoId);
            if (latest is { } dt && Math.Abs((dt - expected).TotalMilliseconds) < 10)
                return latest;
            await Task.Delay(250);
        }
        return latest;
    }

    [SkippableFact]
    public async Task LastMaintainedAt_RoundTrips_IsMonotonic_AndPreservesOtherFields()
    {
        Skip.IfNot(_fixture.Available, "Embedded RavenDB not available");
        var repo = $"wm-{Guid.NewGuid():N}"[..24];
        var docId = RepoUsage.MakeId(repo);

        using (var session = _fixture.Raven.OpenAsyncSession())
        {
            await session.StoreAsync(new RepoUsage
            {
                Id = docId,
                RepoId = repo,
                CreatedAt = DateTime.UtcNow.AddDays(-5),
                OriginalPath = @"P:\SampleRepo",
            });
            await session.SaveChangesAsync();
        }

        var t1 = new DateTime(2026, 5, 10, 3, 0, 0, DateTimeKind.Utc);
        var older = t1.AddHours(-2);
        var newer = t1.AddHours(2);

        await _fixture.Store.SetLastMaintainedAtAsync(repo, t1);
        Assert.Equal(t1, await _fixture.Store.GetLastMaintainedAtAsync(repo));

        await _fixture.Store.SetLastMaintainedAtAsync(repo, older);
        Assert.Equal(t1, await _fixture.Store.GetLastMaintainedAtAsync(repo));

        await _fixture.Store.SetLastMaintainedAtAsync(repo, newer);
        Assert.Equal(newer, await _fixture.Store.GetLastMaintainedAtAsync(repo));

        using (var session = _fixture.Raven.OpenAsyncSession())
        {
            var doc = await session.LoadAsync<RepoUsage>(docId);
            Assert.NotNull(doc);
            Assert.Equal(@"P:\SampleRepo", doc!.OriginalPath);
        }
    }

    [SkippableFact]
    public async Task GetLatestCorpusChangeAt_TracksNewestCreatedAndNewestInvalidated()
    {
        Skip.IfNot(_fixture.Available, "Embedded RavenDB not available");
        var repo = $"chg-{Guid.NewGuid():N}"[..24];

        var tOld = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        var tNew = new DateTime(2026, 5, 2, 12, 0, 0, DateTimeKind.Utc);

        var oldEntry = Entry(repo, "old", tOld);
        var newEntry = Entry(repo, "new", tNew);
        await _fixture.Store.StoreAsync(oldEntry);
        await _fixture.Store.StoreAsync(newEntry);
        await _fixture.WaitForIndexesAsync();

        var createdLatest = await WaitForLatestChangeAsync(repo, tNew);
        if (createdLatest is null)
        {
            var stats = await _fixture.Raven.Maintenance.SendAsync(
                new Raven.Client.Documents.Operations.GetStatisticsOperation());
            var idx = stats.Indexes.FirstOrDefault(i => i.Name == "Memories/Search");
            var browseCount = (await _fixture.Store.BrowseAsync(repo, 0, 10)).Count;
            Assert.Fail($"GetLatestCorpusChangeAtAsync returned null. Stale=[{string.Join(",", stats.StaleIndexes)}] "
                + $"Docs={stats.CountOfDocuments} Memories/Search State={idx?.State} IsStale={idx?.IsStale} BrowseCount={browseCount}");
        }
        Assert.True(Math.Abs((createdLatest!.Value - tNew).TotalMilliseconds) < 10);

        await _fixture.Store.ForgetAsync(oldEntry.Id);
        var reloaded = await _fixture.Store.GetAsync(oldEntry.Id);
        var forgottenAt = reloaded!.Validity.ValidUntil!.Value;

        var afterForget = await WaitForLatestChangeAsync(repo, forgottenAt);
        Assert.NotNull(afterForget);
        Assert.True(Math.Abs((afterForget!.Value - forgottenAt).TotalMilliseconds) < 10);
    }
}
