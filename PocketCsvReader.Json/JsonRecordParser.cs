using System.Buffers;
using System.Text;

namespace PocketCsvReader.Json;

internal ref struct JsonRecordParser
{
    private static readonly SearchValues<char> StringSpecialCharacters = SearchValues.Create(
        "\u0000\u0001\u0002\u0003\u0004\u0005\u0006\u0007\u0008\u0009\u000A\u000B\u000C\u000D\u000E\u000F" +
        "\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001A\u001B\u001C\u001D\u001E\u001F\"\\");
    private static readonly char[] StandardWhitespace = [' ', '\t', '\r', '\n'];
    private readonly ReadOnlySpan<char> _json;
    private readonly char[] _whitespaces;
    private readonly bool _allowComments;
    private readonly bool _allowTrailingCommas;
    private readonly JsonFieldBuffer? _fieldBuffer;
    private readonly bool _collectFields;
    private readonly int _maximumDepth;
    private int _position;

    private JsonRecordParser(
        ReadOnlySpan<char> json,
        char[] whitespaces,
        bool allowComments = false,
        bool allowTrailingCommas = false,
        JsonFieldBuffer? fieldBuffer = null,
        bool collectFields = true)
    {
        _json = json;
        _allowComments = allowComments;
        _allowTrailingCommas = allowTrailingCommas;
        _whitespaces = whitespaces;
        _fieldBuffer = fieldBuffer;
        _collectFields = collectFields;
        _maximumDepth = collectFields ? int.MaxValue : 128;
    }

    public static FieldSpan[] Parse(
        ReadOnlySpan<char> json,
        char[] whitespaces,
        bool allowComments = false,
        bool allowTrailingCommas = false,
        JsonFieldBuffer? buffer = null)
    {
        var parser = new JsonRecordParser(json, whitespaces, allowComments, allowTrailingCommas, buffer);
        return parser.ParseRoot(buffer);
    }

    internal static FieldSpan[] ParseTableRow(
        ReadOnlySpan<char> json, bool allowComments, bool allowTrailingCommas, JsonFieldBuffer buffer)
    {
        var parser = new JsonRecordParser(json, StandardWhitespace, allowComments, allowTrailingCommas, buffer);
        var scratch = buffer.Scratch;
        try
        {
            parser.Expect('[');
            var started = false;
            while (parser.MoveNextContainerItem(']', ref started))
                scratch.Add(parser.ParseValue(allowObject: true, allowCompositeArrayItems: true, depth: 1));
            return buffer.Complete();
        }
        finally
        {
            scratch.Clear();
        }
    }

    internal static string DecodeString(ReadOnlySpan<char> quotedValue, JsonFieldBuffer buffer)
    {
        var parser = new JsonRecordParser(quotedValue, [], fieldBuffer: buffer);
        var value = parser.ParseString();
        return value.Decoded ?? quotedValue.Slice(value.Span.Start, value.Span.Length).ToString();
    }

    // Called on a string token already validated by the record parser.
    internal static int DecodeEscapedString(ReadOnlySpan<char> raw, Span<char> destination)
    {
        var parser = new JsonRecordParser(raw, StandardWhitespace);
        var written = 0;
        while (!parser.IsEnd)
        {
            var remainder = raw[parser._position..];
            var escape = remainder.IndexOf('\\');
            if (escape < 0)
            {
                remainder.CopyTo(destination[written..]);
                return written + remainder.Length;
            }

            remainder[..escape].CopyTo(destination[written..]);
            written += escape;
            parser._position += escape + 1;
            destination[written++] = parser.ReadEscape(out var trailing);
            if (trailing is { } surrogate)
                destination[written++] = surrogate;
        }

        return written;
    }

    public static FieldSpan[] ParseStableObjectValues(
        ReadOnlySpan<char> json,
        char[] whitespaces,
        StableJsonShape shape,
        FieldSpan[] fields,
        bool allowComments = false,
        bool allowTrailingCommas = false)
    {
        ArgumentNullException.ThrowIfNull(shape);
        ArgumentNullException.ThrowIfNull(fields);
        var parser = new JsonRecordParser(json, whitespaces, allowComments, allowTrailingCommas);
        parser.SkipWhitespace();
        if (parser.Current != '{')
            throw new InvalidDataException("A stable-shape JSON value must be an object.");

        parser.ParseStableObject(shape, fields);
        parser.SkipWhitespace();
        if (!parser.IsEnd)
            throw new InvalidDataException($"Unexpected character '{parser.Current}' at position {parser._position}.");
        return fields;
    }

    public static StableJsonShape CreateStableShape(ReadOnlySpan<char> json, FieldSpan[] fields)
        => StableJsonShape.CreateObject(json, fields);

    private void ParseStableObject(StableJsonShape shape, FieldSpan[] fields)
    {
        var expectedPropertyCount = shape.Children.Length;
        if (fields.Length != expectedPropertyCount)
            throw new InvalidOperationException("The stable-shape field buffer does not match the object shape.");

        Expect('{');
        SkipWhitespace();
        if (Current == '}')
        {
            _position++;
            if (expectedPropertyCount != 0)
                throw PropertyCountChanged(expectedPropertyCount, 0);
            return;
        }

        var ordinal = 0;
        while (true)
        {
            if (ordinal >= expectedPropertyCount)
                throw PropertyCountChanged(expectedPropertyCount, ordinal + 1);

            _ = SkipString();
            SkipWhitespace();
            Expect(':');
            SkipWhitespace();
            fields[ordinal] = ParseStableValue(shape.Children[ordinal], fields[ordinal].Children);
            ordinal++;

            SkipWhitespace();
            if (Current != '}')
            {
                Expect(',');
                SkipWhitespace();
                if (!_allowTrailingCommas || Current != '}')
                    continue;
            }

            _position++;
            if (ordinal != expectedPropertyCount)
                throw PropertyCountChanged(expectedPropertyCount, ordinal);
            return;
        }
    }

    private FieldSpan ParseStableValue(StableJsonShape shape, FieldSpan[]? fields)
    {
        if (shape.Kind == StableJsonShapeKind.Object)
        {
            if (Current != '{')
                throw StructureChanged("object");
            var start = _position;
            ParseStableObject(shape, RequireStableFields(shape, fields));
            return new FieldSpan(CompletedSpan(start, _position - start), default, fields);
        }

        if (shape.Kind == StableJsonShapeKind.Array)
        {
            if (Current != '[')
                throw StructureChanged("array");
            return ParseStableArray(shape, RequireStableFields(shape, fields));
        }

        if (Current is '{' or '[')
            throw StructureChanged("scalar");
        return ParseValue(allowObject: false, allowCompositeArrayItems: false);
    }

    private FieldSpan ParseStableArray(StableJsonShape shape, FieldSpan[] fields)
    {
        var start = _position;
        var expectedItemCount = shape.Children.Length;
        if (fields.Length != expectedItemCount)
            throw new InvalidOperationException("The stable-shape field buffer does not match the array shape.");

        Expect('[');
        SkipWhitespace();
        if (Current == ']')
        {
            _position++;
            if (expectedItemCount != 0)
                throw ArrayItemCountChanged(expectedItemCount, 0);
            return new FieldSpan(CompletedSpan(start, _position - start), default, fields);
        }

        var ordinal = 0;
        while (true)
        {
            if (ordinal >= expectedItemCount)
                throw ArrayItemCountChanged(expectedItemCount, ordinal + 1);

            fields[ordinal] = ParseStableValue(shape.Children[ordinal], fields[ordinal].Children);
            ordinal++;
            SkipWhitespace();
            if (Current != ']')
            {
                Expect(',');
                SkipWhitespace();
                if (!_allowTrailingCommas || Current != ']')
                    continue;
            }

            _position++;
            if (ordinal != expectedItemCount)
                throw ArrayItemCountChanged(expectedItemCount, ordinal);
            return new FieldSpan(CompletedSpan(start, _position - start), default, fields);
        }
    }

    private static FieldSpan[] RequireStableFields(StableJsonShape shape, FieldSpan[]? fields)
        => fields is not null && fields.Length == shape.Children.Length
            ? fields
            : throw new InvalidOperationException("The stable-shape child buffer does not match the JSON shape.");

    private InvalidDataException StructureChanged(string expected)
        => new($"Stable JSON structure expected a {expected} value at position {_position}.");

    private static InvalidDataException PropertyCountChanged(int expected, int actual)
        => new($"Stable-shape object property count changed from {expected} to {actual}.");

    private static InvalidDataException ArrayItemCountChanged(int expected, int actual)
        => new($"Stable-shape array item count changed from {expected} to {actual}.");

    public static void MaterializeProjectedValues(
        ReadOnlySpan<char> json,
        char[] whitespaces,
        FieldSpan[] fields,
        bool allowComments = false,
        bool allowTrailingCommas = false)
    {
        for (var ordinal = 0; ordinal < fields.Length; ordinal++)
        {
            var field = fields[ordinal];
            if (field.Value.IsNull) continue;
            var valueStart = field.Value.WasQuoted
                ? field.Value.Start - 1
                : field.Value.Start;
            var isComposite = !field.Value.WasQuoted
                && json[valueStart] is '{' or '[';
            if (!field.Value.IsEscaped && !isComposite)
                continue;

            var parser = new JsonRecordParser(json, whitespaces, allowComments, allowTrailingCommas)
            {
                _position = valueStart
            };
            var materialized = parser.ParseValue(allowObject: true, allowCompositeArrayItems: true);
            var expectedEnd = field.Value.Start
                + field.Value.Length
                + (field.Value.WasQuoted ? 1 : 0);
            if (parser._position != expectedEnd)
                throw new InvalidDataException($"Unexpected character at position {parser._position}.");

            fields[ordinal] = materialized with
            {
                Label = field.Label,
                DecodedLabel = field.DecodedLabel
            };
        }
    }

    private FieldSpan[] ParseRoot(JsonFieldBuffer? buffer)
    {
        var scratch = buffer?.Scratch;
        scratch?.Clear();
        try
        {
            SkipWhitespace();
            FieldSpan[]? fields = null;
            if (scratch is null)
            {
                fields = Current == '{'
                    ? ParseObject()
                    : [ParseValue(allowObject: false, allowCompositeArrayItems: true)];
            }
            else if (Current == '{')
            {
                ParseObjectFields(scratch);
            }
            else
            {
                scratch.Add(ParseValue(allowObject: false, allowCompositeArrayItems: true));
            }

            SkipWhitespace();
            if (!IsEnd)
                throw new InvalidDataException($"Unexpected character '{Current}' at position {_position}.");
            return buffer is null ? fields! : buffer.Complete();
        }
        finally
        {
            // Release decoded strings and nested metadata after success or failure.
            scratch?.Clear();
        }
    }

    // Walks values with the same grammar as Parse, without collecting FieldSpan trees.
    internal static Elements Enumerate(ReadOnlySpan<char> json, bool properties = false)
        => new(json, properties);

    internal static void ValidateValue(ReadOnlySpan<char> json)
    {
        var parser = new JsonRecordParser(json, StandardWhitespace, collectFields: false);
        parser.SkipWhitespace();
        parser.ParseValue(allowObject: true, allowCompositeArrayItems: true);
        parser.ExpectEndOfValue();
    }

    private void ExpectEndOfValue()
    {
        SkipWhitespace();
        if (!IsEnd)
            throw new InvalidDataException($"Unexpected JSON content at position {_position}.");
    }

    private bool MoveNextContainerItem(char close, ref bool started)
    {
        SkipWhitespace();
        if (started && Current != close)
        {
            Expect(',');
            SkipWhitespace();
            if (!_allowTrailingCommas)
                return true;
        }

        if (Current == close)
        {
            _position++;
            return false;
        }

        started = true;
        return true;
    }

    private ParsedString ReadPropertyLabel(bool materialize)
    {
        var label = materialize ? ParseString() : SkipString();
        SkipWhitespace();
        Expect(':');
        SkipWhitespace();
        return label;
    }

    internal ref struct Elements
    {
        private readonly bool _properties;
        private readonly char _close;
        private JsonRecordParser _parser;
        private bool _started;
        private bool _ended;

        public Elements(ReadOnlySpan<char> json, bool properties)
        {
            _parser = new JsonRecordParser(json, StandardWhitespace, collectFields: false);
            _properties = properties;
            _close = properties ? '}' : ']';
            _parser.SkipWhitespace();
            _parser.Expect(properties ? '{' : '[');
        }

        public ReadOnlySpan<char> Name { get; private set; }
        public ReadOnlySpan<char> Value { get; private set; }
        public int ValueStart { get; private set; }

        public bool MoveNext()
        {
            if (_ended)
                return false;
            if (!_parser.MoveNextContainerItem(_close, ref _started))
            {
                _parser.ExpectEndOfValue();
                _ended = true;
                return false;
            }

            if (_properties)
            {
                var label = _parser.ReadPropertyLabel(materialize: false).Span;
                Name = _parser._json.Slice(label.Start - 1, label.Length + 2);
            }

            ValueStart = _parser._position;
            _parser.ParseValue(allowObject: true, allowCompositeArrayItems: true);
            Value = _parser._json[ValueStart.._parser._position];
            return true;
        }
    }

    private FieldSpan[] ParseObject(int depth = 0)
    {
        var fields = ParseObjectFields(null, depth);
        return fields is null ? [] : [.. fields];
    }

    private List<FieldSpan>? ParseObjectFields(List<FieldSpan>? fields, int depth = 0)
    {
        Expect('{');
        var started = false;
        if (!MoveNextContainerItem('}', ref started))
            return fields;

        if (_collectFields)
            fields ??= new List<FieldSpan>();
        do
        {
            var label = ReadPropertyLabel(_collectFields);
            var value = ParseValue(allowObject: true, allowCompositeArrayItems: true, depth);
            fields?.Add(value with { Label = label.Span, DecodedLabel = label.Decoded });
        }
        while (MoveNextContainerItem('}', ref started));
        return fields;
    }

    private FieldSpan ParseValue(bool allowObject, bool allowCompositeArrayItems, int depth = 0)
    {
        if (depth >= _maximumDepth)
            throw new InvalidDataException($"JSON nesting exceeds {_maximumDepth} levels at position {_position}.");

        if (Current == '"')
        {
            // Validate every escape now; decoded storage is created by value access.
            var value = SkipString();
            return new FieldSpan(value.Span, default);
        }

        if (Current == '{')
        {
            if (!allowObject)
                throw new InvalidDataException("Objects are not supported in this array.");

            var start = _position;
            var children = ParseObject(depth + 1);
            return new FieldSpan(CompletedSpan(start, _position - start), default, children);
        }

        if (Current == '[')
            return ParseArray(allowCompositeArrayItems, depth + 1);

        return Current switch
        {
            't' => ParseLiteral("true"),
            'f' => ParseLiteral("false"),
            'n' => ParseLiteral("null", isNull: true),
            '-' => ParseNumber(),
            >= '0' and <= '9' => ParseNumber(),
            _ => throw new InvalidDataException($"A JSON value was expected at position {_position}.")
        };
    }

    private FieldSpan ParseLiteral(string literal, bool isNull = false)
    {
        var start = _position;
        if (_json.Length - start < literal.Length
            || !_json.Slice(start, literal.Length).SequenceEqual(literal))
        {
            throw new InvalidDataException($"Invalid JSON literal at position {start}.");
        }

        _position += literal.Length;
        return new FieldSpan(CompletedSpan(start, literal.Length, isNull: isNull), default);
    }

    private FieldSpan ParseNumber()
    {
        var start = _position;
        if (Current == '-')
            _position++;

        ParseIntegerPart();
        ParseFraction();
        ParseExponent();

        return new FieldSpan(CompletedSpan(start, _position - start), default);
    }

    private void ParseIntegerPart()
    {
        if (Current == '0')
        {
            _position++;
            if (IsDigit(Current))
                throw new InvalidDataException($"A JSON number cannot contain a leading zero at position {_position}.");
            return;
        }

        if (!IsNonZeroDigit(Current))
            throw new InvalidDataException($"A digit was expected at position {_position}.");
        SkipDigits();
    }

    private void ParseFraction()
    {
        if (Current != '.')
            return;
        _position++;
        ParseRequiredDigits("fractional");
    }

    private void ParseExponent()
    {
        if (Current is not ('e' or 'E'))
            return;
        _position++;
        if (Current is '+' or '-')
            _position++;
        ParseRequiredDigits("exponent");
    }

    private void ParseRequiredDigits(string component)
    {
        if (!IsDigit(Current))
            throw new InvalidDataException($"A {component} digit was expected at position {_position}.");
        SkipDigits();
    }

    private void SkipDigits()
    {
        while (IsDigit(Current))
            _position++;
    }

    private FieldSpan ParseArray(bool allowCompositeItems, int depth)
    {
        var start = _position;
        Expect('[');
        var started = false;
        var children = _collectFields ? new List<FieldSpan>() : null;
        while (MoveNextContainerItem(']', ref started))
        {
            if (!allowCompositeItems && Current is '[' or '{')
                throw new InvalidDataException("Nested arrays and object array elements are not supported.");

            var item = ParseValue(allowObject: allowCompositeItems, allowCompositeArrayItems: allowCompositeItems, depth);
            children?.Add(item);
        }

        return new FieldSpan(CompletedSpan(start, _position - start), default, children is null ? [] : [.. children]);
    }

    private ParsedString ParseString()
    {
        Expect('"');
        var start = _position;
        var segmentStart = start;
        StringBuilder? decoded = null;

        while (!IsEnd)
        {
            if (Current == '\\')
            {
                decoded ??= _fieldBuffer?.GetStringBuilder() ?? new StringBuilder();
                decoded.Append(_json.Slice(segmentStart, _position - segmentStart));
                _position++;
                decoded.Append(ReadEscape(out var trailing));
                if (trailing is { } surrogate)
                    decoded.Append(surrogate);
                segmentStart = _position;
                continue;
            }

            if (Current == '"')
            {
                var length = _position - start;
                decoded?.Append(_json.Slice(segmentStart, _position - segmentStart));
                _position++;
                var span = CompletedSpan(start, length, wasQuoted: true, isEscaped: decoded is not null);
                return new ParsedString(span, decoded?.ToString());
            }

            if (Current < ' ')
                throw new InvalidDataException($"Unescaped control character at position {_position}.");
            _position++;
        }

        throw new InvalidDataException("Unterminated JSON string.");
    }

    private ParsedString SkipString()
    {
        Expect('"');
        var start = _position;
        var escaped = false;

        while (!IsEnd)
        {
            var specialOffset = _json[_position..].IndexOfAny(StringSpecialCharacters);
            if (specialOffset < 0)
                break;
            _position += specialOffset;

            if (Current == '\\')
            {
                escaped = true;
                _position++;
                SkipEscape();
                continue;
            }

            if (Current == '"')
            {
                var length = _position - start;
                _position++;
                return new ParsedString(
                    CompletedSpan(start, length, wasQuoted: true, isEscaped: escaped),
                    null);
            }

            throw new InvalidDataException($"Unescaped control character at position {_position}.");
        }

        throw new InvalidDataException("Unterminated JSON string.");
    }

    private void SkipEscape()
    {
        if (IsEnd)
            throw new InvalidDataException("Incomplete JSON escape sequence.");

        if (Current is '"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't')
        {
            _position++;
            return;
        }

        if (Current != 'u')
            throw new InvalidDataException($"Invalid JSON escape character '{Current}' at position {_position}.");

        var codeUnit = ParseHexQuad(_position + 1);
        _position += 5;
        if (char.IsLowSurrogate(codeUnit))
            throw new InvalidDataException("A low surrogate must follow a high surrogate.");
        if (!char.IsHighSurrogate(codeUnit))
            return;

        if (_position + 6 > _json.Length || _json[_position] != '\\' || _json[_position + 1] != 'u')
            throw new InvalidDataException("A high surrogate must be followed by a Unicode low-surrogate escape.");
        var lowSurrogate = ParseHexQuad(_position + 2);
        if (!char.IsLowSurrogate(lowSurrogate))
            throw new InvalidDataException("A high surrogate must be followed by a low surrogate.");
        _position += 6;
    }

    private char ReadEscape(out char? trailing)
    {
        trailing = null;
        if (IsEnd)
            throw new InvalidDataException("Incomplete JSON escape sequence.");

        if (Current == 'u')
            return ReadUnicodeEscape(out trailing);

        var escaped = Current switch
        {
            '"' or '\\' or '/' => Current,
            'b' => '\b',
            'f' => '\f',
            'n' => '\n',
            'r' => '\r',
            't' => '\t',
            _ => throw new InvalidDataException($"Invalid JSON escape character '{Current}' at position {_position}."),
        };
        _position++;
        return escaped;
    }

    private char ReadUnicodeEscape(out char? trailing)
    {
        trailing = null;
        var codeUnit = ParseHexQuad(_position + 1);
        _position += 5;

        if (char.IsLowSurrogate(codeUnit))
            throw new InvalidDataException("A low surrogate must follow a high surrogate.");

        if (!char.IsHighSurrogate(codeUnit))
            return codeUnit;

        if (_position + 6 > _json.Length
            || _json[_position] != '\\'
            || _json[_position + 1] != 'u')
        {
            throw new InvalidDataException("A high surrogate must be followed by a Unicode low-surrogate escape.");
        }

        var lowSurrogate = ParseHexQuad(_position + 2);
        if (!char.IsLowSurrogate(lowSurrogate))
            throw new InvalidDataException("A high surrogate must be followed by a low surrogate.");

        _position += 6;
        trailing = lowSurrogate;
        return codeUnit;
    }

    private char ParseHexQuad(int start)
    {
        if (start + 4 > _json.Length)
            throw new InvalidDataException($"Incomplete Unicode escape sequence at position {start - 1}.");

        var value = 0;
        for (var index = start; index < start + 4; index++)
        {
            var digit = HexValue(_json[index]);
            if (digit < 0)
                throw new InvalidDataException($"Invalid hexadecimal digit at position {index}.");
            value = (value << 4) | digit;
        }
        return (char)value;
    }

    private static int HexValue(char value)
        => value switch
        {
            >= '0' and <= '9' => value - '0',
            >= 'a' and <= 'f' => value - 'a' + 10,
            >= 'A' and <= 'F' => value - 'A' + 10,
            _ => -1
        };

    private static bool IsDigit(char value)
        => value is >= '0' and <= '9';

    private static bool IsNonZeroDigit(char value)
        => value is >= '1' and <= '9';

    private void SkipWhitespace()
    {
        var comments = default(JsonCommentScanner);
        while (!IsEnd)
        {
            if (_allowComments && comments.TryConsume(Current, _position))
                _position++;
            else if (IsJsonWhitespace(Current))
                _position++;
            else
                break;
        }
        if (_allowComments) comments.CompleteAtEof();
    }

    private bool IsJsonWhitespace(char value)
        => Array.IndexOf(_whitespaces, value) >= 0;

    private void Expect(char expected)
    {
        if (IsEnd || Current != expected)
            throw new InvalidDataException($"Expected '{expected}' at position {_position}.");
        _position++;
    }

    private char Current => IsEnd ? '\0' : _json[_position];
    private bool IsEnd => _position >= _json.Length;

    private static SpanInfo CompletedSpan(int start, int length, bool wasQuoted = false, bool isEscaped = false, bool isNull = false)
        => new(start, length, wasQuoted, isEscaped, IsStarted: true, IsComplete: true, IsNull: isNull);

    private readonly record struct ParsedString(SpanInfo Span, string? Decoded);
}

internal enum StableJsonShapeKind
{
    Scalar,
    Object,
    Array
}

internal sealed class StableJsonShape
{
    private static readonly StableJsonShape Scalar = new(StableJsonShapeKind.Scalar, []);

    public StableJsonShapeKind Kind { get; }
    public StableJsonShape[] Children { get; }

    private StableJsonShape(StableJsonShapeKind kind, StableJsonShape[] children)
    {
        Kind = kind;
        Children = children;
    }

    public static StableJsonShape CreateObject(ReadOnlySpan<char> json, FieldSpan[] fields)
        => new(StableJsonShapeKind.Object, CreateChildren(json, fields));

    private static StableJsonShape[] CreateChildren(ReadOnlySpan<char> json, FieldSpan[] fields)
    {
        var children = new StableJsonShape[fields.Length];
        for (var ordinal = 0; ordinal < fields.Length; ordinal++)
            children[ordinal] = Create(json, fields[ordinal]);
        return children;
    }

    private static StableJsonShape Create(ReadOnlySpan<char> json, FieldSpan field)
    {
        if (field.Children is null || field.Value.WasQuoted)
            return Scalar;

        return json[field.Value.Start] switch
        {
            '{' => new StableJsonShape(
                StableJsonShapeKind.Object,
                CreateChildren(json, field.Children)),
            '[' => new StableJsonShape(
                StableJsonShapeKind.Array,
                CreateChildren(json, field.Children)),
            _ => Scalar
        };
    }

    public FieldSpan[] CreateFieldBuffer()
    {
        var fields = new FieldSpan[Children.Length];
        for (var ordinal = 0; ordinal < fields.Length; ordinal++)
        {
            var childShape = Children[ordinal];
            if (childShape.Kind != StableJsonShapeKind.Scalar)
                fields[ordinal] = new FieldSpan(default, default, childShape.CreateFieldBuffer());
        }
        return fields;
    }
}
