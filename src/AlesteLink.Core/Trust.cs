using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AlesteLink.Core;

/// <summary>
/// How the two sides know each other. The PC knows the certificate of the phone by its hash. The phone knows the public key of the PC, which signs a number that is new each time,
/// together with that hash, so that a signature is of no use to anyone in between.
/// </summary>
public static class Trust
{
    public const int NonceLength = 32;

    public static byte[] Nonce() => RandomNumberGenerator.GetBytes(NonceLength);

    public static byte[] HashOf(X509Certificate certificate) => SHA256.HashData(certificate.GetRawCertData());

    /// <summary>A new certificate for a phone, with its private key.</summary>
    public static byte[] MakeCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Aleste Link", key, HashAlgorithmName.SHA256);
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(30));
        return certificate.Export(X509ContentType.Pkcs12);
    }

    public static X509Certificate2 LoadCertificate(byte[] pkcs12) => X509CertificateLoader.LoadPkcs12(pkcs12, null, X509KeyStorageFlags.Exportable);

    private static byte[] Signed(byte[] nonce, byte[] certificateHash) => [.. "Aleste Link, PC, 1"u8, .. nonce, .. certificateHash];

    public static byte[] Sign(ECDsa key, byte[] nonce, byte[] certificateHash) => key.SignData(Signed(nonce, certificateHash), HashAlgorithmName.SHA256);

    public static bool IsSigned(byte[] publicKey, byte[] nonce, byte[] certificateHash, byte[] signature)
    {
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(publicKey, out _);
        return key.VerifyData(Signed(nonce, certificateHash), signature, HashAlgorithmName.SHA256);
    }

    /// <summary>
    /// The PC binds itself to its number before it sees that of the phone. Without this, somebody in between could try numbers until both sides show the same code.
    /// </summary>
    public static byte[] Commit(byte[] nonce, byte[] publicKey) => SHA256.HashData([.. "Aleste Link, commit, 1"u8, .. nonce, .. publicKey]);

    /// <summary>What both sides show when they are paired. It is only the same when nobody is in between.</summary>
    public static string Code(byte[] certificateHash, byte[] publicKey, byte[] nonceOfPc, byte[] nonceOfPhone)
    {
        byte[] hash = SHA256.HashData([.. "Aleste Link, code, 1"u8, .. certificateHash, .. nonceOfPc, .. nonceOfPhone, .. publicKey]);
        ulong number = BinaryPrimitives.ReadUInt64BigEndian(hash) % 1_000_000;
        return $"{number / 1000:000} {number % 1000:000}";
    }
}
