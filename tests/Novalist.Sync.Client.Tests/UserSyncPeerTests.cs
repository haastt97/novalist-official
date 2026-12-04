using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using Novalist.Sync.Client.UserSync;
using Xunit;

namespace Novalist.Sync.Client.Tests;

public sealed class UserSyncPeerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PairedDevicesTransferRevisionsInBothDirectionsAndReuseCredentialsAfterRestart()
    {
        var identity = PeerSyncHostIdentity.Create();
        var store = new MemoryStore();
        var root = await store.AddAsync("Draft from desktop", null, Ct);
        PeerSyncAccess access;
        IPEndPoint endpoint;

        await using (var host = PeerSyncHost.Start(store, new(IPAddress.Loopback, 0), identity))
        {
            endpoint = host.Endpoint;
            var code = host.CreatePairingCode(endpoint.Address);
            Assert.StartsWith("novalist-sync:", code);
            access = await PeerSyncClient.PairAsync(code, Ct);
            await Assert.ThrowsAsync<IOException>(() => PeerSyncClient.PairAsync(code, Ct));
            Assert.Equal(root, Assert.Single(await new PeerSyncClient(access).ListAsync(Ct)));
        }

        await using var restarted = PeerSyncHost.Start(store, endpoint, identity);
        var phone = new PeerSyncClient(access);
        await using var remoteRoot = await phone.OpenAsync(root.Id, Ct);
        using var text = new StreamReader(remoteRoot);
        Assert.Equal("Draft from desktop", await text.ReadToEndAsync(Ct));

        using var newDraft = new MemoryStream("Revision from phone"u8.ToArray());
        var changed = Describe(newDraft.ToArray(), root.Id);
        await phone.PublishAsync(changed, newDraft, Ct);
        Assert.Contains(changed, await phone.ListAsync(Ct));
        await using var localCopy = await store.OpenAsync(changed.Id, Ct);
        using var localText = new StreamReader(localCopy);
        Assert.Equal("Revision from phone", await localText.ReadToEndAsync(Ct));
    }

    [Fact]
    public async Task PinsTheHostBeforeOfferingAnyPairingCode()
    {
        var store = new MemoryStore();
        await using var host = PeerSyncHost.Start(store, new(IPAddress.Loopback, 0), PeerSyncHostIdentity.Create());
        var code = host.CreatePairingCode(host.Endpoint.Address);
        var pairing = PeerSyncPairing.Decode(code, DateTimeOffset.UtcNow);
        var bogus = pairing with { Access = pairing.Access with { Fingerprint = new string('0', 64) } };
        await Assert.ThrowsAsync<IOException>(() => PeerSyncClient.PairAsync(bogus.Encode(), Ct));
        var good = await PeerSyncClient.PairAsync(code, Ct);
        Assert.Empty(await new PeerSyncClient(good).ListAsync(Ct));
    }

    [Fact]
    public async Task TransfersAndVerifiesARealProjectCheckpointInTheImmutableStore()
    {
        using var directory = new TestDirectory();
        var working = Path.Combine(directory.Path, "Working");
        var vault = Path.Combine(directory.Path, "Vault");
        const string manifestPath = ".novalist/project.json";
        Directory.CreateDirectory(Path.Combine(working, ".novalist"));
        Directory.CreateDirectory(vault);
        var manifest = "{\"name\":\"A manuscript\",\"books\":[]}";
        await File.WriteAllTextAsync(Path.Combine(working, manifestPath), manifest, Ct);
        await using var host = PeerSyncHost.Start(new FolderUserSyncStore(vault),
            new(IPAddress.Loopback, 0), PeerSyncHostIdentity.Create());
        var access = await PeerSyncClient.PairAsync(host.CreatePairingCode(host.Endpoint.Address), Ct);
        var peer = new PeerSyncClient(access);

        using var archive = new MemoryStream();
        await ProjectCheckpoint.CreateAsync(working, archive, () => [manifestPath], Ct);
        var revision = await UserSyncCheckpoint.DescribeAsync(archive, null, Ct);
        archive.Position = 0;
        await peer.PublishAsync(revision, archive, Ct);
        Assert.Equal(revision, Assert.Single(await peer.ListAsync(Ct)));
        await using var received = await peer.OpenAsync(revision.Id, Ct);
        using var staged = new MemoryStream();
        await received.CopyToAsync(staged, Ct);
        await UserSyncCheckpoint.VerifyAsync(revision, staged, Ct);
        staged.Position = 0;
        var files = await ProjectCheckpoint.ReadFilesAsync(staged, UserSyncCheckpoint.MaxArchiveBytes, Ct);
        Assert.Equal(manifest, System.Text.Encoding.UTF8.GetString(files[manifestPath]));
    }

    [Fact]
    public async Task PairingIsSingleUseEvenWhenAttemptedConcurrentlyAndOlderCodesAreRevoked()
    {
        await using var host = PeerSyncHost.Start(new MemoryStore(), new(IPAddress.Loopback, 0), PeerSyncHostIdentity.Create());
        var old = host.CreatePairingCode(host.Endpoint.Address);
        var active = host.CreatePairingCode(host.Endpoint.Address);
        await Assert.ThrowsAsync<IOException>(() => PeerSyncClient.PairAsync(old, Ct));

        async Task<bool> TryPairAsync()
        {
            try { return (await PeerSyncClient.PairAsync(active, Ct)).Credential.Length == 43; }
            catch (IOException) { return false; }
        }

        var results = await Task.WhenAll(TryPairAsync(), TryPairAsync());
        Assert.Single(results, paired => paired);
    }

    [Fact]
    public async Task PairingExpiresEvenIfTheClientClockHasNotAdvanced()
    {
        var clock = new AdjustableClock();
        await using var host = PeerSyncHost.Start(new MemoryStore(), new(IPAddress.Loopback, 0), PeerSyncHostIdentity.Create(), clock);
        var code = host.CreatePairingCode(host.Endpoint.Address);
        clock.Now += TimeSpan.FromMinutes(6);
        await Assert.ThrowsAsync<IOException>(() => PeerSyncClient.PairAsync(code, Ct));
    }

    [Fact]
    public async Task InvalidCredentialsCannotReadOrWriteProjectData()
    {
        var store = new MemoryStore();
        var original = await store.AddAsync("Local manuscript", null, Ct);
        await using var host = PeerSyncHost.Start(store, new(IPAddress.Loopback, 0), PeerSyncHostIdentity.Create());
        var code = host.CreatePairingCode(host.Endpoint.Address);
        var pairing = PeerSyncPairing.Decode(code, DateTimeOffset.UtcNow);
        var unpaired = new PeerSyncClient(pairing.Access);
        await Assert.ThrowsAsync<IOException>(() => unpaired.ListAsync(Ct));
        await Assert.ThrowsAsync<IOException>(() => unpaired.OpenAsync(original.Id, Ct));
        using var incoming = new MemoryStream("Unauthorized"u8.ToArray());
        await Assert.ThrowsAsync<IOException>(() => unpaired.PublishAsync(Describe(incoming.ToArray(), original.Id), incoming, Ct));
        Assert.Equal(original, Assert.Single(await store.ListAsync(Ct)));
    }

    [Fact]
    public async Task ADisconnectedUploadPublishesNothingAndLeavesTheHostAvailable()
    {
        var store = new MemoryStore();
        await using var host = PeerSyncHost.Start(store, new(IPAddress.Loopback, 0), PeerSyncHostIdentity.Create());
        var access = await PeerSyncClient.PairAsync(host.CreatePairingCode(host.Endpoint.Address), Ct);
        var full = "Whole revision"u8.ToArray();
        var revision = Describe(full, null);

        using (var socket = new TcpClient())
        {
            await socket.ConnectAsync(host.Endpoint, Ct);
            await using var tls = new SslStream(socket.GetStream(), false, (_, certificate, _, _) =>
                certificate?.GetCertHashString(HashAlgorithmName.SHA256) == access.Fingerprint);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = access.Address,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, Ct);
            await PeerSyncWire.SendAsync(tls, new("publish", access.Credential, Revision: revision), PeerSyncJson.Default.Request, Ct);
            var accepted = await PeerSyncWire.ReceiveAsync(tls, PeerSyncJson.Default.Reply, Ct);
            Assert.Null(accepted.Error);
            await tls.WriteAsync(full.AsMemory(0, full.Length / 2), Ct);
            await tls.ShutdownAsync();
        }

        Assert.Empty(await store.ListAsync(Ct));
        var client = new PeerSyncClient(access);
        using var intact = new MemoryStream(full);
        await client.PublishAsync(revision, intact, Ct);
        Assert.Equal(revision, Assert.Single(await client.ListAsync(Ct)));
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("8.8.8.8")]
    [InlineData("224.0.0.1")]
    [InlineData("::")]
    public void RejectsWildcardPublicAndMulticastEndpoints(string address)
    {
        var endpoint = new IPEndPoint(IPAddress.Parse(address), 0);
        Assert.Throws<ArgumentException>(() => PeerSyncHost.Start(new MemoryStore(), endpoint, new("", "")));
    }

    private static UserSyncRevision Describe(byte[] content, Guid? parent)
    {
        var hash = Convert.ToHexString(SHA256.HashData(content));
        return new(Guid.NewGuid(), parent, hash, hash, content.Length);
    }

    private sealed class AdjustableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TestDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("novalist-user-sync-peer-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed class MemoryStore : IUserSyncStore
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (UserSyncRevision Revision, byte[] Content)> data = new();

        public async Task<UserSyncRevision> AddAsync(string content, Guid? parent, CancellationToken ct)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(content);
            var revision = Describe(bytes, parent);
            using var stream = new MemoryStream(bytes);
            await PublishAsync(revision, stream, ct);
            return revision;
        }

        public Task<IReadOnlyList<UserSyncRevision>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<UserSyncRevision>>(data.Values.Select(item => item.Revision).ToArray());

        public Task<Stream> OpenAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<Stream>(new MemoryStream(data[id].Content, writable: false));

        public async Task PublishAsync(UserSyncRevision revision, Stream checkpoint, CancellationToken ct)
        {
            using var destination = new MemoryStream();
            await checkpoint.CopyToAsync(destination, ct);
            var bytes = destination.ToArray();
            if (bytes.LongLength != revision.Length ||
                !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), revision.ArchiveHash, StringComparison.Ordinal))
                throw new InvalidDataException("Damaged revision.");
            data.TryAdd(revision.Id, (revision, bytes));
        }
    }
}
