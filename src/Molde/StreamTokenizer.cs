using System.Text;
using System.Text.Json;

namespace Molde;

internal sealed class StreamTokenizer(StreamSchema schema)
{
    private const int MaxDepth = 64;
    private readonly StringBuilder _json = new();
    private readonly StringBuilder _name = new();
    private readonly Stack<Frame> _frames = new();
    private readonly List<StreamPath> _completed = [];
    private StreamPath _valuePath = StreamPath.Root;
    private StreamSchema.Rule[] _rules = [];
    private StreamSchema.StringCheck[] _stringChecks = [];
    private string _literal = "";
    private int _literalIndex;
    private int _numberStart;
    private int _safeLength;
    private long _offset;
    private char _highSurrogate;
    private bool _escapedHigh;
    private bool _readingName;
    private bool _previewString;
    private int _hexRemaining;
    private int _hexValue;
    private Token _token;
    private Escape _escape;
    private Number _number;

    public bool RootComplete { get; private set; }
    public ValidationError? Error { get; private set; }
    public long Operations { get; private set; }
    public int Version => _safeLength;
    public IReadOnlyList<string> Completed => Array.AsReadOnly(_completed.Select(path => path.ToString()).ToArray());

    // A number has no closing character. Its boundary belongs to the surrounding
    // grammar and is dispatched there without being appended twice.
    public bool Append(char character, long offset)
    {
        Operations++;
        _offset = offset;
        if (_token == Token.Number && (IsSpace(character) || character is ',' or ']' or '}'))
        {
            FinishNumber();
            return false;
        }

        _json.Append(character);
        switch (_token)
        {
            case Token.String:
                ReadString(character);
                break;
            case Token.Literal:
                ReadLiteral(character);
                break;
            case Token.Number:
                ReadNumber(character);
                break;
            default:
                ReadStructure(character);
                break;
        }
        return true;
    }

    public void Finish(long offset)
    {
        _offset = offset;
        if (_token == Token.Number)
        {
            FinishNumber();
        }
        if (!RootComplete && Error is null)
        {
            Syntax("The JSON value ended before it was complete.");
        }
    }

    // Every checkpoint is a prefix that can be projected as JSON by closing the
    // open string (at a Unicode scalar boundary) and its enclosing containers.
    public string? GetJson()
    {
        if (_safeLength == 0)
        {
            return null;
        }
        int length = _safeLength + _frames.Count + (_previewString ? 1 : 0);
        return string.Create(length, this, static (destination, tokenizer) =>
        {
            int position = tokenizer._safeLength;
            tokenizer._json.CopyTo(0, destination, position);
            if (tokenizer._previewString)
            {
                destination[position++] = '"';
            }
            foreach (Frame frame in tokenizer._frames)
            {
                destination[position++] = frame.IsObject ? '}' : ']';
            }
        });
    }

    public static bool IsSpace(char character) => character is ' ' or '\t' or '\r' or '\n';

    private void ReadStructure(char character)
    {
        if (IsSpace(character))
        {
            return;
        }
        if (!_frames.TryPeek(out Frame? frame))
        {
            StartValue(character, StreamPath.Root, schema.Root);
            return;
        }

        switch (frame.Phase)
        {
            case Phase.First or Phase.Next:
                if (frame.Phase == Phase.First && character == (frame.IsObject ? '}' : ']'))
                {
                    CloseFrame(frame);
                }
                else if (frame.IsObject)
                {
                    if (character != '"')
                    {
                        Syntax("Expected a quoted property name.");
                        return;
                    }
                    _name.Clear();
                    _readingName = true;
                    _token = Token.String;
                }
                else
                {
                    int index = frame.Index++;
                    frame.Phase = Phase.Separator;
                    StartValue(character, frame.Path.Child(index), schema.Item(frame.Rules, index));
                }
                break;
            case Phase.Colon:
                if (character != ':')
                {
                    Syntax("Expected ':' after the property name.");
                    return;
                }
                frame.Phase = Phase.Value;
                break;
            case Phase.Value:
                frame.Phase = Phase.Separator;
                StartValue(character, frame.PropertyPath!, frame.PropertyRules);
                break;
            default:
                if (character == (frame.IsObject ? '}' : ']'))
                {
                    CloseFrame(frame);
                }
                else if (character == ',')
                {
                    frame.Phase = Phase.Next;
                }
                else
                {
                    Syntax("Expected a comma or the end of the container.");
                }
                break;
        }
    }

