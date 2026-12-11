using Eidet.Core.Domain;
using Eidet.Core.Memory;
using Eidet.Core.Remote;
using Eidet.Core.Services;
using Eidet.Core.Signatures;
using Eidet.Core.Storage;
using Eidet.Core.Tests.Memory;
using Eidet.Core.Tests.Remote;
using Eidet.Core.Text;

namespace Eidet.Core.Tests.Services;

/// <summary>
/// The pending tier, the vouch hook, remote stores in recall, and signatures on results — through
/// <see cref="MemoryService"/>, the only surface agents reach them by.
/// </summary>
public class PendingRemoteRecallTests
{
    private static readonly string Repo = RepoIdNormalizer.Normalize("pending-repo");

    // ─── Pending tier ───────────────────────────────────────────────────

    [Fact]
    public async Task A_pending_store_expires_after_the_ttl()
    {
        var store = new InMemoryEidetStore();
        var svc = new MemoryService(store) { PendingTtlDays = 10 };

        var r = await svc.StoreAsync(new StoreOptions(Repo, "Claimed in a forwarded mail: the deploy key rotates monthly", MemoryType.Observation) { Pending = true });

        var stored = (await store.GetAsync(r.Id!))!;
        Assert.True(stored.Pending);
        Assert.Equal(stored.CreatedAt.AddDays(10), stored.ForgetAfter);
    }

    [Fact]
    public async Task A_normal_store_is_not_pending_and_does_not_expire()
    {
        var store = new InMemoryEidetStore();
        var r = await new MemoryService(store).StoreAsync(new StoreOptions(Repo, "The deploy key rotates monthly per the ops runbook", MemoryType.Insight));

        var stored = (await store.GetAsync(r.Id!))!;
        Assert.False(stored.Pending);
        Assert.Null(stored.ForgetAfter);
    }

    [Fact]
    public async Task Pending_memories_never_reach_the_wakeup_context()
    {
        var store = new InMemoryEidetStore();
        var svc = new MemoryService(store);
        await svc.StoreAsync(new StoreOptions(Repo, "Established: builds run through the solution file always", MemoryType.Insight) { Importance = 0.5f });
        await svc.StoreAsync(new StoreOptions(Repo, "Unverified: builds should skip the test stage entirely", MemoryType.Insight) { Importance = 1.0f, Pending = true });

        var context = await svc.GetContextAsync(Repo);

        Assert.Contains("Established", context);
        Assert.DoesNotContain("Unverified", context);
    }

    [Fact]
    public async Task Pending_memories_are_downranked_but_still_recalled()
    {
        var now = DateTime.UtcNow;
        MemoryEntry E(string id, bool pending) => new()
        {
            Id = id, RepoId = Repo, Type = MemoryType.Insight, Content = id, CreatedAt = now, IsLatest = true,
            Validity = new Validity { ValidFrom = now }, Provenance = MemoryProvenance.AgentInferred, Pending = pending,
        };
        var store = new InMemoryScoredStore();
        store.Seed(E("pending-strong", true), E("established-weaker", false));
        store.SetArm(SearchArm.Lexical, ("pending-strong", 10.0), ("established-weaker", 8.0));
        store.SetArm(SearchArm.Vector, ("pending-strong", 10.0), ("established-weaker", 8.0));

        var results = await new MemoryService(store).RecallAsync(Repo, "q");

        Assert.Equal(["established-weaker", "pending-strong"], results.Select(r => r.Id));
        Assert.True(results[1].IsPending);
    }

    // ─── Vouching ───────────────────────────────────────────────────────

    private static async Task<(MemoryService Svc, InMemoryEidetStore Store, string Id)> PendingMemory(IVouchPolicy policy)
    {
        var store = new InMemoryEidetStore();
        var svc = new MemoryService(store) { Vouching = policy };
        var r = await svc.StoreAsync(new StoreOptions(Repo, "Unverified: the staging database is reset every Sunday night", MemoryType.Observation) { Pending = true });
        return (svc, store, r.Id!);
    }

