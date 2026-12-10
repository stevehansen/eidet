using Eidet.Core.Domain;

namespace Eidet.Core.Signatures;

/// <summary>
/// The byte layout a signer serialized a memory with. Pluggable because the signer is another system:
/// Eidet does not choose the form, it reproduces whichever one the signature names
/// (<see cref="EntrySignature.Form"/>). A form must be a pure function of the four signed fields, so the
/// signer and every verifier produce the same bytes without sharing anything but the form's definition.
/// </summary>
public interface ICanonicalForm
{
    /// <summary>The name a signature refers to this form by.</summary>
    string Name { get; }

    /// <summary>The exact bytes the signer signed for this entry.</summary>
    byte[] SignedBytes(MemoryType type, string content, IReadOnlyList<string> tags, IReadOnlyList<string> sources);
}
