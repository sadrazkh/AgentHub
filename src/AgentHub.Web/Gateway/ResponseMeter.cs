using System.Buffers;
using System.Text.Json;

namespace AgentHub.Web.Gateway;

/// <summary>
/// Watches response bytes as they pass and hands complete JSON messages to the parser: one per SSE event,
/// or the whole body when it is plain JSON. Never throws because of what the bytes contain.
/// </summary>
internal sealed class ResponseMeter(UsageParser parser, bool isEventStream) : IDisposable
{
    private const int MaxMessage = 32 * 1024 * 1024;

    private byte[] _line = [];   // an SSE line split across chunks
    private int _lineLength;
    private byte[] _data = [];   // "data:" of the current event, or the whole JSON body
    private int _dataLength;
    private long _dropped;
    private bool _skipEvent;

    public void Feed(ReadOnlySpan<byte> chunk)
    {
        if (!isEventStream)
        {
            if (!Append(ref _data, ref _dataLength, chunk)) _dropped += chunk.Length;
            return;
        }
        while (true)
        {
            var end = chunk.IndexOf((byte)'\n');
            if (end < 0) break;
            if (_lineLength == 0) Line(chunk[..end]);
            else
            {
                if (Append(ref _line, ref _lineLength, chunk[..end])) Line(_line.AsSpan(0, _lineLength));
                else _skipEvent = true;
                _lineLength = 0;
            }
            chunk = chunk[(end + 1)..];
        }
        if (!Append(ref _line, ref _lineLength, chunk)) { _skipEvent = true; _dropped += chunk.Length; }
    }

    /// <param name="cleanEnd">False when the reply was cut off.</param>
    public void Finish(bool cleanEnd)
    {
        if (isEventStream)
        {
            if (_lineLength > 0) Line(_line.AsSpan(0, _lineLength));
            Dispatch();
        }
        else if (_dropped > 0 || !Dispatch()) parser.AddUnreadOutput(_dropped + _dataLength);
        if (cleanEnd) parser.OnEnd();
    }

    private void Line(ReadOnlySpan<byte> line)
    {
        if (line.EndsWith("\r"u8)) line = line[..^1];
        if (line.IsEmpty)
        {
            Dispatch();
            _dataLength = 0;
            _skipEvent = false;
            return;
        }
        if (!line.StartsWith("data:"u8)) return;
        line = line[5..];
        if (line.StartsWith(" "u8)) line = line[1..];
        if (_dataLength > 0) Append(ref _data, ref _dataLength, "\n"u8);
        if (!Append(ref _data, ref _dataLength, line)) _skipEvent = true;
    }

    private bool Dispatch()
    {
        if (_skipEvent || _dataLength == 0 || _data.AsSpan(0, _dataLength).SequenceEqual("[DONE]"u8)) return false;
        try
        {
            using var json = JsonDocument.Parse(_data.AsMemory(0, _dataLength));
            parser.OnMessage(json.RootElement);
            return true;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return false; }
    }

    private static bool Append(ref byte[] buffer, ref int length, ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return true;
        if (length + bytes.Length > MaxMessage) return false;
        if (length + bytes.Length > buffer.Length)
        {
            var bigger = ArrayPool<byte>.Shared.Rent(Math.Max(4096, Math.Max(buffer.Length * 2, length + bytes.Length)));
            buffer.AsSpan(0, length).CopyTo(bigger);
            if (buffer.Length > 0) ArrayPool<byte>.Shared.Return(buffer);
            buffer = bigger;
        }
        bytes.CopyTo(buffer.AsSpan(length));
        length += bytes.Length;
        return true;
    }

    public void Dispose()
    {
        if (_line.Length > 0) ArrayPool<byte>.Shared.Return(_line);
        if (_data.Length > 0) ArrayPool<byte>.Shared.Return(_data);
        (_line, _data) = ([], []);
    }
}
