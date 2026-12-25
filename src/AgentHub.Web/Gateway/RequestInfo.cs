using System.Buffers;
using System.Text;
using System.Text.Json;
using AgentHub.Core.Data;

namespace AgentHub.Web.Gateway;

/// <summary>What the gateway reads from a request body. Everything else goes through untouched.</summary>
internal sealed class RequestInfo
{
    /// <summary>What OpenAI's image tool uses when the request names none (its API reference, December 2026).</summary>
    public const string DefaultImageModel = "gpt-image-2.6-sunburst";
    private const int MaxExtraModels = 16, MaxNameBytes = 1200;

    private long _modelStart, _modelLength, _objectStart, _usageStart, _usageLength;
    private (long Start, long Length, bool HasMembers, bool IsObject)? _streamOptions;
    private bool _usageGiven;

    public string? Model { get; private set; }
    /// <summary>Other models the request can bill: Anthropic's advisor tool and refusal fallbacks, OpenAI's image tool.</summary>
    public List<string> ExtraModels { get; } = [];
    /// <summary>The model of OpenAI's image tool, when the request offers that tool.</summary>
    public string? ImageModel { get; private set; }
    public bool Stream { get; private set; }
    public bool Background { get; private set; }
    /// <summary>Bytes of text in the body without images and other encoded blobs; for estimates only.</summary>
    public long TextBytes { get; private set; }

    private enum Field { Other, Model, Stream, Background, StreamOptions }

    private static readonly string[] Watched = ["", "model", "stream", "background", "stream_options"];

