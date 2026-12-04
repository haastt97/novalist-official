using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;

namespace Novalist.Sync.Client.UserSync;

/// <summary>Serves one immutable project history to explicitly paired devices.</summary>
public sealed class PeerSyncHost : IAsyncDisposable
{
    private const int MaxConnections = 8;
    private readonly IUserSyncStore store;
    private readonly TcpListener listener;
    private readonly X509Certificate2 certificate;
    private readonly string fingerprint;
    private readonly string credential;
    private readonly CancellationTokenSource stopping = new();
    private readonly object pairingGate = new();
    private readonly TimeProvider clock;
    private readonly Task listening;
    private PeerSyncPairing? pairing;
    private int disposed;

    private PeerSyncHost(IUserSyncStore store, TcpListener listener, X509Certificate2 certificate, string credential, TimeProvider clock)
    {
        this.store = store;
        this.listener = listener;
        this.certificate = certificate;
        this.credential = credential;
        this.clock = clock;
        fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        Endpoint = (IPEndPoint)listener.LocalEndpoint;
        listening = ListenAsync();
    }

    public IPEndPoint Endpoint { get; }

    public static PeerSyncHost Start(IUserSyncStore store, IPEndPoint endpoint, PeerSyncHostIdentity identity) =>
        Start(store, endpoint, identity, TimeProvider.System);

