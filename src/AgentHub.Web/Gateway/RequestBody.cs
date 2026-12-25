using System.Buffers;
using System.IO.Compression;
using System.Net;

namespace AgentHub.Web.Gateway;

internal sealed class BodyTooLargeException : Exception;
internal sealed class UnsupportedEncodingException : Exception;
/// <summary>Other request bodies fill the memory set aside for them.</summary>
internal sealed class NoRoomException : Exception;

/// <summary>
/// A request body read once into pooled blocks and sent upstream from there, as often as needed. It grows with
/// the bytes that arrive, whatever Content-Length claims, and every block is claimed from <see cref="Admission"/> first.
/// </summary>
internal sealed class RequestBody : IDisposable
{
    public const int MaxBytes = 64 * 1024 * 1024;
    private const int BlockBytes = 64 * 1024;

    private readonly Lock _lock = new();
    private readonly Admission.Ticket _ticket;
    private readonly List<byte[]> _blocks = [];
    private int _length, _senders;
    private bool _closed, _reusable;

    public ReadOnlySequence<byte> Bytes { get; private set; }

    private RequestBody(Admission.Ticket ticket) => _ticket = ticket;

    public static async Task<RequestBody> ReadAsync(HttpRequest request, Admission.Ticket ticket, CancellationToken ct)
    {
        if (request.ContentLength > MaxBytes) throw new BodyTooLargeException();
        var encoding = request.Headers.ContentEncoding.ToString().Trim().ToLowerInvariant();
        await using Stream? unpacked = encoding switch
        {
            "" or "identity" => null,
            "gzip" => new GZipStream(request.Body, CompressionMode.Decompress, leaveOpen: true),
            "br" => new BrotliStream(request.Body, CompressionMode.Decompress, leaveOpen: true),
            "deflate" => new ZLibStream(request.Body, CompressionMode.Decompress, leaveOpen: true),
            _ => throw new UnsupportedEncodingException(),
        };
        var source = unpacked ?? request.Body;
        var body = new RequestBody(ticket);
        try
        {
            while (true)
            {
                var at = body._length % BlockBytes;
                if (at == 0 && body._length == body._blocks.Count * BlockBytes) body.Grow();
                var n = await source.ReadAsync(body._blocks[^1].AsMemory(at, BlockBytes - at), ct);
                if (n == 0) break;
                body._length += n;
                if (body._length > MaxBytes) throw new BodyTooLargeException();
            }
            body.Bytes = Segment.Join(body._blocks, body._length);
            return body;
        }
        catch { body.Dispose(); throw; }
    }

    private void Grow()
    {
        if (!_ticket.TryTake(BlockBytes)) throw new NoRoomException();
        _blocks.Add(ArrayPool<byte>.Shared.Rent(BlockBytes));
    }

    /// <summary>
    /// The HTTP stack may still be sending after we stopped caring (early answer, abort). Then the blocks do not go
    /// back to the pool, or another user's prompt could end up on that connection; they count until it is done.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            _reusable = _senders == 0;
            if (_senders == 0) Release();
        }
    }

    private void Release()
    {
        var size = (long)_blocks.Count * BlockBytes;
        if (_reusable) foreach (var block in _blocks) ArrayPool<byte>.Shared.Return(block);
        _blocks.Clear();
        Bytes = default;
        _ticket.Give(size);
    }

    /// <param name="parts">What to send instead of the body as it came.</param>
    public HttpContent ToContent(IReadOnlyList<ReadOnlyMemory<byte>>? parts = null)
    {
        if (parts is null)
        {
            var all = new List<ReadOnlyMemory<byte>>(_blocks.Count);
            foreach (var part in Bytes) all.Add(part);
            parts = all;
        }
        return new Content(this, parts);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public static ReadOnlySequence<byte> Join(List<byte[]> blocks, int length)
        {
            Segment? first = null, last = null;
            for (var at = 0; at < length; at += BlockBytes)
            {
                var next = new Segment { Memory = blocks[at / BlockBytes].AsMemory(0, Math.Min(BlockBytes, length - at)), RunningIndex = at };
                if (last is null) first = next; else last.Next = next;
                last = next;
            }
            return first is null ? default : new(first, 0, last!, last!.Memory.Length);
        }
    }

    private sealed class Content(RequestBody body, IReadOnlyList<ReadOnlyMemory<byte>> parts) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, default);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            lock (body._lock)
            {
                if (body._closed) throw new OperationCanceledException();
                body._senders++;
            }
            try { foreach (var part in parts) await stream.WriteAsync(part, ct); }
            finally
            {
                lock (body._lock)
                    if (--body._senders == 0 && body._closed) body.Release();
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            foreach (var part in parts) length += part.Length;
            return true;
        }
    }
}