    private void StartValue(char character, StreamPath path, StreamSchema.Rule[] rules)
    {
        _valuePath = path;
        _rules = rules;
        JsonValueKind kind = character switch
        {
            '{' => JsonValueKind.Object,
            '[' => JsonValueKind.Array,
            '"' => JsonValueKind.String,
            't' => JsonValueKind.True,
            'f' => JsonValueKind.False,
            'n' => JsonValueKind.Null,
            '-' or >= '0' and <= '9' => JsonValueKind.Number,
            _ => JsonValueKind.Undefined,
        };
        if (kind == JsonValueKind.Undefined)
        {
            Syntax("Expected the start of a JSON value.", path);
            return;
        }
        foreach (StreamSchema.Rule rule in rules)
        {
            if (rule.CheckKind(kind, path) is { } error)
            {
                Error = error;
                return;
            }
        }

        switch (kind)
        {
            case JsonValueKind.Object or JsonValueKind.Array:
                if (_frames.Count == MaxDepth)
                {
                    Syntax("The maximum JSON depth of 64 was exceeded.", path);
                    return;
                }
                _frames.Push(new Frame(kind == JsonValueKind.Object, path, rules));
                _safeLength = _json.Length;
                break;
            case JsonValueKind.String:
                _token = Token.String;
                _previewString = true;
                _safeLength = _json.Length;
                _stringChecks = rules.Where(rule => rule.EnumStrings is not null || rule.MaxLength < int.MaxValue)
                    .Select(rule => new StreamSchema.StringCheck(rule)).ToArray();
                break;
            case JsonValueKind.Number:
                _token = Token.Number;
                _numberStart = _json.Length - 1;
                _number = character switch { '-' => Number.Sign, '0' => Number.Zero, _ => Number.Integer };
                break;
            default:
                _token = Token.Literal;
                _literalIndex = 1;
                _literal = kind switch { JsonValueKind.True => "true", JsonValueKind.False => "false", _ => "null" };
                break;
        }
    }

    private void ReadLiteral(char character)
    {
        if (character != _literal[_literalIndex++])
        {
            Syntax($"Invalid JSON literal, expected '{_literal}'.");
        }
        else if (_literalIndex == _literal.Length)
        {
            CompleteValue(_valuePath);
        }
    }

    private void ReadNumber(char character)
    {
        _number = (_number, character) switch
        {
            (Number.Sign, '0') => Number.Zero,
            (Number.Sign, >= '1' and <= '9') or (Number.Integer, >= '0' and <= '9') => Number.Integer,
            (Number.Zero or Number.Integer, '.') => Number.Point,
            (Number.Point or Number.Fraction, >= '0' and <= '9') => Number.Fraction,
            (Number.Zero or Number.Integer or Number.Fraction, 'e' or 'E') => Number.Exponent,
            (Number.Exponent, '-' or '+') => Number.ExponentSign,
            (Number.Exponent or Number.ExponentSign or Number.ExponentDigits, >= '0' and <= '9') => Number.ExponentDigits,
            _ => Number.Invalid,
        };
        if (_number == Number.Invalid)
        {
            Syntax("Invalid character in a JSON number.");
        }
    }

    private void FinishNumber()
    {
        if (_number is not (Number.Zero or Number.Integer or Number.Fraction or Number.ExponentDigits))
        {
            Syntax("The JSON number is incomplete.");
            return;
        }
        StreamSchema.Rule? integer = Array.Find(_rules, rule => rule.RequiresInteger);
        if (integer is not null && !JsonDecimal.Parse(_json.ToString(_numberStart, _json.Length - _numberStart)).IsInteger)
        {
            Error = integer.Fail(_valuePath, "type", "The completed number is not an integer.");
            return;
        }
        CompleteValue(_valuePath);
    }

    private void ReadString(char character)
    {
        switch (_escape)
        {
            case Escape.Unicode:
                ReadHexDigit(character);
                return;
            case Escape.Backslash:
                ReadEscape(character);
                return;
        }

        if (character == '\\')
        {
            _escape = Escape.Backslash;
        }
        else if (character == '"')
        {
            CloseString();
        }
        else if (character < ' ')
        {
            Syntax("An unescaped control character is forbidden in a JSON string.");
        }
        else
        {
            ReadCodeUnit(character, escaped: false);
        }
    }