    internal static PeerSyncHost Start(IUserSyncStore store, IPEndPoint endpoint, PeerSyncHostIdentity identity, TimeProvider clock)
    {
        if (!PeerSyncPairing.IsPeerAddress(endpoint.Address))
            throw new ArgumentException("Select a specific local network address.", nameof(endpoint));
        var key = Base64UrlEncoder.DecodeBytes(identity.CredentialKey);
        try
        {
            if (key.Length != 32) throw new InvalidDataException("The device sync credential is invalid.");
            var credential = Base64UrlEncoder.Encode(HMACSHA256.HashData(key, "Novalist device sync access v1"u8));
            // Schannel requires a disk-backed key for TLS and macOS does not support ephemeral PFX loading.
            // The default avoids retaining the imported key after certificate disposal.
            var flags = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? X509KeyStorageFlags.DefaultKeySet
                : X509KeyStorageFlags.EphemeralKeySet;
            var privateCertificate = Convert.FromBase64String(identity.Certificate);
            X509Certificate2 certificate;
            try { certificate = X509CertificateLoader.LoadPkcs12(privateCertificate, null, flags); }
            finally { CryptographicOperations.ZeroMemory(privateCertificate); }
            var listener = new TcpListener(endpoint);
            try
            {
                if (!certificate.HasPrivateKey)
                    throw new InvalidDataException("The device sync certificate does not have its private key.");
                listener.Start(MaxConnections);
                return new PeerSyncHost(store, listener, certificate, credential, clock);
            }
            catch
            {
                listener.Stop();
                certificate.Dispose();
                throw;
            }
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public string CreatePairingCode(IPAddress advertisedAddress)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (!advertisedAddress.Equals(Endpoint.Address))
            throw new ArgumentException("The pairing address must match the listening address.", nameof(advertisedAddress));

        lock (pairingGate)
        {
            pairing = new(new(advertisedAddress.ToString(), Endpoint.Port, fingerprint, PeerSyncPairing.NewSecret()),
                clock.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds());
            return pairing.Encode();
        }
    }

    private async Task ListenAsync()
    {
        var active = new List<Task>();
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stopping.Token);
                active.RemoveAll(task => task.IsCompletedSuccessfully);
                if (active.Count >= MaxConnections) client.Dispose();
                else active.Add(HandleAsync(client, stopping.Token));
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (SocketException) when (stopping.IsCancellationRequested) { }
        finally { await Task.WhenAll(active); }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await using var stream = new SslStream(client.GetStream());
            handshake.CancelAfter(PeerSyncWire.HandshakeTimeout);
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                AllowTlsResume = false
            }, handshake.Token);
            var request = await PeerSyncWire.ReceiveAsync(stream, PeerSyncJson.Default.Request, handshake.Token);
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            operation.CancelAfter(PeerSyncWire.OperationTimeout);
            await DispatchAsync(stream, request, operation.Token);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or AuthenticationException or OperationCanceledException or
                                             JsonException or SocketException or InvalidOperationException)
        {
            // Unpaired connections and incomplete frames have no project effects.
        }
    }

    private async Task DispatchAsync(Stream stream, PeerSyncWire.Request request, CancellationToken ct)
    {
        if (request.Operation == "pair")
        {
            var paired = ConsumePairing(request.Credential);
            await ReplyAsync(stream, paired
                ? new(Credential: credential)
                : new(Error: "This pairing code is expired or already used. Generate another on the first device."), ct);
            return;
        }

        if (!PeerSyncPairing.SecretEquals(credential, request.Credential))
        {
            await ReplyAsync(stream, new(Error: "This device is no longer paired. Pair it again."), ct);
            return;
        }

        switch (request.Operation)
        {
            case "list":
                await ListAsync(stream, ct);
                break;
            case "open" when request.RevisionId != Guid.Empty:
                await OpenAsync(stream, request.RevisionId, ct);
                break;
            case "publish" when request.Revision is { Id: var id } revision && id != Guid.Empty &&
                                     PeerSyncWire.ValidArchiveLength(revision.Length):
                await PublishAsync(stream, revision, ct);
                break;
            default:
                await ReplyAsync(stream, new(Error: "The sync request was invalid."), ct);
                break;
        }
    }

    private bool ConsumePairing(string? presented)
    {
        lock (pairingGate)
        {
            if (pairing is null || pairing.Expires <= clock.GetUtcNow().ToUnixTimeSeconds() ||
                !PeerSyncPairing.SecretEquals(pairing.Access.Credential, presented))
                return false;
            pairing = null;
            return true;
        }
    }

    private async Task ListAsync(Stream stream, CancellationToken ct)
    {
        UserSyncRevision[] revisions;
        try { revisions = (await store.ListAsync(ct)).ToArray(); }
        catch (Exception error) when (IsStorageError(error))
        {
            await ReplyAsync(stream, new(Error: "The other device couldn't read this project's sync history."), ct);
            return;
        }
        await ReplyAsync(stream, new(Revisions: revisions), ct);
    }

    private async Task OpenAsync(Stream stream, Guid revisionId, CancellationToken ct)
    {
        Stream checkpoint;
        try { checkpoint = await store.OpenAsync(revisionId, ct); }
        catch (Exception error) when (IsStorageError(error))
        {
            await ReplyAsync(stream, new(Error: "The other device couldn't open this project revision."), ct);
            return;
        }

        await using (checkpoint)
        {
            var length = checkpoint.Length - checkpoint.Position;
            if (!PeerSyncWire.ValidArchiveLength(length))
            {
                await ReplyAsync(stream, new(Error: "The other device has an invalid project revision."), ct);
                return;
            }
            await ReplyAsync(stream, new(Length: length), ct);
            await checkpoint.CopyToAsync(stream, ct);
        }
    }

    private async Task PublishAsync(Stream stream, UserSyncRevision revision, CancellationToken ct)
    {
        try { UserSyncCheckpoint.ValidateRevision(revision); }
        catch (InvalidDataException)
        {
            await ReplyAsync(stream, new(Error: "The other device sent an invalid revision."), ct);
            return;
        }

        await ReplyAsync(stream, new(), ct);
        try
        {
            await using var payload = new PeerSyncWire.Payload(stream, revision.Length);
            await store.PublishAsync(revision, payload, ct);
        }
        catch (Exception error) when (IsStorageError(error))
        {
            await ReplyAsync(stream, new(Error: "The other device couldn't verify or save this project revision."), ct);
            return;
        }
        await ReplyAsync(stream, new(), ct);
    }

    private static bool IsStorageError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException;

    private static Task ReplyAsync(Stream stream, PeerSyncWire.Reply reply, CancellationToken ct) =>
        PeerSyncWire.SendAsync(stream, reply, PeerSyncJson.Default.Reply, ct);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await stopping.CancelAsync();
        listener.Stop();
        try { await listening; }
        finally
        {
            certificate.Dispose();
            stopping.Dispose();
        }
    }
}