    /// <exception cref="JsonException">
    /// Not one JSON object, or a field the gateway decides on is malformed, given twice or spelled in another case.
    /// </exception>
    public static RequestInfo Read(ReadOnlySequence<byte> json, ProviderKind provider)
    {
        var info = new RequestInfo();
        var r = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 1000 });
        if (!r.Read() || r.TokenType != JsonTokenType.StartObject) throw new JsonException("Expected an object.");
        info._objectStart = r.BytesConsumed;

        var field = Field.Other;
        var seen = new bool[Watched.Length];
        bool blob = false, usageFlag = false, inInput = false;
        var tools = new ToolModels(info);
        while (r.Read())
        {
            var type = r.TokenType;
            if (type == JsonTokenType.PropertyName)
            {
                if (r.CurrentDepth == 1)
                {
                    field = Watch(ref r, Watched, out var name);
                    if (field != Field.Other && seen[(int)field]) throw new JsonException("Given twice."); // parsers disagree on which one wins
                    seen[(int)field] = true;
                    inInput = provider == ProviderKind.OpenAI && name == "input";
                    if (provider != ProviderKind.Gemini && IsAny(name, "tools") || provider == ProviderKind.Anthropic && IsAny(name, "fallbacks")) tools.Expect();
                }
                // Codex sends its tools as an item of the input.
                else if (inInput && r.CurrentDepth == 3 && !tools.Inside && r.ValueTextEquals("tools"u8)) tools.Expect();
                else if (tools.Inside) tools.Property(ref r);
                else if (field == Field.StreamOptions && r.CurrentDepth == 2)
                {
                    info._streamOptions = info._streamOptions!.Value with { HasMembers = true };
                    usageFlag = Watch(ref r, UsageFlag, out _) != Field.Other;
                    if (usageFlag && info._usageGiven) throw new JsonException("Given twice.");
                }
                blob = r.ValueTextEquals("data"u8) || r.ValueTextEquals("signature"u8) || r.ValueTextEquals("encrypted_content"u8) || r.ValueTextEquals("file_data"u8);
                continue;
            }
            if (type == JsonTokenType.String && !blob && !StartsWithData(ref r)) info.TextBytes += Length(ref r);
            tools.Value(ref r);

            if (usageFlag)
            {
                (usageFlag, info._usageGiven) = (false, true);
                Flag(type);
                if (type != JsonTokenType.True) (info._usageStart, info._usageLength) = Place(ref r);
            }
            if (r.CurrentDepth != 1) continue;
            switch (field)
            {
                case Field.Model:
                    if (type != JsonTokenType.String) throw new JsonException("model must be a string.");
                    info.Model = Name(ref r);
                    (info._modelStart, info._modelLength) = Place(ref r);
                    break;
                case Field.Stream: info.Stream = Flag(type); break;
                case Field.Background: info.Background = Flag(type); break;
                case Field.StreamOptions:
                    if (type == JsonTokenType.EndObject) break;
                    if (type is not (JsonTokenType.StartObject or JsonTokenType.Null)) throw new JsonException("stream_options must be an object.");
                    var (start, length) = Place(ref r);
                    info._streamOptions = (start, length, false, type == JsonTokenType.StartObject);
                    break;
            }
        }
        return info;
    }

    private static readonly string[] UsageFlag = ["", "include_usage"];

    /// <summary>
    /// Some services read field names without regard to case, so a variant could say something else than what was
    /// checked here. The long s and the Kelvin sign fold to ASCII letters in Go's parser.
    /// </summary>
    private static Field Watch(ref Utf8JsonReader r, string[] names, out string name)
    {
        name = "";
        if (Length(ref r) > 100) return Field.Other; // longer than any of them, even fully escaped
        name = r.GetString()!;
        for (var i = 1; i < names.Length; i++)
        {
            if (name == names[i]) return (Field)i;
            if (IsAny(name, names[i])) throw new JsonException("Wrong case.");
        }
        return Field.Other;
    }

    private static bool IsAny(string name, string wanted) =>
        name.Length == wanted.Length && name.Replace('\u017F', 's').Replace('\u212A', 'k').Equals(wanted, StringComparison.OrdinalIgnoreCase);

    /// <summary>A lenient service might take "true" or 1 for true, and then we would have read it wrongly.</summary>
    private static bool Flag(JsonTokenType type) => type switch
    {
        JsonTokenType.True => true,
        JsonTokenType.False or JsonTokenType.Null => false,
        _ => throw new JsonException("Must be true or false."),
    };

    private static long Length(ref Utf8JsonReader r) => r.HasValueSequence ? r.ValueSequence.Length : r.ValueSpan.Length;

    private static (long Start, long Length) Place(ref Utf8JsonReader r) => (r.TokenStartIndex, r.BytesConsumed - r.TokenStartIndex);

    private static string Name(ref Utf8JsonReader r) => Length(ref r) <= MaxNameBytes ? r.GetString()! : throw new JsonException("Model name too long.");

    private static bool StartsWithData(ref Utf8JsonReader r)
    {
        if (!r.HasValueSequence) return r.ValueSpan.StartsWith("data:"u8);
        if (r.ValueSequence.Length < 5) return false;
        Span<byte> head = stackalloc byte[5];
        r.ValueSequence.Slice(0, 5).CopyTo(head);
        return head.SequenceEqual("data:"u8);
    }

    /// <summary>Collects the models named inside a list of tools (or fallbacks), at any depth but not in JSON schemas.</summary>
    private struct ToolModels(RequestInfo info)
    {
        private enum Next { Nothing, List, Model, Type, Schema }

        private readonly Stack<(bool IsImage, string? Model)> _objects = new();
        private Next _next;
        private int _list = -1, _schema = -1; // depth where each began

        public readonly bool Inside => _list >= 0;
        public void Expect() => _next = Next.List;

        public void Property(ref Utf8JsonReader r)
        {
            _next = _schema >= 0 || Length(ref r) > 100 ? Next.Nothing
                : IsAny(r.GetString()!, "model") ? Next.Model
                : r.ValueTextEquals("type"u8) ? Next.Type
                : r.ValueTextEquals("parameters"u8) || r.ValueTextEquals("input_schema"u8) || r.ValueTextEquals("output_schema"u8) || r.ValueTextEquals("schema"u8) ? Next.Schema
                : Next.Nothing;
        }

        public void Value(ref Utf8JsonReader r)
        {
            var next = _next;
            _next = Next.Nothing;
            var starts = r.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray;
            if (_list < 0)
            {
                if (next == Next.List && starts) _list = r.CurrentDepth;
                return;
            }
            if (_schema >= 0)
            {
                if (r.CurrentDepth == _schema) _schema = -1; // its closing bracket
                return;
            }
            if (next == Next.Schema && starts) { _schema = r.CurrentDepth; return; }

            switch (r.TokenType)
            {
                case JsonTokenType.StartObject:
                    _objects.Push(default);
                    break;
                case JsonTokenType.EndObject when _objects.TryPop(out var o) && o.IsImage:
                    if (o.Model is null) info.AddModel(DefaultImageModel);
                    info.ImageModel ??= o.Model ?? DefaultImageModel;
                    break;
                case JsonTokenType.String when next == Next.Model:
                    var model = Name(ref r);
                    info.AddModel(model);
                    if (_objects.TryPop(out var owner)) _objects.Push(owner with { Model = model });
                    break;
                case JsonTokenType.String when next == Next.Type && r.ValueTextEquals("image_generation"u8):
                    if (_objects.TryPop(out var tool)) _objects.Push(tool with { IsImage = true });
                    break;
            }
            if (r.CurrentDepth == _list) _list = -1; // its closing bracket
        }
    }

    private void AddModel(string model)
    {
        if (model.Length == 0 || ExtraModels.Contains(model, StringComparer.OrdinalIgnoreCase)) return;
        if (ExtraModels.Count == MaxExtraModels) throw new JsonException("Too many models.");
        ExtraModels.Add(model);
    }

    /// <summary>The body with the model renamed and/or usage reporting switched on; null when nothing changes.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>>? Rewrite(ReadOnlySequence<byte> body, string? newModel, bool askForUsage)
    {
        var edits = new List<(long Start, long Length, byte[] Text)>();
        if (newModel is not null && Model is not null) edits.Add((_modelStart, _modelLength, JsonSerializer.SerializeToUtf8Bytes(newModel)));
        if (askForUsage && _usageLength > 0) edits.Add((_usageStart, _usageLength, "true"u8.ToArray()));
        else if (askForUsage && !_usageGiven)
            edits.Add(_streamOptions switch
            {
                null => (_objectStart, 0, "\"stream_options\":{\"include_usage\":true},"u8.ToArray()),
                { IsObject: true } o => (o.Start + 1, 0, o.HasMembers ? "\"include_usage\":true,"u8.ToArray() : "\"include_usage\":true"u8.ToArray()),
                { } o => (o.Start, o.Length, "{\"include_usage\":true}"u8.ToArray()),
            });
        if (edits.Count == 0) return null;

        edits.Sort((a, b) => a.Start.CompareTo(b.Start));
        var parts = new List<ReadOnlyMemory<byte>>();
        long at = 0;
        foreach (var (start, length, text) in edits)
        {
            Keep(body.Slice(at, start - at));
            parts.Add(text);
            at = start + length;
        }
        Keep(body.Slice(at));
        return parts;

        void Keep(ReadOnlySequence<byte> bytes) { foreach (var part in bytes) parts.Add(part); }
    }
}
