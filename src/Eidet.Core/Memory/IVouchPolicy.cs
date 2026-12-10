using Eidet.Core.Domain;

namespace Eidet.Core.Memory;

/// <summary>
/// Decides whether a <see cref="MemoryEntry.Pending"/> memory graduates to the established tier. Invoked by
/// <c>MemoryService</c> after every echo on a pending memory, once the echo itself is recorded. The point of
/// the seam is that Eidet does not have to be the one deciding: an implementation can ask a steward, a
/// remote store that counts echoes across sessions and machines, or a signing service.
///
/// A policy failure never loses the echo: the echo is written first, and a throwing policy is treated as
/// <see cref="VouchVerdict.Keep"/>.
/// </summary>
public interface IVouchPolicy
{
    Task<VouchDecision> OnEchoAsync(VouchRequest request, CancellationToken ct);
}

/// <summary>The pending memory as it stands after the echo, and the session that echoed it, if known.</summary>
public sealed record VouchRequest(MemoryEntry Entry, string? SessionId);

public enum VouchVerdict
{
    /// <summary>Stay pending; the expiry still runs.</summary>
    Keep,

    /// <summary>Graduate: clear <see cref="MemoryEntry.Pending"/> and the pending expiry.</summary>
    Vouch,

    /// <summary>Retire now, with <see cref="VouchDecision.Reason"/> as the forget reason.</summary>
    Reject,
}

/// <param name="Signature">
/// Optional signature to attach when vouching (e.g. the steward's or service's signature over the entry).
/// Stored as given and verified on read like any other.
/// </param>
public sealed record VouchDecision(VouchVerdict Verdict, string? Reason = null, EntrySignature? Signature = null)
{
    public static VouchDecision Keep { get; } = new(VouchVerdict.Keep);
}

/// <summary>
/// The local default: vouch once a pending memory has earned <c>minEchoes</c> echoes. Zero or less never
/// vouches, leaving graduation entirely to someone else (an operator, or a replacement policy).
/// </summary>
public sealed class EchoThresholdVouchPolicy(int minEchoes) : IVouchPolicy
{
    public Task<VouchDecision> OnEchoAsync(VouchRequest request, CancellationToken ct) =>
        Task.FromResult(minEchoes > 0 && request.Entry.EchoCount >= minEchoes
            ? new VouchDecision(VouchVerdict.Vouch, $"echoed {request.Entry.EchoCount}x")
            : VouchDecision.Keep);
}
