using Eidet.Core.Domain;

namespace Eidet.Core.Remote;

/// <summary>
/// A memory store Eidet reads from at recall time and never copies into its own database. Implement it to
/// put any external store — a team server, a signed shared memory, a proxy in front of something else — under
/// an agent's normal recall. <see cref="HttpRemoteMemorySource"/> is the built-in, speaking a small JSON
/// protocol over HTTP.
///
/// Everything a source returns is untrusted: <see cref="RemoteRecall"/> clamps scores, verifies signatures
/// against locally pinned keys, and ranks remote hits on the import trust floor unless a pinned key vouched
/// for an established entry.
/// </summary>
public interface IRemoteMemorySource
{
    /// <summary>Short, stable name; part of every remote memory id. Letters, digits, '-', '_' and '.' only.</summary>
    string Name { get; }

    Task<IReadOnlyList<RemoteMemory>> SearchAsync(RemoteQuery query, CancellationToken ct);

    /// <summary>
    /// Forward an echo or fizzle to the store, which owns the memory and therefore decides what feedback
    /// does to it (count it toward promotion, retire it, ignore it). False when the store refused or did not
    /// know the id.
    /// </summary>
    Task<bool> SendFeedbackAsync(RemoteFeedback feedback, CancellationToken ct);
}

/// <summary>What recall asks a remote store. The repo is deliberately absent: a remote store sees the query only.</summary>
public sealed record RemoteQuery(string Text, int Limit, MemoryType? Type = null, IReadOnlyList<string>? Tags = null);

/// <summary>An echo (<see cref="Used"/>) or fizzle on a remote memory, by the store's own id.</summary>
public sealed record RemoteFeedback(string Id, bool Used, FizzleReason? Reason, string? SessionId);

/// <summary>One memory as a remote store returned it.</summary>
public sealed record RemoteMemory
{
    /// <summary>The store's own id for the memory.</summary>
    public required string Id { get; init; }

    public required MemoryType Type { get; init; }

    public required string Content { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>The store's relevance for the query, in [0, 1]. Out-of-range values are clamped.</summary>
    public double Score { get; init; }

    /// <summary>The store holds this as short-term / unverified.</summary>
    public bool Pending { get; init; }

    public DateTime? CreatedAt { get; init; }

    /// <summary>Who wrote it, as the store names them. Display only.</summary>
    public string? Author { get; init; }

    public EntrySignature? Signature { get; init; }
}
