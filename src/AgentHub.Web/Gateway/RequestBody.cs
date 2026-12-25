using System.Buffers;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using AgentHub.Core.Data;

namespace AgentHub.Web.Gateway;

internal sealed class BodyTooLargeException : Exception;
internal sealed class UnsupportedEncodingException : Exception;

/// <summary>A request body read once into a pooled array and sent upstream from there, as often as needed.</summary>
internal sealed class RequestBody : IDisposable
{
    public const int MaxBytes = 64 * 1024 * 1024;

    private readonly Lock _lock = new();
    private byte[] _buffer;
    private int _senders;
    private bool _closed;

    public int Length { get; private set; }
    public ReadOnlyMemory<byte> Memory => _buffer.AsMemory(0, Length);

    private RequestBody(int capacity) => _buffer = ArrayPool<byte>.Shared.Rent(capacity);

    public static async Task<RequestBody> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > MaxBytes) throw new BodyTooLargeException();
        var encoding = request.Headers.ContentEncoding.ToString().Trim().ToLowerInvariant();
        Stream source = encoding switch
        {
            "" or "identity" => request.Body,
            "gzip" => new GZipStream(request.Body, CompressionMode.Decompress),
            "br" => new BrotliStream(request.Body, CompressionMode.Decompress),
            "deflate" => new ZLibStream(request.Body, CompressionMode.Decompress),
            _ => throw new UnsupportedEncodingException(),
        };
        var body = new RequestBody((int)Math.Clamp(request.ContentLength + 1 ?? 0, 16 * 1024, MaxBytes + 1));
        try
        {
            while (true)
            {
                if (body.Length == body._buffer.Length) body.Grow();
                var n = await source.ReadAsync(body._buffer.AsMemory(body.Length), ct);
                if (n == 0) return body;
                body.Length += n;
                if (body.Length > MaxBytes) throw new BodyTooLargeException();
            }
        }
        catch { body.Dispose(); throw; }
    }

    private void Grow()
    {
        var bigger = ArrayPool<byte>.Shared.Rent(_buffer.Length * 2);
        _buffer.AsSpan(0, Length).CopyTo(bigger);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = bigger;
    }

    /// <summary>
    /// The HTTP stack may still be sending after we stopped caring (early answer, abort). The array goes back
    /// to the pool only when nobody reads it, or another user's prompt could end up on that connection.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            if (_senders == 0) ArrayPool<byte>.Shared.Return(_buffer);
        }
    }

    public HttpContent ToContent(IReadOnlyList<ReadOnlyMemory<byte>>? parts = null) => new Content(this, parts ?? [Memory]);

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
            finally { lock (body._lock) body._senders--; }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            foreach (var part in parts) length += part.Length;
            return true;
        }
    }
}

/// <summary>What the gateway reads from a request body. Everything else goes through untouched.</summary>
internal sealed class RequestInfo
{
    private int _modelStart, _modelLength, _objectStart;
    private (int Start, int Length, bool IsEmptyObject, bool IsObject)? _streamOptions;
    private bool _includeUsageSet;

    public string? Model { get; private set; }
    /// <summary>Other models the request can bill: Anthropic's advisor tool and refusal fallbacks.</summary>
    public List<string> ExtraModels { get; } = [];
    public bool Stream { get; private set; }
    public bool Background { get; private set; }
    /// <summary>Bytes of text in the body without images and other encoded blobs; for estimates only.</summary>
    public long TextBytes { get; private set; }

    private enum Field { Other, Model, Stream, Background, StreamOptions, ModelLists }

