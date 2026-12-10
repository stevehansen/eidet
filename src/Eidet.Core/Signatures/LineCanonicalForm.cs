using System.Security.Cryptography;
using System.Text;
using Eidet.Core.Domain;

namespace Eidet.Core.Signatures;

/// <summary>
/// A line-oriented canonical form:
/// <code>
/// {entryPrefix}\n{type}\n{tag,tag}\n{source,source}\n{content}
/// </code>
/// with the type lowercased, and tags and sources each lowercased, distinct and sorted ordinally. The entry's
/// <see cref="Hash"/> is the lowercase hex SHA-256 of those bytes.
///
/// When <c>envelopePrefix</c> is set the signer signs <c>{envelopePrefix}\n{hash}</c> rather than the entry
/// bytes themselves — a per-purpose prefix so a signature over an entry can never stand in for a signature
/// over anything else the same key signs. Without it, the entry bytes are signed directly.
/// </summary>
public sealed class LineCanonicalForm : ICanonicalForm
{
    private readonly string _entryPrefix;
    private readonly string? _envelopePrefix;

    public LineCanonicalForm(string name, string entryPrefix, string? envelopePrefix = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A canonical form needs a name.", nameof(name));
        if (string.IsNullOrWhiteSpace(entryPrefix)) throw new ArgumentException("A canonical form needs an entry prefix.", nameof(entryPrefix));
        Name = name;
        _entryPrefix = entryPrefix;
        _envelopePrefix = string.IsNullOrWhiteSpace(envelopePrefix) ? null : envelopePrefix;
    }

    public string Name { get; }

    /// <summary>Lowercase hex SHA-256 of the entry bytes — the entry's identity under this form.</summary>
    public string Hash(MemoryType type, string content, IReadOnlyList<string> tags, IReadOnlyList<string> sources) =>
        Convert.ToHexStringLower(SHA256.HashData(EntryBytes(type, content, tags, sources)));

    public byte[] SignedBytes(MemoryType type, string content, IReadOnlyList<string> tags, IReadOnlyList<string> sources) =>
        _envelopePrefix is null
            ? EntryBytes(type, content, tags, sources)
            : Encoding.UTF8.GetBytes($"{_envelopePrefix}\n{Hash(type, content, tags, sources)}");

    private byte[] EntryBytes(MemoryType type, string content, IReadOnlyList<string> tags, IReadOnlyList<string> sources) =>
        Encoding.UTF8.GetBytes(
            $"{_entryPrefix}\n{type.ToString().ToLowerInvariant()}\n{Join(tags)}\n{Join(sources)}\n{content}");

    private static string Join(IReadOnlyList<string> values) =>
        string.Join(',', values
            .Select(v => v.Trim().ToLowerInvariant())
            .Where(v => v.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal));
}