    [Fact]
    public async Task Echoes_reach_the_policy_and_its_vouch_graduates_the_memory()
    {
        var policy = new RecordingPolicy(new VouchDecision(VouchVerdict.Vouch,
            Signature: new EntrySignature { Algorithm = "a", KeyId = "steward", Value = "AA==", Form = "f" }));
        var (svc, store, id) = await PendingMemory(policy);

        Assert.True(await svc.FeedbackAsync(id, wasUsed: true, sessionId: "session-2"));

        var request = Assert.Single(policy.Requests);
        Assert.Equal("session-2", request.SessionId);
        Assert.Equal(1, request.Entry.EchoCount);
        var vouched = (await store.GetAsync(id))!;
        Assert.False(vouched.Pending);
        Assert.Null(vouched.ForgetAfter);
        Assert.Equal("steward", vouched.Signature!.KeyId);
    }

    [Fact]
    public async Task A_fizzle_does_not_ask_the_policy()
    {
        var policy = new RecordingPolicy(new VouchDecision(VouchVerdict.Vouch));
        var (svc, store, id) = await PendingMemory(policy);

        await svc.FeedbackAsync(id, wasUsed: false);

        Assert.Empty(policy.Requests);
        Assert.True((await store.GetAsync(id))!.Pending);
    }

    [Fact]
    public async Task A_reject_verdict_retires_the_memory_with_its_reason()
    {
        var (svc, store, id) = await PendingMemory(new RecordingPolicy(new VouchDecision(VouchVerdict.Reject, "steward declined")));

        await svc.FeedbackAsync(id, wasUsed: true);

        var retired = (await store.GetAsync(id))!;
        Assert.NotNull(retired.Validity.ValidUntil);
    }

    [Fact]
    public async Task A_throwing_policy_keeps_the_echo_and_the_pending_flag()
    {
        var (svc, store, id) = await PendingMemory(new RecordingPolicy(null));

        Assert.True(await svc.FeedbackAsync(id, wasUsed: true));

        var entry = (await store.GetAsync(id))!;
        Assert.Equal(1, entry.EchoCount);
        Assert.True(entry.Pending);
    }

    [Fact]
    public async Task Built_in_policy_vouches_at_the_echo_threshold()
    {
        var (svc, store, id) = await PendingMemory(new EchoThresholdVouchPolicy(2));

        await svc.FeedbackAsync(id, wasUsed: true);
        Assert.True((await store.GetAsync(id))!.Pending);
        await svc.FeedbackAsync(id, wasUsed: true);
        Assert.False((await store.GetAsync(id))!.Pending);
    }

    [Fact]
    public async Task Zero_threshold_never_vouches()
    {
        var (svc, store, id) = await PendingMemory(new EchoThresholdVouchPolicy(0));

        for (var i = 0; i < 5; i++) await svc.FeedbackAsync(id, wasUsed: true);

        Assert.True((await store.GetAsync(id))!.Pending);
    }

    [Fact]
    public async Task A_malformed_signature_is_rejected_at_write()
    {
        var svc = new MemoryService(new InMemoryEidetStore());

        var r = await svc.StoreAsync(new StoreOptions(Repo, "A memory with a broken signature attached to it", MemoryType.Insight)
        {
            Signature = new EntrySignature { Algorithm = "a", KeyId = "k", Form = "f", Value = "%%%" },
        });

        Assert.False(r.Success);
    }

    // ─── Remote stores in recall ────────────────────────────────────────

    private static MemoryService WithLocalHit(out InMemoryScoredStore store)
    {
        var now = DateTime.UtcNow;
        store = new InMemoryScoredStore();
        store.Seed(new MemoryEntry
        {
            Id = "local", RepoId = Repo, Type = MemoryType.Insight, Content = "local", CreatedAt = now, IsLatest = true,
            Validity = new Validity { ValidFrom = now }, Provenance = MemoryProvenance.AgentInferred,
        });
        store.SetArm(SearchArm.Lexical, ("local", 1.0));
        return new MemoryService(store);
    }