    private void ReadEscape(char character)
    {
        _escape = Escape.None;
        switch (character)
        {
            case 'u':
                _escape = Escape.Unicode;
                _hexRemaining = 4;
                _hexValue = 0;
                break;
            case '"' or '\\' or '/':
                ReadCodeUnit(character, escaped: true);
                break;
            case 'b' or 'f' or 'n' or 'r' or 't':
                ReadCodeUnit(character switch { 'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', _ => '\t' }, escaped: true);
                break;
            default:
                Syntax("Invalid JSON string escape.");
                break;
        }
    }

    private void ReadHexDigit(char character)
    {
        int digit = character switch
        {
            >= '0' and <= '9' => character - '0',
            >= 'a' and <= 'f' => character - 'a' + 10,
            >= 'A' and <= 'F' => character - 'A' + 10,
            _ => -1,
        };
        if (digit < 0)
        {
            Syntax("Expected a hexadecimal digit in the Unicode escape.");
            return;
        }
        _hexValue = (_hexValue << 4) | digit;
        if (--_hexRemaining == 0)
        {
            _escape = Escape.None;
            ReadCodeUnit((char)_hexValue, escaped: true);
        }
    }

    private void ReadCodeUnit(char character, bool escaped)
    {
        if (_highSurrogate != '\0')
        {
            if (!char.IsLowSurrogate(character) || escaped != _escapedHigh)
            {
                Syntax("Expected a matching low surrogate in the JSON string.");
                return;
            }
            AppendScalar(_highSurrogate, character);
            _highSurrogate = '\0';
        }
        else if (char.IsHighSurrogate(character))
        {
            _highSurrogate = character;
            _escapedHigh = escaped;
        }
        else if (char.IsLowSurrogate(character))
        {
            Syntax("The JSON string contains an unpaired low surrogate.");
        }
        else
        {
            AppendScalar(character, null);
        }
    }

    private void AppendScalar(char first, char? second)
    {
        if (_readingName)
        {
            _name.Append(first);
            if (second is { } low)
            {
                _name.Append(low);
            }
            return;
        }
        foreach (StreamSchema.StringCheck check in _stringChecks)
        {
            if (check.Append(_valuePath, first, second) is { } error)
            {
                Error = error;
                return;
            }
        }
        _safeLength = _json.Length;
    }

    private void CloseString()
    {
        if (_highSurrogate != '\0')
        {
            Syntax("The JSON string ends with an unpaired high surrogate.");
            return;
        }
        if (_readingName)
        {
            _readingName = false;
            _token = Token.None;
            Frame frame = _frames.Peek();
            string name = _name.ToString();
            StreamPath path = frame.Path.Child(name);
            if (!frame.Names!.Add(name))
            {
                Syntax("The JSON object repeats a property name.", path);
                return;
            }
            frame.PropertyPath = path;
            frame.PropertyRules = schema.Property(frame.Rules, name, path, out ValidationError? error);
            Error = error;
            frame.Phase = Phase.Colon;
            return;
        }
        foreach (StreamSchema.StringCheck check in _stringChecks)
        {
            if (check.Close(_valuePath) is { } error)
            {
                Error = error;
                return;
            }
        }
        _previewString = false;
        CompleteValue(_valuePath);
    }

    private void CloseFrame(Frame frame)
    {
        _frames.Pop();
        CompleteValue(frame.Path);
    }

    private void CompleteValue(StreamPath path)
    {
        _token = Token.None;
        _safeLength = _json.Length;
        _completed.Add(path);
        RootComplete = _frames.Count == 0;
    }

    private void Syntax(string message, StreamPath? path = null)
    {
        path ??= _token != Token.None && !_readingName ? _valuePath :
            _frames.TryPeek(out Frame? frame) ? frame.Path : StreamPath.Root;
        Error = new ValidationError(path.ToString(), "", FormattableString.Invariant($"{message} Offset {_offset}."));
    }

    private enum Token { None, String, Literal, Number }
    private enum Escape { None, Backslash, Unicode }
    private enum Number { Sign, Zero, Integer, Point, Fraction, Exponent, ExponentSign, ExponentDigits, Invalid }
    private enum Phase { First, Next, Colon, Value, Separator }

    private sealed class Frame(bool isObject, StreamPath path, StreamSchema.Rule[] rules)
    {
        public bool IsObject { get; } = isObject;
        public StreamPath Path { get; } = path;
        public StreamSchema.Rule[] Rules { get; } = rules;
        public HashSet<string>? Names { get; } = isObject ? new(StringComparer.Ordinal) : null;
        public Phase Phase { get; set; }
        public int Index { get; set; }
        public StreamPath? PropertyPath { get; set; }
        public StreamSchema.Rule[] PropertyRules { get; set; } = [];
    }
}
