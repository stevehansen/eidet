using System.Security.Cryptography;

namespace Eidet.Core.Signatures;

/// <summary>
/// One signature scheme. Verification only: Eidet never signs on another system's behalf.
/// Implementations must return <c>false</c> on any malformed key or signature rather than throw.
/// </summary>
public interface ISignatureAlgorithm
{
    /// <summary>The id signatures name this algorithm by (<see cref="Domain.EntrySignature.Algorithm"/>).</summary>
    string Name { get; }

    /// <summary>False when the platform cannot run this algorithm; its signatures are then unverifiable.</summary>
    bool IsSupported { get; }

    bool Verify(byte[] publicKey, byte[] data, byte[] signature);
}

/// <summary>
/// ML-DSA (FIPS 204) through the in-box <see cref="MLDsa"/>. Public keys are DER SubjectPublicKeyInfo blobs.
/// Not every OS ships ML-DSA, so <see cref="IsSupported"/> follows <see cref="MLDsa.IsSupported"/>: where it is
/// false the signature is reported unverifiable, never valid.
/// </summary>
public sealed class MlDsaSignatureAlgorithm(string name, MLDsaAlgorithm algorithm) : ISignatureAlgorithm
{
    public static MlDsaSignatureAlgorithm MlDsa44 { get; } = new("ml-dsa-44", MLDsaAlgorithm.MLDsa44);
    public static MlDsaSignatureAlgorithm MlDsa65 { get; } = new("ml-dsa-65", MLDsaAlgorithm.MLDsa65);
    public static MlDsaSignatureAlgorithm MlDsa87 { get; } = new("ml-dsa-87", MLDsaAlgorithm.MLDsa87);

    public string Name { get; } = name;

    public bool IsSupported => MLDsa.IsSupported;

    public bool Verify(byte[] publicKey, byte[] data, byte[] signature)
    {
        try
        {
            // SPKI import is still marked for evaluation (SYSLIB5006) while the rest of MLDsa is stable. SPKI
            // is the form pinned keys are exchanged in, and verification fails closed on any surprise.
#pragma warning disable SYSLIB5006
            using var key = MLDsa.ImportSubjectPublicKeyInfo(publicKey);
#pragma warning restore SYSLIB5006
            return key.Algorithm == algorithm && key.VerifyData(data, signature);
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
    }
}
