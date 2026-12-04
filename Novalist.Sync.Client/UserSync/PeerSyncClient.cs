using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Novalist.Sync.Client.UserSync;

/// <summary>Connects to the specific device certificate approved during pairing.</summary>
public sealed class PeerSyncClient : IUserSyncStore
{
    private readonly PeerSyncAccess access;

    public PeerSyncClient(PeerSyncAccess access)
    {
        if (!PeerSyncPairing.ValidAccess(access))
            throw new ArgumentException("The paired device address or credentials are invalid.", nameof(access));
        this.access = access;
    }

    public static async Task<PeerSyncAccess> PairAsync(string code, CancellationToken ct)
    {
        var pairing = PeerSyncPairing.Decode(code, DateTimeOffset.UtcNow);
        var client = new PeerSyncClient(pairing.Access);
        await using var stream = await client.ConnectAsync(ct);
        var reply = await client.SendAsync(stream, "pair", ct);
        var paired = pairing.Access with { Credential = reply.Credential ?? string.Empty };
        return PeerSyncPairing.ValidAccess(paired) ? paired
            : throw new InvalidDataException("The other device did not finish pairing.");
    }

    public async Task<IReadOnlyList<UserSyncRevision>> ListAsync(CancellationToken ct)
    {
        await using var stream = await ConnectAsync(ct);
        return (await SendAsync(stream, "list", ct)).Revisions
            ?? throw new InvalidDataException("The other device did not send a revision list.");
    }

    public async Task<Stream> OpenAsync(Guid id, CancellationToken ct)
    {
        var stream = await ConnectAsync(ct);
        try
        {
            var reply = await SendAsync(stream, "open", ct, id: id);
            if (reply.Length is not { } length || !PeerSyncWire.ValidArchiveLength(length))
                throw new InvalidDataException("The other device did not send a valid project revision.");
            return new PeerSyncWire.Payload(stream, length, ownsStream: true);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    public async Task PublishAsync(UserSyncRevision revision, Stream checkpoint, CancellationToken ct)
    {
        UserSyncCheckpoint.ValidateRevision(revision);
        await using var payload = new PeerSyncWire.Payload(checkpoint, revision.Length);
        if (checkpoint.CanSeek && checkpoint.Length - checkpoint.Position != revision.Length)
            throw new InvalidDataException("The project revision size changed before it could be sent.");
        await using var stream = await ConnectAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PeerSyncWire.OperationTimeout);
        await SendAsync(stream, "publish", timeout.Token, revision: revision);
        await payload.CopyToAsync(stream, timeout.Token);
        await ReadReplyAsync(stream, timeout.Token);
    }

    private async Task<SslStream> ConnectAsync(CancellationToken ct)
    {
        var address = IPAddress.Parse(access.Address);
        var client = new TcpClient(address.AddressFamily);
        SslStream? stream = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(PeerSyncWire.HandshakeTimeout);
            await client.ConnectAsync(address, access.Port, timeout.Token);
            var pin = Convert.FromHexString(access.Fingerprint);
            stream = new SslStream(client.GetStream(), false,
                (_, certificate, _, _) => certificate is not null &&
                    CryptographicOperations.FixedTimeEquals(pin, certificate.GetCertHash(HashAlgorithmName.SHA256)));
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = access.Address,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                AllowTlsResume = false,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, timeout.Token);
            return stream;
        }
        catch (Exception error)
        {
            if (stream is not null) await stream.DisposeAsync();
            client.Dispose();
            if (error is AuthenticationException)
                throw new IOException("Could not verify the other device's identity. Pair it again to continue.", error);
            if (error is SocketException)
                throw new IOException("The other device is unreachable. Open Novalist on both devices and check the local network.", error);
            if (error is OperationCanceledException && !ct.IsCancellationRequested)
                throw new IOException("The other device did not respond. Check its connection and try again.", error);
            throw;
        }
    }

    private async Task<PeerSyncWire.Reply> SendAsync(Stream stream, string operation, CancellationToken ct,
        Guid id = default, UserSyncRevision? revision = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PeerSyncWire.OperationTimeout);
        await PeerSyncWire.SendAsync(stream, new(operation, access.Credential, id, revision), PeerSyncJson.Default.Request, timeout.Token);
        return await ReadReplyAsync(stream, timeout.Token);
    }

    private static async Task<PeerSyncWire.Reply> ReadReplyAsync(Stream stream, CancellationToken ct)
    {
        var reply = await PeerSyncWire.ReceiveAsync(stream, PeerSyncJson.Default.Reply, ct);
        if (reply.Error is { } error) throw new IOException(error);
        return reply;
    }
}
