namespace Eidet.Core.Domain;

/// <summary>
/// A detached signature carried with a memory: who signed (<see cref="KeyId"/>), with what
/// (<see cref="Algorithm"/>), over which byte layout (<see cref="Form"/>). Stored as written and never
/// trusted as written — whether it verifies is derived on every read by
/// <see cref="Signatures.SignatureVerifier"/> against keys pinned in configuration, exactly as trust is
/// derived rather than stored. A signature that names no pinned key, or a form or algorithm this install
/// does not know, is reported as unverifiable, not as valid.
/// </summary>
public sealed class EntrySignature
{
    /// <summary>Signature algorithm id, e.g. <c>ml-dsa-65</c>.</summary>
    public string Algorithm { get; set; } = "";

    /// <summary>The signer's key id, as the signer's system names it. Looked up in the pinned keys.</summary>
    public string KeyId { get; set; } = "";

    /// <summary>Base64 signature bytes.</summary>
    public string Value { get; set; } = "";

    /// <summary>Name of the canonical form the signer serialized the entry with (a configured form).</summary>
    public string Form { get; set; } = "";

    /// <summary>
    /// Lineage the signer attested to (e.g. that the content passed through mail or a web page). Part of the
    /// signed bytes in forms that carry it, so it cannot be stripped without breaking the signature.
    /// </summary>
    public List<string> Sources { get; set; } = [];
}
