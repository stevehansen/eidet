using System.Security.Cryptography;
using System.Text;
using Eidet.Core.Domain;
using Eidet.Core.Memory;
using Eidet.Core.Signatures;

namespace Eidet.Core.Tests.Signatures;

/// <summary>
/// The canonical form is a contract with another system's signer, so it is pinned byte for byte; the verifier
/// is pinned on what each failure is reported as, because "unverifiable" and "invalid" mean different things
/// to a reader (unknown signer vs. tampered entry).
/// </summary>
public class SignatureTests
{
    private static readonly LineCanonicalForm Form = new("test/1", "example-memory/1", "example-note/1");

    [Fact]
    public void Hash_is_sha256_of_the_documented_line_layout()
    {
        var expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            "example-memory/1\ninsight\nalpha,beta\nmail,web\nThe build cache lives in obj/")));

        Assert.Equal(expected, Form.Hash(MemoryType.Insight, "The build cache lives in obj/", ["alpha", "beta"], ["mail", "web"]));
    }

    [Fact]
    public void Tags_and_sources_are_lowercased_distinct_and_ordinally_sorted()
    {
        var messy = Form.Hash(MemoryType.Insight, "content here", ["Beta", "alpha", "beta"], ["WEB", "mail"]);
        var clean = Form.Hash(MemoryType.Insight, "content here", ["alpha", "beta"], ["mail", "web"]);

        Assert.Equal(clean, messy);
    }

    [Fact]
    public void Empty_lists_leave_empty_lines()
    {
        var expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("example-memory/1\nheuristic\n\n\nx")));

        Assert.Equal(expected, Form.Hash(MemoryType.Heuristic, "x", [], []));
    }

    [Fact]
    public void Envelope_signs_prefix_and_hash_not_the_entry()
    {
        var hash = Form.Hash(MemoryType.Insight, "c", [], []);

        Assert.Equal(Encoding.UTF8.GetBytes("example-note/1\n" + hash), Form.SignedBytes(MemoryType.Insight, "c", [], []));
    }

    [Fact]
    public void Without_an_envelope_the_entry_bytes_are_signed_directly()
    {
        var bare = new LineCanonicalForm("bare", "example-memory/1");

        Assert.Equal(Encoding.UTF8.GetBytes("example-memory/1\ninsight\n\n\nc"), bare.SignedBytes(MemoryType.Insight, "c", [], []));
    }

    // ─── Verifier ──────────────────────────────────────────────────────

    private static MemoryEntry Signed(string keyId = "k1", string form = "test/1", string algorithm = "fake", string? value = null,
        List<string>? sources = null) => new()
    {
        Type = MemoryType.Insight,
        Content = "The build cache lives in obj/",
        Tags = ["alpha"],
        Signature = new EntrySignature
        {
            Algorithm = algorithm,
            KeyId = keyId,
            Form = form,
            Value = value ?? Convert.ToBase64String(FakeAlgorithm.SignatureFor(
                Form.SignedBytes(MemoryType.Insight, "The build cache lives in obj/", ["alpha"], sources ?? ["web"]))),
            Sources = sources ?? ["web"],
        },
    };

    private static SignatureVerifier Verifier(bool supported = true) =>
        new([Form], [new PinnedKey("k1", "fake", [1, 2, 3])], [new FakeAlgorithm(supported)]);

    [Fact]
    public void Unsigned_entry_is_unsigned() =>
        Assert.Equal(SignatureStatus.Unsigned, Verifier().Check(new MemoryEntry { Content = "x" }));

    [Fact]
    public void Correct_signature_by_pinned_key_is_valid() =>
        Assert.Equal(SignatureStatus.Valid, Verifier().Check(Signed()));

    [Fact]
    public void Tampered_content_is_invalid()
    {
        var entry = Signed();
        entry.Content += " (edited)";

        Assert.Equal(SignatureStatus.Invalid, Verifier().Check(entry));
    }

    [Fact]
    public void Stripping_attested_sources_breaks_the_signature()
    {
        var entry = Signed();
        entry.Signature!.Sources = [];

        Assert.Equal(SignatureStatus.Invalid, Verifier().Check(entry));
    }

    [Theory]
    [InlineData("unknown-key", "test/1", "fake")]
    [InlineData("k1", "unknown-form", "fake")]
    [InlineData("k1", "test/1", "unknown-algorithm")]
    public void Unknown_key_form_or_algorithm_is_unverifiable_never_valid(string keyId, string form, string algorithm) =>
        Assert.Equal(SignatureStatus.Unverifiable, Verifier().Check(Signed(keyId, form, algorithm)));

    [Fact]
    public void Unsupported_algorithm_on_this_platform_is_unverifiable() =>
        Assert.Equal(SignatureStatus.Unverifiable, Verifier(supported: false).Check(Signed()));

    [Fact]
    public void Signature_claiming_another_algorithm_than_the_pinned_key_is_invalid()
    {
        var verifier = new SignatureVerifier([Form], [new PinnedKey("k1", "other", [1])], [new FakeAlgorithm(true), new FakeAlgorithm(true, "other")]);

        Assert.Equal(SignatureStatus.Invalid, verifier.Check(Signed()));
    }

    [Fact]
    public void Non_base64_value_is_invalid() =>
        Assert.Equal(SignatureStatus.Invalid, Verifier().Check(Signed(value: "not base64!")));

    [Fact]
    public void Default_verifier_knows_nothing() =>
        Assert.Equal(SignatureStatus.Unverifiable, SignatureVerifier.None.Check(Signed()));

    [Fact]
    public void MlDsa65_round_trip_verifies_when_the_platform_supports_it()
    {
        if (!MLDsa.IsSupported) return; // unverifiable there by design; covered by the unsupported case above

        using var key = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
#pragma warning disable SYSLIB5006
        var spki = key.ExportSubjectPublicKeyInfo();
#pragma warning restore SYSLIB5006
        var entry = new MemoryEntry { Type = MemoryType.Observation, Content = "A signed observation for the test", Tags = ["x"] };
        var data = Form.SignedBytes(entry.Type, entry.Content, entry.Tags, ["mail"]);
        entry.Signature = new EntrySignature
        {
            Algorithm = "ml-dsa-65", KeyId = "steward", Form = "test/1", Sources = ["mail"],
            Value = Convert.ToBase64String(key.SignData(data)),
        };
        var verifier = new SignatureVerifier([Form], [new PinnedKey("steward", "ml-dsa-65", spki)]);

        Assert.Equal(SignatureStatus.Valid, verifier.Check(entry));
        entry.Content += "!";
        Assert.Equal(SignatureStatus.Invalid, verifier.Check(entry));
    }

    // ─── Trust ─────────────────────────────────────────────────────────

    [Fact]
    public void Remote_entries_sit_on_the_import_floor() =>
        Assert.Equal(0.5, MemoryTrust.Factor(new MemoryEntry { Provenance = MemoryProvenance.Remote, Type = MemoryType.Insight }));

    [Fact]
    public void A_verified_signature_lifts_only_an_established_remote_entry()
    {
        var established = new MemoryEntry { Provenance = MemoryProvenance.Remote, Type = MemoryType.Insight };
        var pending = new MemoryEntry { Provenance = MemoryProvenance.Remote, Type = MemoryType.Insight, Pending = true };
        var pack = new MemoryEntry { Provenance = MemoryProvenance.Pack, Type = MemoryType.Insight };

        Assert.Equal(1.0, MemoryTrust.Factor(established, signatureVerified: true));
        Assert.Equal(0.5, MemoryTrust.Factor(pending, signatureVerified: true));
        Assert.Equal(0.5, MemoryTrust.Factor(pack, signatureVerified: true));
    }

    /// <summary>"Signs" by hashing — enough to tell a matching message from a tampered one.</summary>
    private sealed class FakeAlgorithm(bool supported, string name = "fake") : ISignatureAlgorithm
    {
        public static byte[] SignatureFor(byte[] data) => SHA256.HashData(data);

        public string Name => name;
        public bool IsSupported => supported;
        public bool Verify(byte[] publicKey, byte[] data, byte[] signature) => SignatureFor(data).AsSpan().SequenceEqual(signature);
    }
}
