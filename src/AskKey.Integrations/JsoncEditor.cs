using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AskKey.Integrations;

/// <summary>
/// Lossless JSON/JSONC member editor: untouched bytes stay exactly as written.
/// Only the value of one member (or a newly inserted member) is replaced.
/// </summary>
internal sealed class JsoncEditor
{
    private readonly byte[] _bytes;
    private readonly Node _root;
    private readonly bool _allowJsonc;
    private readonly int _bom;
    private int _position;

    private JsoncEditor(byte[] bytes, bool allowJsonc)
    {
        _bytes = bytes;
        _allowJsonc = allowJsonc;
        _bom = bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0;
        _position = _bom;
        SkipTrivia();
        _root = ParseValue();
        SkipTrivia();
        if (_position != bytes.Length) Fail();
        if (_root.Kind != Kind.Object) Fail();
    }

    public JsonNode RootValue => _root.Value!;

    public static JsoncEditor Parse(byte[] bytes, bool allowJsonc)
        => new(bytes, allowJsonc);

    public JsonObject? Object(JsonObject? current, string key)
        => current is not null && current.TryGetPropertyValue(key, out var node) ? node as JsonObject : null;

    public static JsonNode? Value(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var value)) return null;
        return value;
    }

    public static bool Has(JsonObject obj, string key) => obj.ContainsKey(key);

    public static bool IsTrue(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    public static bool IsFalse(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<bool>(out var flag) && !flag;

    public static bool IsString(JsonNode? node, string expected)
        => node is JsonValue value && value.TryGetValue<string>(out var text) && text == expected;

    public byte[] SetObjectMember(string[] parentPath, string key, byte[] value)
    {
        var edits = new List<Edit>();
        var current = _root;
        var depth = 0;
        while (depth < parentPath.Length)
        {
            if (current.Kind != Kind.Object) Fail();
            var found = Find(current, parentPath[depth]);
            if (found is null) break;
            current = found.Value;
            depth++;
        }

        byte[] wrapped = EncodeObject(key, value);
        for (var index = parentPath.Length - 1; index > depth; index--)
        {
            wrapped = EncodeObject(parentPath[index], wrapped);
        }
        if (depth < parentPath.Length)
        {
            Insert(current, parentPath[depth], wrapped, edits);
        }
        else
        {
            var found = Find(current, key);
            if (found is { } property)
            {
                edits.Add(new Edit(property.Value.Start, property.Value.End - property.Value.Start, value));
            }
            else
            {
                Insert(current, key, value, edits);
            }
        }

        if (edits.Count == 0) return _bytes;
        using var output = new MemoryStream(_bytes.Length + edits.Sum(edit => edit.Bytes.Length) + 32);
        var cursor = 0;
        foreach (var edit in edits.OrderBy(edit => edit.Offset))
        {
            output.Write(_bytes, cursor, edit.Offset - cursor);
            output.Write(edit.Bytes);
            cursor = edit.Offset + edit.RemoveLength;
        }
        output.Write(_bytes, cursor, _bytes.Length - cursor);
        return output.ToArray();
    }

    private void Insert(Node container, string key, byte[] value, List<Edit> edits)
    {
        if (container.Kind != Kind.Object) Fail();
        var close = container.ClosePosition;
        var quoted = Quote(key);
        if (container.Properties.Count == 0)
        {
            var inner = Slice(container.Start + 1, close);
            if (ContainsNewline(inner))
            {
                edits.Add(new Edit(close, 0, Encoding.UTF8.GetBytes($"\n  {quoted}: {Encoding.UTF8.GetString(value)}\n")));
            }
            else
            {
                edits.Add(new Edit(close, 0, Encoding.UTF8.GetBytes($" {quoted}: {Encoding.UTF8.GetString(value)} ")));
            }
            return;
        }

        var last = container.Properties[^1];
        var hasCommaAfterLast = last.Comma is not null;
        if (!hasCommaAfterLast)
        {
            edits.Add(new Edit(last.Value.End, 0, new[] { (byte)',' }));
        }
        var tail = Slice(last.Value.End, close);
        var lineStart = LastLineStart(tail, close);
        if (lineStart is { } insertAt)
        {
            var indent = IndentOf(container, last);
            edits.Add(new Edit(
                insertAt, 0, Encoding.UTF8.GetBytes($"{indent}{quoted}: {Encoding.UTF8.GetString(value)}\n")));
        }
        else
        {
            edits.Add(new Edit(close, 0, Encoding.UTF8.GetBytes($"{quoted}: {Encoding.UTF8.GetString(value)}")));
        }
    }

    private string IndentOf(Node container, Property last)
    {
        var lineStart = last.KeyStart;
        while (lineStart > container.Start && _bytes[lineStart - 1] is (byte)' ' or (byte)'\t') lineStart--;
        if (lineStart > container.Start && _bytes[lineStart - 1] is (byte)'\n' or (byte)'\r')
        {
            return Encoding.UTF8.GetString(_bytes, lineStart, last.KeyStart - lineStart);
        }
        return "  ";
    }

    private int? LastLineStart(ReadOnlySpan<byte> tail, int close)
    {
        var end = tail.Length;
        while (end > 0 && tail[end - 1] is (byte)' ' or (byte)'\t') end--;
        if (end > 0 && tail[end - 1] is (byte)'\n' or (byte)'\r') return close - (tail.Length - end);
        return null;
    }

    private static bool ContainsNewline(ReadOnlySpan<byte> bytes)
        => bytes.IndexOf((byte)'\n') >= 0 || bytes.IndexOf((byte)'\r') >= 0;

    private ReadOnlySpan<byte> Slice(int start, int end) => _bytes.AsSpan(start, end - start);

    private static byte[] EncodeObject(string key, byte[] value)
    {
        var keyBytes = Encoding.UTF8.GetBytes(Quote(key) + ": ");
        var result = new byte[keyBytes.Length + 2 + value.Length];
        result[0] = (byte)'{';
        keyBytes.CopyTo(result, 1);
        value.CopyTo(result, 1 + keyBytes.Length);
        result[^1] = (byte)'}';
        return result;
    }

    private static string Quote(string key)
        => JsonSerializer.Serialize(key, new JsonSerializerOptions { Encoder = global::System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    public static byte[] Encode(JsonNode? value, bool indented = true)
        => JsonSerializer.SerializeToUtf8Bytes(
            value,
            new JsonSerializerOptions
            {
                WriteIndented = indented,
                Encoder = global::System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });

    private Property? Find(Node obj, string key)
    {
        foreach (var property in obj.Properties)
        {
            if (string.Equals(property.Key, key, StringComparison.Ordinal)) return property;
        }
        return null;
    }

    private enum Kind { Object, Array, String, Scalar }

    private sealed class Node
    {
        public Kind Kind { get; init; }
        public int Start { get; init; }
        public int End { get; set; }
        public int ClosePosition { get; set; }
        public List<Property> Properties { get; } = new();
        public JsonNode? Value { get; set; }
    }

    private sealed record Property(string Key, int KeyStart, Node Value, int? Comma);

    private readonly record struct Edit(int Offset, int RemoveLength, byte[] Bytes);

    private Node ParseValue()
    {
        if (_position >= _bytes.Length) Fail();
        var b = _bytes[_position];
        if (b == (byte)'{') return ParseObject();
        if (b == (byte)'[') return ParseArray();
        if (b == (byte)'"') return ParseString();
        return ParseScalar();
    }

    private Node ParseObject()
    {
        var start = _position++;
        var node = new Node { Kind = Kind.Object, Start = start };
        var members = new JsonObject();
        SkipTrivia();
        if (Peek('}'))
        {
            var end = _position + 1;
            node.ClosePosition = _position;
            node.End = end;
            node.Value = members;
            _position = end;
            return node;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            SkipTrivia();
            if (_position >= _bytes.Length || _bytes[_position] != (byte)'"') Fail();
            var keyStart = _position;
            var key = DecodeString();
            if (!seen.Add(key)) Fail();
            SkipTrivia();
            Expect(':');
            SkipTrivia();
            var value = ParseValue();
            SkipTrivia();
            int? comma = null;
            if (Peek(','))
            {
                comma = _position++;
                SkipTrivia();
                if (Peek('}'))
                {
                    if (!_allowJsonc) Fail();
                    node.Properties.Add(new Property(key, keyStart, value, comma));
                    members[key] = value.Value?.DeepClone();
                    break;
                }
            }
            else if (Peek('}'))
            {
                node.Properties.Add(new Property(key, keyStart, value, null));
                members[key] = value.Value?.DeepClone();
                break;
            }
            else
            {
                Fail();
            }
            node.Properties.Add(new Property(key, keyStart, value, comma));
            members[key] = value.Value?.DeepClone();
        }
        if (!Peek('}')) Fail();
        node.ClosePosition = _position;
        node.End = ++_position;
        node.Value = members;
        return node;
    }

    private Node ParseArray()
    {
        var start = _position++;
        var array = new JsonArray();
        var end = start;
        SkipTrivia();
        if (Peek(']'))
        {
            end = ++_position;
            return new Node { Kind = Kind.Array, Start = start, End = end, Value = array };
        }
        while (true)
        {
            SkipTrivia();
            var value = ParseValue();
            array.Add(value.Value?.DeepClone());
            SkipTrivia();
            if (Peek(','))
            {
                _position++;
                SkipTrivia();
                if (Peek(']'))
                {
                    if (!_allowJsonc) Fail();
                    end = ++_position;
                    break;
                }
            }
            else if (Peek(']'))
            {
                end = ++_position;
                break;
            }
            else
            {
                Fail();
            }
        }
        return new Node { Kind = Kind.Array, Start = start, End = end, Value = array };
    }

    private Node ParseString()
    {
        var start = _position;
        var value = DecodeString();
        return new Node
        {
            Kind = Kind.String,
            Start = start,
            End = _position,
            Value = JsonValue.Create(value),
        };
    }

    private string DecodeString()
    {
        var start = _position;
        _position++;
        while (_position < _bytes.Length)
        {
            var b = _bytes[_position++];
            if (b == (byte)'\\')
            {
                if (_position >= _bytes.Length) Fail();
                _position++;
            }
            else if (b == (byte)'"')
            {
                try
                {
                    return JsonSerializer.Deserialize<string>(_bytes.AsSpan(start, _position - start))
                        ?? throw new JsonException();
                }
                catch (JsonException) { Fail(); }
            }
            else if (b < 0x20)
            {
                Fail();
            }
        }
        Fail();
        return "";
    }

    private Node ParseScalar()
    {
        var start = _position;
        while (_position < _bytes.Length
               && _bytes[_position] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'
                   or (byte)',' or (byte)'}' or (byte)']'))
        {
            if (!_allowJsonc && _bytes[_position] == (byte)'/') Fail();
            _position++;
        }
        if (_position == start) Fail();
        var raw = Slice(start, _position).ToArray();
        try
        {
            using var document = JsonDocument.Parse(raw);
            var element = document.RootElement;
            if (element.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                or JsonValueKind.String or JsonValueKind.Undefined) Fail();
            var bytes = Encoding.UTF8.GetBytes(element.GetRawText());
            var value = JsonNode.Parse(bytes);
            return new Node { Kind = Kind.Scalar, Start = start, End = _position, Value = value };
        }
        catch (JsonException) { Fail(); }
        throw new JsonException("invalid JSON scalar");
    }

    private void SkipTrivia()
    {
        while (_position < _bytes.Length)
        {
            var b = _bytes[_position];
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                _position++;
                continue;
            }
            if (b == (byte)'/' && _position + 1 < _bytes.Length)
            {
                if (_bytes[_position + 1] == (byte)'/')
                {
                    if (!_allowJsonc) Fail();
                    _position += 2;
                    while (_position < _bytes.Length && _bytes[_position] is not ((byte)'\n' or (byte)'\r')) _position++;
                    continue;
                }
                if (_bytes[_position + 1] == (byte)'*')
                {
                    if (!_allowJsonc) Fail();
                    _position += 2;
                    while (_position + 1 < _bytes.Length
                           && !(_bytes[_position] == (byte)'*' && _bytes[_position + 1] == (byte)'/')) _position++;
                    if (_position + 1 >= _bytes.Length) Fail();
                    _position += 2;
                    continue;
                }
            }
            break;
        }
    }

    private bool Peek(char expected) => _position < _bytes.Length && _bytes[_position] == (byte)expected;

    private void Expect(char expected)
    {
        if (!Peek(expected)) Fail();
        _position++;
    }

    private static void Fail() => throw new JsonException("invalid JSON configuration");
}