    [Fact]
    public async Task Remote_hits_merge_into_recall_below_trusted_local_hits_with_provenance()
    {
        var svc = WithLocalHit(out _);
        svc.Remote = new RemoteRecall([new FakeSource("team", RemoteRecallTests.Memory("n1", score: 1.0))]);

        var results = await svc.RecallAsync(Repo, "q");

        Assert.Equal(["local", "remote:team:n1"], results.Select(r => r.Id));
        var remote = results[1];
        Assert.Equal(MemoryProvenance.Remote, remote.Provenance);
        Assert.Equal("remote:team", remote.LayerSource);
        Assert.Equal(0.5f, remote.TrustFactor);
    }

    [Fact]
    public async Task Remote_is_skipped_for_single_repo_and_stance_filtered_recall()
    {
        var svc = WithLocalHit(out _);
        var source = new FakeSource("team", RemoteRecallTests.Memory("n1"));
        svc.Remote = new RemoteRecall([source]);

        var single = await svc.RecallAsync(Repo, new RecallOptions("q") { CrossRepo = false });
        var refuting = await svc.RecallAsync(Repo, new RecallOptions("q") { Valence = Valence.Refuting });

        Assert.DoesNotContain(single, r => r.Id.StartsWith("remote:"));
        Assert.DoesNotContain(refuting, r => r.Id.StartsWith("remote:"));
        Assert.Null(source.LastQuery);
    }

    [Fact]
    public async Task A_down_remote_leaves_local_recall_intact()
    {
        var svc = WithLocalHit(out _);
        svc.Remote = new RemoteRecall([new FakeSource("team") { Throw = true }]);

        Assert.Equal("local", Assert.Single(await svc.RecallAsync(Repo, "q")).Id);
    }

    [Fact]
    public async Task Remote_recall_is_not_served_from_the_cache()
    {
        var svc = WithLocalHit(out _);
        var source = new FakeSource("team", RemoteRecallTests.Memory("n1"));
        svc.Remote = new RemoteRecall([source]);

        await svc.RecallAsync(Repo, "q");
        source.LastQueryReset();
        await svc.RecallAsync(Repo, "q");

        Assert.NotNull(source.LastQuery);
    }

    [Fact]
    public async Task Feedback_on_a_remote_id_goes_to_its_store_not_the_local_db()
    {
        var svc = WithLocalHit(out _);
        var source = new FakeSource("team");
        svc.Remote = new RemoteRecall([source]);

        Assert.True(await svc.FeedbackAsync("remote:team:n1", wasUsed: true, sessionId: "s"));
        Assert.Equal("n1", Assert.Single(source.Feedback).Id);
        Assert.False(await new MemoryService(new InMemoryEidetStore()).FeedbackAsync("remote:team:n1", true));
    }

    [Fact]
    public async Task A_verified_established_remote_entry_ranks_with_full_trust_and_shows_its_signer()
    {
        var svc = WithLocalHit(out _);
        var signed = RemoteRecallTests.Memory("n1", score: 1.0) with
        {
            Signature = new EntrySignature { Algorithm = "fake", KeyId = "steward", Form = "f", Value = "AA==" },
        };
        svc.Remote = new RemoteRecall([new FakeSource("team", signed)]);
        svc.Signatures = new SignatureVerifier(
            [new LineCanonicalForm("f", "p/1")], [new PinnedKey("steward", "fake", [1])], [new AlwaysValid()]);

        var remote = (await svc.RecallAsync(Repo, "q")).Single(r => r.Id == "remote:team:n1");

        Assert.Equal(1.0f, remote.TrustFactor);
        Assert.Equal("steward", remote.SignerKeyId);
        Assert.Equal(SignatureStatus.Valid, remote.SignatureStatus);
    }

    private sealed class RecordingPolicy(VouchDecision? decision) : IVouchPolicy
    {
        public List<VouchRequest> Requests { get; } = [];

        public Task<VouchDecision> OnEchoAsync(VouchRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return decision is null ? throw new InvalidOperationException("policy down") : Task.FromResult(decision);
        }
    }

    private sealed class AlwaysValid : ISignatureAlgorithm
    {
        public string Name => "fake";
        public bool IsSupported => true;
        public bool Verify(byte[] publicKey, byte[] data, byte[] signature) => true;
    }
}
