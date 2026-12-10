using System.Net;
using System.Text;
using System.Text.Json;
using Eidet.Core.Domain;
using Eidet.Core.Remote;

namespace Eidet.Core.Tests.Remote;

/// <summary>
/// The remote fan-out is best-effort and distrustful: a failing or slow source costs only its own hits, store
/// output is clamped and re-filtered, and feedback routes to the store that owns the id.
/// </summary>
public class RemoteRecallTests
{
    internal static RemoteMemory Memory(string id, double score = 0.9, MemoryType type = MemoryType.Insight,
        bool pending = false, params string[] tags) => new()
    {
        Id = id, Type = type, Content = $"Remote content for {id}", Score = score, Pending = pending, Tags = tags,
    };

    [Fact]
    public async Task Hits_become_transient_remote_entries_with_routable_ids()
    {
        var remote = new RemoteRecall([new FakeSource("team", Memory("n/1", pending: true))]);

        var hit = Assert.Single(await remote.SearchAsync(new RemoteQuery("q", 10), default));

        Assert.Equal("remote:team:n/1", hit.Entry.Id);
        Assert.Equal("remote:team", hit.Entry.LayerId);
        Assert.Equal(MemoryProvenance.Remote, hit.Entry.Provenance);
        Assert.True(hit.Entry.Pending);
    }

    [Fact]
    public async Task A_failing_source_costs_only_its_own_hits()
    {
        var remote = new RemoteRecall([new FakeSource("good", Memory("a")), new FakeSource("bad") { Throw = true }]);

        var hits = await remote.SearchAsync(new RemoteQuery("q", 10), default);

        Assert.Equal("remote:good:a", Assert.Single(hits).Entry.Id);
    }

    [Fact]
    public async Task A_slow_source_is_abandoned_at_the_timeout()
    {
        var remote = new RemoteRecall(
            [new FakeSource("fast", Memory("a")), new FakeSource("slow", Memory("b")) { Delay = TimeSpan.FromSeconds(30) }],
            TimeSpan.FromMilliseconds(100));

        var hits = await remote.SearchAsync(new RemoteQuery("q", 10), default);

        Assert.Equal("remote:fast:a", Assert.Single(hits).Entry.Id);
    }

    [Fact]
    public async Task Scores_are_clamped_and_filters_and_limit_enforced_locally()
    {
        var remote = new RemoteRecall([new FakeSource("s",
            Memory("high", 7.0, tags: "x"), Memory("nan", double.NaN, tags: "x"),
            Memory("wrong-type", type: MemoryType.Procedure, tags: "x"), Memory("no-tag"), Memory("extra", tags: "x"))]);

        var hits = await remote.SearchAsync(new RemoteQuery("q", 2, MemoryType.Insight, ["x"]), default);

        Assert.Equal(["remote:s:high", "remote:s:nan"], hits.Select(h => h.Entry.Id));
        Assert.Equal(1.0, hits[0].Relevance);
        Assert.Equal(0.0, hits[1].Relevance);
    }

    [Fact]
    public async Task Feedback_routes_to_the_owning_source_with_the_store_id()
    {
        var source = new FakeSource("team");
        var remote = new RemoteRecall([source]);

        Assert.True(await remote.SendFeedbackAsync("remote:team:n/1:x", true, null, "session-9", default));
        Assert.Equal(new RemoteFeedback("n/1:x", true, null, "session-9"), Assert.Single(source.Feedback));
        Assert.False(await remote.SendFeedbackAsync("remote:other:n/1", true, null, null, default));
    }

    [Theory]
    [InlineData("has:colon")]
    [InlineData("has space")]
    [InlineData("")]
    public void Source_names_that_would_break_id_routing_are_refused(string name) =>
        Assert.Throws<ArgumentException>(() => new RemoteRecall([new FakeSource(name)]));

    // ─── HTTP source ─────────────────────────────────────────────────────

