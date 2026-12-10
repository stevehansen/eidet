using Eidet.Core.Domain;

namespace Eidet.Core.Signatures;

/// <summary>What a stored signature turned out to be on this read.</summary>
public enum SignatureStatus
{
    /// <summary>The entry carries no signature.</summary>
    Unsigned,

    /// <summary>Verified against a pinned key under a known form and algorithm.</summary>
    Valid,

    /// <summary>The pinned key, form and algorithm are all known and the signature does not verify.</summary>
    Invalid,

    /// <summary>The key is not pinned, or the form or algorithm is unknown or unsupported here.</summary>
    Unverifiable,
}

/// <summary>A key this install trusts, pinned in configuration. Signatures by any other key are unverifiable.</summary>
public sealed record PinnedKey(string KeyId, string Algorithm, byte[] PublicKey);

/// <summary>
/// Decides what an <see cref="EntrySignature"/> is worth. Hides the three registries a check needs — forms,
/// algorithms and pinned keys — behind one call, so callers only ever see a <see cref="SignatureStatus"/>.
/// Deterministic and offline: no key is fetched from the system that produced the signature, because a key
/// served alongside the data it vouches for vouches for nothing.
/// </summary>
public sealed class SignatureVerifier
{
    private readonly Dictionary<string, ICanonicalForm> _forms;
    private readonly Dictionary<string, ISignatureAlgorithm> _algorithms;
    private readonly Dictionary<string, PinnedKey> _keys;

    public SignatureVerifier(
        IEnumerable<ICanonicalForm> forms,
        IEnumerable<PinnedKey> keys,
        IEnumerable<ISignatureAlgorithm>? algorithms = null)
    {
        _forms = forms.ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
        _keys = keys.ToDictionary(k => k.KeyId, StringComparer.Ordinal);
        _algorithms = (algorithms ?? DefaultAlgorithms).ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);
    }

    // Declared before None: static initializers run in textual order and None's constructor reads this.
    public static IReadOnlyList<ISignatureAlgorithm> DefaultAlgorithms { get; } =
        [MlDsaSignatureAlgorithm.MlDsa44, MlDsaSignatureAlgorithm.MlDsa65, MlDsaSignatureAlgorithm.MlDsa87];

    /// <summary>Knows no forms and no keys: every signature is unverifiable.</summary>
    public static SignatureVerifier None { get; } = new([], []);

    public SignatureStatus Check(MemoryEntry entry)
    {
        if (entry.Signature is not { } sig) return SignatureStatus.Unsigned;

        if (!_keys.TryGetValue(sig.KeyId, out var key)
            || !_forms.TryGetValue(sig.Form, out var form)
            || !_algorithms.TryGetValue(sig.Algorithm, out var algorithm)
            || !algorithm.IsSupported)
            return SignatureStatus.Unverifiable;

        // The key is pinned to one algorithm: a signature claiming another under the same key id is a
        // mismatch, not an unknown — the key's owner never signed with it.
        if (!string.Equals(key.Algorithm, sig.Algorithm, StringComparison.OrdinalIgnoreCase))
            return SignatureStatus.Invalid;

        byte[] signature;
        try { signature = Convert.FromBase64String(sig.Value); }
        catch (FormatException) { return SignatureStatus.Invalid; }

        var data = form.SignedBytes(entry.Type, entry.Content, entry.Tags, sig.Sources);
        return algorithm.Verify(key.PublicKey, data, signature) ? SignatureStatus.Valid : SignatureStatus.Invalid;
    }
}
