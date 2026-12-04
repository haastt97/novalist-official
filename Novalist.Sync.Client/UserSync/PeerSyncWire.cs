using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Novalist.Sync.Client.UserSync;

internal static class PeerSyncWire
{
    internal const int MaxMessageBytes = 2 * 1024 * 1024;
    internal static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan OperationTimeout = TimeSpan.FromMinutes(15);

    internal sealed record Request(string Operation, string Credential, Guid RevisionId = default, UserSyncRevision? Revision = null)
    {
        public override string ToString() => nameof(Request);
    }

    internal sealed record Reply(string? Error = null, string? Credential = null, UserSyncRevision[]? Revisions = null, long? Length = null)
    {
        public override string ToString() => nameof(Reply);
    }

    internal static async Task SendAsync<T>(Stream stream, T message, JsonTypeInfo<T> type, CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message, type);
        try
        {
            if (body.Length > MaxMessageBytes)
                throw new InvalidDataException("This project has too many revisions for direct device sync.");
            var header = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(header, body.Length);
            await stream.WriteAsync(header, ct);
            await stream.WriteAsync(body, ct);
        }
        finally { CryptographicOperations.ZeroMemory(body); }
    }

    internal static async Task<T> ReceiveAsync<T>(Stream stream, JsonTypeInfo<T> type, CancellationToken ct)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, ct);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is < 1 or > MaxMessageBytes)
            throw new InvalidDataException("The other device sent an invalid sync message.");
        var body = new byte[length];
        try
        {
            await stream.ReadExactlyAsync(body, ct);
            return JsonSerializer.Deserialize(body, type)
                ?? throw new InvalidDataException("The other device sent an empty sync message.");
        }
        finally { CryptographicOperations.ZeroMemory(body); }
    }

    internal static bool ValidArchiveLength(long length) => length is > 0 and <= UserSyncCheckpoint.MaxArchiveBytes;

    /// <summary>Expose exactly the advertised payload, and fail if the sender disconnects partway through.</summary>
    internal sealed class Payload(Stream inner, long length, bool ownsStream = false) : Stream
    {
        private readonly long payloadLength = length;
        private long remaining = length;

        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => payloadLength;
        public override long Position { get => payloadLength - remaining; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            var take = (int)Math.Min(count, remaining);
            return take == 0 ? 0 : Account(inner.Read(buffer, offset, take));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var take = (int)Math.Min(buffer.Length, remaining);
            return take == 0 ? 0 : Account(await inner.ReadAsync(buffer[..take], cancellationToken));
        }

        private int Account(int read)
        {
            if (read == 0)
                throw new EndOfStreamException("The other device disconnected before sending the complete revision.");
            remaining -= read;
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && ownsStream)
                inner.Dispose();
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync() => ownsStream ? inner.DisposeAsync() : ValueTask.CompletedTask;
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

[JsonSerializable(typeof(PeerSyncPairing))]
[JsonSerializable(typeof(PeerSyncWire.Request))]
[JsonSerializable(typeof(PeerSyncWire.Reply))]
internal sealed partial class PeerSyncJson : JsonSerializerContext
{
}