    [Fact]
    public async Task Http_source_speaks_the_documented_protocol()
    {
        var handler = new StubHandler(_ => Json("""
            { "memories": [
              { "id": "n1", "type": "heuristic", "content": "Prefer X over Y", "tags": ["a"], "score": 0.7, "pending": true,
                "createdAt": "2026-01-02T03:04:05Z", "author": "writer-1",
                "signature": { "algorithm": "ml-dsa-65", "keyId": "k", "value": "AAEC", "form": "f", "sources": ["web"] } },
              { "id": "n2", "type": "7", "content": "numeric types are not guessed" },
              { "id": "n3", "type": "gossip", "content": "unknown types are dropped" }
            ] }
            """));
        var source = new HttpRemoteMemorySource("s", "https://store.example/api/", new HttpClient(handler));

        var memories = await source.SearchAsync(new RemoteQuery("cache dir", 5, MemoryType.Heuristic, ["a", "b c"]), default);

        Assert.Equal("https://store.example/api/search?q=cache%20dir&limit=5&type=heuristic&tag=a&tag=b%20c",
            handler.Requests.Single().RequestUri!.AbsoluteUri);
        var m = Assert.Single(memories);
        Assert.Equal(MemoryType.Heuristic, m.Type);
        Assert.True(m.Pending);
        Assert.Equal("writer-1", m.Author);
        Assert.Equal(["web"], m.Signature!.Sources);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), m.CreatedAt);
    }

    [Fact]
    public async Task Http_feedback_posts_id_used_reason_and_session()
    {
        string? body = null;
        var handler = new StubHandler(r =>
        {
            body = r.Content!.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        var source = new HttpRemoteMemorySource("s", "https://store.example", new HttpClient(handler));

        Assert.True(await source.SendFeedbackAsync(new RemoteFeedback("n1", false, FizzleReason.VersionDrift, "sess"), default));

        Assert.Equal("https://store.example/feedback", handler.Requests.Single().RequestUri!.AbsoluteUri);
        using var doc = JsonDocument.Parse(body!);
        Assert.Equal("n1", doc.RootElement.GetProperty("id").GetString());
        Assert.False(doc.RootElement.GetProperty("used").GetBoolean());
        Assert.Equal("version_drift", doc.RootElement.GetProperty("reason").GetString());
        Assert.Equal("sess", doc.RootElement.GetProperty("sessionId").GetString());
    }

    [Fact]
    public async Task Http_bearer_token_comes_from_the_named_environment_variable()
    {
        var variable = "EIDET_TEST_REMOTE_TOKEN_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "t0ken");
        try
        {
            var handler = new StubHandler(_ => Json("""{ "memories": [] }"""));
            var source = new HttpRemoteMemorySource("s", "https://store.example", new HttpClient(handler), variable);

            await source.SearchAsync(new RemoteQuery("q", 1), default);

            Assert.Equal("Bearer t0ken", handler.Requests.Single().Headers.Authorization!.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData("http://store.example")]
    [InlineData("ftp://store.example")]
    [InlineData("not a url")]
    public void Http_source_refuses_plaintext_off_loopback(string url) =>
        Assert.Throws<ArgumentException>(() => new HttpRemoteMemorySource("s", url, new HttpClient()));

    [Fact]
    public void Http_source_allows_plaintext_on_loopback() =>
        _ = new HttpRemoteMemorySource("s", "http://127.0.0.1:8080", new HttpClient());

    [Fact]
    public async Task Http_source_refuses_an_oversized_response()
    {
        var huge = "{ \"memories\": [], \"pad\": \"" + new string('x', 2 * 1024 * 1024) + "\" }";
        var source = new HttpRemoteMemorySource("s", "https://store.example", new HttpClient(new StubHandler(_ => Json(huge))));

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.SearchAsync(new RemoteQuery("q", 1), default));
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }
}

/// <summary>Scripted remote store.</summary>
internal sealed class FakeSource(string name, params RemoteMemory[] memories) : IRemoteMemorySource
{
    public bool Throw { get; init; }
    public TimeSpan Delay { get; init; }
    public List<RemoteFeedback> Feedback { get; } = [];
    public RemoteQuery? LastQuery { get; private set; }

    public void LastQueryReset() => LastQuery = null;

    public string Name => name;

    public async Task<IReadOnlyList<RemoteMemory>> SearchAsync(RemoteQuery query, CancellationToken ct)
    {
        LastQuery = query;
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
        if (Throw) throw new HttpRequestException("down");
        return memories;
    }

    public Task<bool> SendFeedbackAsync(RemoteFeedback feedback, CancellationToken ct)
    {
        Feedback.Add(feedback);
        return Task.FromResult(true);
    }
}
