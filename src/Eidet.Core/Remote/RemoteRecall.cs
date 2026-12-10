using System.Text.RegularExpressions;
using Eidet.Core.Domain;

namespace Eidet.Core.Remote;

/// <summary>
/// The remote half of recall: fans a query out to every configured <see cref="IRemoteMemorySource"/> in
/// parallel and hands back their hits as transient <see cref="MemoryEntry"/> rows that the local ranking
/// policy can score like any other — provenance <see cref="MemoryProvenance.Remote"/>, a
/// <c>remote:{source}</c> layer, and an id that routes feedback back to the store that owns the memory.
///
/// Remote recall is best-effort by design. A slow, failing or misbehaving source costs its own hits and
/// nothing else: each source runs under <see cref="Timeout"/>, every exception is swallowed (and logged), and
/// local recall never waits on a source beyond that.
/// </summary>
public sealed partial class RemoteRecall
{
    /// <summary>Prefix of every remote memory id: <c>remote:{source}:{store id}</c>.</summary>
    public const string IdPrefix = "remote:";

    private readonly Dictionary<string, IRemoteMemorySource> _sources;

    public RemoteRecall(IEnumerable<IRemoteMemorySource> sources, TimeSpan? timeout = null)
    {
        _sources = new Dictionary<string, IRemoteMemorySource>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            if (!IsValidSourceName(source.Name))
                throw new ArgumentException($"Invalid remote source name '{source.Name}': use letters, digits, '-', '_' or '.'.");
            if (!_sources.TryAdd(source.Name, source))
                throw new ArgumentException($"Duplicate remote source name '{source.Name}'.");
        }
        Timeout = timeout ?? TimeSpan.FromSeconds(3);
    }

    public TimeSpan Timeout { get; }

    public bool HasSources => _sources.Count > 0;

    public static bool IsValidSourceName(string name) => ValidName().IsMatch(name);

    public static bool IsRemoteId(string id) => id.StartsWith(IdPrefix, StringComparison.Ordinal);

    /// <summary>Every source's hits, as transient entries with the source's clamped relevance.</summary>
    public async Task<IReadOnlyList<RemoteHit>> SearchAsync(RemoteQuery query, CancellationToken ct)
    {
        if (_sources.Count == 0) return [];

        var perSource = await Task.WhenAll(_sources.Values.Select(s => SearchOneAsync(s, query, ct)));
        return perSource.SelectMany(h => h).ToList();
    }

    /// <summary>
    /// Routes feedback on a remote id to the store that owns it. False for an id that names no configured
    /// source, for a store that refused, and for a store that could not be reached.
    /// </summary>
    public async Task<bool> SendFeedbackAsync(
        string id, bool used, FizzleReason? reason, string? sessionId, CancellationToken ct)
    {
        if (!TryParseId(id, out var sourceName, out var storeId)
            || !_sources.TryGetValue(sourceName, out var source))
            return false;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            return await source.SendFeedbackAsync(new RemoteFeedback(storeId, used, reason, sessionId), cts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            EidetLog.Warn($"[remote] feedback to '{source.Name}' failed: {ex.Message}");
            return false;
        }
    }

    public static bool TryParseId(string id, out string source, out string storeId)
    {
        source = storeId = "";
        if (!IsRemoteId(id)) return false;
        var rest = id[IdPrefix.Length..];
        var colon = rest.IndexOf(':');
        if (colon <= 0 || colon == rest.Length - 1) return false;
        source = rest[..colon];
        storeId = rest[(colon + 1)..];
        return true;
    }

    private async Task<IReadOnlyList<RemoteHit>> SearchOneAsync(IRemoteMemorySource source, RemoteQuery query, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            var memories = await source.SearchAsync(query, cts.Token);
            return memories
                // A store may ignore the filters it was sent; enforce them here so a remote hit can never
                // be something the caller excluded. The limit holds per source for the same reason.
                .Where(m => !string.IsNullOrWhiteSpace(m.Id) && !string.IsNullOrWhiteSpace(m.Content))
                .Where(m => query.Type is null || m.Type == query.Type)
                .Where(m => query.Tags is not { Count: > 0 }
                    || query.Tags.All(t => m.Tags.Contains(t, StringComparer.OrdinalIgnoreCase)))
                .Take(Math.Max(0, query.Limit))
                .Select(m => new RemoteHit(ToEntry(source.Name, m), Math.Clamp(double.IsFinite(m.Score) ? m.Score : 0, 0, 1)))
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            EidetLog.Warn($"[remote] search on '{source.Name}' failed: {ex.Message}");
            return [];
        }
    }

    private static MemoryEntry ToEntry(string sourceName, RemoteMemory m)
    {
        var layer = $"{IdPrefix}{sourceName}";
        var created = m.CreatedAt ?? DateTime.UtcNow;
        return new MemoryEntry
        {
            Id = $"{layer}:{m.Id}",
            RepoId = layer,
            LayerId = layer,
            Type = m.Type,
            Content = m.Content,
            Tags = m.Tags.ToList(),
            CreatedAt = created,
            Validity = new Validity { ValidFrom = created },
            IsLatest = true,
            Provenance = MemoryProvenance.Remote,
            Source = m.Author ?? sourceName,
            Pending = m.Pending,
            Signature = m.Signature,
        };
    }

    [GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial Regex ValidName();
}

/// <summary>A remote memory as a transient entry, with the store's relevance clamped to [0, 1].</summary>
public sealed record RemoteHit(MemoryEntry Entry, double Relevance);