    /// <exception cref="JsonException">Not one JSON object, or "model" is missing its string or given twice.</exception>
    public static RequestInfo Read(ReadOnlySpan<byte> json, ProviderKind provider)
    {
        var info = new RequestInfo();
        var r = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 1000 });
        if (!r.Read() || r.TokenType != JsonTokenType.StartObject) throw new JsonException("Expected an object.");
        info._objectStart = (int)r.BytesConsumed;

        var field = Field.Other;
        bool blob = false, extraModel = false, includeUsage = false;
        while (r.Read())
        {
            if (r.TokenType == JsonTokenType.PropertyName)
            {
                if (r.CurrentDepth == 1)
                    field = r.ValueTextEquals("model"u8) ? Field.Model
                        : r.ValueTextEquals("stream"u8) ? Field.Stream
                        : r.ValueTextEquals("background"u8) ? Field.Background
                        : r.ValueTextEquals("stream_options"u8) ? Field.StreamOptions
                        : provider == ProviderKind.Anthropic && (r.ValueTextEquals("tools"u8) || r.ValueTextEquals("fallbacks"u8)) ? Field.ModelLists
                        : Field.Other;
                extraModel = field == Field.ModelLists && r.CurrentDepth == 3 && r.ValueTextEquals("model"u8);
                includeUsage = field == Field.StreamOptions && r.CurrentDepth == 2 && r.ValueTextEquals("include_usage"u8);
                blob = r.ValueTextEquals("data"u8) || r.ValueTextEquals("signature"u8) || r.ValueTextEquals("encrypted_content"u8) || r.ValueTextEquals("file_data"u8);
                continue;
            }
            if (r.TokenType == JsonTokenType.String)
            {
                if (extraModel) info.ExtraModels.Add(r.GetString()!);
                if (!blob && !r.ValueSpan.StartsWith("data:"u8)) info.TextBytes += r.ValueSpan.Length;
            }
            if (includeUsage) { info._includeUsageSet = true; includeUsage = false; }

            if (r.CurrentDepth != 1) continue;
            switch (field)
            {
                case Field.Model:
                    // Parsers disagree on which of two equal keys wins; the limits must see the one that is used.
                    if (r.TokenType != JsonTokenType.String || info.Model is not null) throw new JsonException("model must be one string.");
                    info.Model = r.GetString();
                    info._modelStart = (int)r.TokenStartIndex;
                    info._modelLength = (int)r.BytesConsumed - info._modelStart;
                    break;
                case Field.Stream: info.Stream = r.TokenType == JsonTokenType.True; break;
                case Field.Background: info.Background = r.TokenType == JsonTokenType.True; break;
                case Field.StreamOptions:
                    if (r.TokenType == JsonTokenType.StartObject) info._streamOptions = ((int)r.TokenStartIndex, 1, false, true);
                    else if (r.TokenType == JsonTokenType.Null) info._streamOptions = ((int)r.TokenStartIndex, 4, false, false);
                    else if (r.TokenType == JsonTokenType.EndObject && info._streamOptions is { IsObject: true } o)
                        info._streamOptions = o with { IsEmptyObject = json[(o.Start + 1)..(int)r.TokenStartIndex].IndexOf((byte)'"') < 0 };
                    break;
            }
        }
        return info;
    }

    /// <summary>The body with the model renamed and/or usage reporting switched on; null when nothing changes.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>>? Rewrite(ReadOnlyMemory<byte> body, string? newModel, bool askForUsage)
    {
        var edits = new List<(int Start, int Length, byte[] Text)>();
        if (newModel is not null && Model is not null) edits.Add((_modelStart, _modelLength, JsonSerializer.SerializeToUtf8Bytes(newModel)));
        if (askForUsage && !_includeUsageSet)
            edits.Add(_streamOptions switch
            {
                null => (_objectStart, 0, "\"stream_options\":{\"include_usage\":true},"u8.ToArray()),
                { IsObject: true } o => (o.Start + 1, 0, o.IsEmptyObject ? "\"include_usage\":true"u8.ToArray() : "\"include_usage\":true,"u8.ToArray()),
                { } o => (o.Start, o.Length, "{\"include_usage\":true}"u8.ToArray()),
            });
        if (edits.Count == 0) return null;

        edits.Sort((a, b) => a.Start.CompareTo(b.Start));
        var parts = new List<ReadOnlyMemory<byte>>();
        var at = 0;
        foreach (var (start, length, text) in edits)
        {
            parts.Add(body[at..start]);
            parts.Add(text);
            at = start + length;
        }
        parts.Add(body[at..]);
        return parts;
    }
}
