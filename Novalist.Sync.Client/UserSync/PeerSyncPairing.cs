using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;

namespace Novalist.Sync.Client.UserSync;

/// <summary>A project's private host identity. Store both values in the device credential store.</summary>
public sealed record PeerSyncHostIdentity(string Certificate, string CredentialKey)
{
    public static PeerSyncHostIdentity Create()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Novalist Device Sync", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(5));
        var privateCertificate = certificate.Export(X509ContentType.Pkcs12);
        try { return new(Convert.ToBase64String(privateCertificate), PeerSyncPairing.NewSecret()); }
        finally { CryptographicOperations.ZeroMemory(privateCertificate); }
    }

    public override string ToString() => nameof(PeerSyncHostIdentity);
}

/// <summary>Private credentials for a paired project. Store in the device credential store.</summary>
public sealed record PeerSyncAccess(string Address, int Port, string Fingerprint, string Credential)
{
    public override string ToString() => nameof(PeerSyncAccess);
}

internal sealed record PeerSyncPairing(PeerSyncAccess Access, long Expires, int Version = 1)
{
    private const string Prefix = "novalist-sync:";
    internal static string NewSecret()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        try { return Base64UrlEncoder.Encode(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal string Encode() => Prefix + Base64UrlEncoder.Encode(
        JsonSerializer.SerializeToUtf8Bytes(this, PeerSyncJson.Default.PeerSyncPairing));

    internal static PeerSyncPairing Decode(string code, DateTimeOffset now)
    {
        code = code.Trim();
        if (code.Length > 1024 || !code.StartsWith(Prefix, StringComparison.Ordinal))
            throw new InvalidDataException("Scan a Novalist device pairing code or paste it in full.");

        PeerSyncPairing? value;
        try
        {
            value = JsonSerializer.Deserialize(Base64UrlEncoder.DecodeBytes(code[Prefix.Length..]), PeerSyncJson.Default.PeerSyncPairing);
        }
        catch (Exception error) when (error is FormatException or JsonException or ArgumentException)
        {
            throw new InvalidDataException("This Novalist device pairing code is damaged.", error);
        }

        if (value is null || value.Version != 1 || !ValidAccess(value.Access))
            throw new InvalidDataException("This Novalist device pairing code is incomplete.");
        if (value.Expires <= now.ToUnixTimeSeconds())
            throw new InvalidDataException("This pairing code has expired. Generate another code on the first device.");
        return value;
    }

    internal static bool ValidAccess(PeerSyncAccess? access) => access is
        { Port: > 0 and <= 65535, Fingerprint.Length: 64, Credential.Length: 43 } &&
        access.Fingerprint.All(Uri.IsHexDigit) &&
        access.Credential.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_') &&
        IPAddress.TryParse(access.Address, out var address) && IsPeerAddress(address);

    internal static bool IsPeerAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 16) return (bytes[0] & 0xfe) == 0xfc;
        return bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and < 32) ||
            (bytes[0] == 192 && bytes[1] == 168);
    }

    internal static bool SecretEquals(string expected, string? presented)
    {
        return presented is not null && presented.Length == expected.Length &&
            CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(expected), System.Text.Encoding.UTF8.GetBytes(presented));
    }

    public override string ToString() => nameof(PeerSyncPairing);
}
