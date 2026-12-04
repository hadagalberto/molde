using System.Text.Json;

namespace Molde;

// Framing is independent of the JSON grammar. After choosing a payload start,
// the parser never searches for a replacement payload if the first one fails.
internal sealed class StreamParser(SchemaDocument schema, MoldeStreamOptions options,
    Func<JsonElement, IReadOnlyList<ValidationError>>? validate = null)
{
    private readonly StreamTokenizer _tokenizer = new(new StreamSchema(schema));
    private readonly List<StreamDiagnostic> _diagnostics = [];
    private State _state;
    private long _offset;
    private long _markerOffset;
    private bool _fenced;
    private bool _separated;
    private int _matched;
    private string _probe = "";

    public StreamParser(SchemaValidator validator, MoldeStreamOptions options)
        : this(validator.Document, options, validator.Validate)
    {
    }

    public IReadOnlyList<string> Completed => _tokenizer.Completed;
    public IReadOnlyList<StreamDiagnostic> Diagnostics => Array.AsReadOnly(_diagnostics.ToArray());
    public ValidationError? Error { get; private set; }
    public JsonElement Payload { get; private set; }
    public bool RootComplete => _tokenizer.RootComplete;
    public int Version => _tokenizer.Version;
    public long Operations => _tokenizer.Operations;

    public string? GetJson() => _tokenizer.GetJson();

    public void Append(char character)
    {
        if (Error is not null)
        {
            return;
        }
        Read(character);
        _offset++;
    }

    public void Append(ReadOnlySpan<char> delta, CancellationToken cancellationToken = default)
    {
        foreach (char character in delta)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Append(character);
            if (Error is not null)
            {
                break;
            }
        }
    }

    public void Finish()
    {
        if (Error is not null)
        {
            return;
        }
        if (_state == State.LeadingLiteral && _matched == _probe.Length)
        {
            ReplayLiteral();
        }
        if (_state == State.Payload)
        {
            _tokenizer.Finish(_offset);
            CheckPayload();
        }
        if (Error is not null)
        {
            return;
        }
        switch (_state)
        {
            case State.Trailing or State.TrailingProse or State.CloseLine:
                break;
            case State.TrailingLiteral when _matched < _probe.Length:
                AddDiagnostic(StreamDiagnosticKind.TrailingProse, _markerOffset);
                break;
            case State.TrailingLiteral:
                Fail("Found a second JSON value after the payload.");
                break;
            case State.OpenTicks or State.OpenInfo or State.OpenLine or State.OpenCarriageReturn:
                Fail("The opening code fence is incomplete.");
                break;
            case State.CloseStart or State.CloseTicks or State.CloseCarriageReturn:
                Fail("Expected a closing code fence on its own line.");
                break;
            default:
                Fail("No JSON payload was found.");
                break;
        }
    }

    private void Read(char character)
    {
        switch (_state)
        {
            case State.Leading:
                ReadLeading(character);
                break;
            case State.LeadingLiteral:
            case State.TrailingLiteral:
                ProbeLiteral(character);
                break;
            case State.LeadingProse:
                ReadLeadingProse(character);
                break;
            case State.OpenTicks:
            case State.CloseTicks:
                ReadTicks(character);
                break;
            case State.OpenInfo:
                ReadOpeningInfo(character);
                break;
            case State.OpenLine:
            case State.CloseLine:
            case State.OpenCarriageReturn:
            case State.CloseCarriageReturn:
                ReadFenceLineEnd(character);
                break;
            case State.Payload:
                ReadPayload(character);
                break;
            case State.CloseStart:
                ReadClosingStart(character);
                break;
            case State.Trailing:
                ReadTrailing(character);
                break;
        }
    }

    private void ReadLeading(char character)
    {
        if (StreamTokenizer.IsSpace(character))
        {
            return;
        }
        if (character == '`' && options.AllowCodeFence)
        {
            StartFence(State.OpenTicks);
        }
        else if (options.AllowLeadingProse && character is 't' or 'f' or 'n')
        {
            StartProbe(character, State.LeadingLiteral);
        }
        else if (options.AllowLeadingProse && character is not ('{' or '[' or '"' or '-' or >= '0' and <= '9'))
        {
            AddDiagnostic(StreamDiagnosticKind.LeadingProse, _offset);
            _state = State.LeadingProse;
        }
        else
        {
            StartPayload(character);
        }
    }

    private void ReadLeadingProse(char character)
    {
        if (character is '{' or '[')
        {
            StartPayload(character);
        }
        else if (character == '`' && options.AllowCodeFence)
        {
            StartFence(State.OpenTicks);
        }
    }

    private void StartProbe(char character, State state)
    {
        _probe = character switch { 't' => "true", 'f' => "false", _ => "null" };
        _matched = 1;
        _markerOffset = _offset;
        _state = state;
    }

    private void ProbeLiteral(char character)
    {
        if (_matched < _probe.Length && character == _probe[_matched])
        {
            _matched++;
            return;
        }

        bool leading = _state == State.LeadingLiteral;
        if (_matched == _probe.Length && !char.IsLetterOrDigit(character) && character != '_')
        {
            if (leading)
            {
                ReplayLiteral();
                if (Error is null)
                {
                    Read(character);
                }
            }
            else
            {
                Fail("Found a second JSON value after the payload.");
            }
            return;
        }

        AddDiagnostic(leading ? StreamDiagnosticKind.LeadingProse : StreamDiagnosticKind.TrailingProse, _markerOffset);
        _state = leading ? State.LeadingProse : State.TrailingProse;
        if (leading)
        {
            ReadLeadingProse(character);
        }
    }

    private void ReplayLiteral()
    {
        _state = State.Payload;
        for (int index = 0; index < _probe.Length && _tokenizer.Error is null; index++)
        {
            _tokenizer.Append(_probe[index], _markerOffset + index);
        }
        CheckPayload();
    }

    private void StartFence(State state)
    {
        _state = state;
        _matched = 1;
        _markerOffset = _offset;
    }

    private void ReadTicks(char character)
    {
        if (character != '`')
        {
            Fail("A code fence must contain three backticks.");
            return;
        }
        if (++_matched == 3)
        {
            _state = _state == State.OpenTicks ? State.OpenInfo : State.CloseLine;
            _matched = 0;
        }
    }

    private void ReadOpeningInfo(char character)
    {
        const string language = "json";
        if (char.ToLowerInvariant(character) == language[_matched])
        {
            if (++_matched == language.Length)
            {
                _state = State.OpenLine;
            }
        }
        else if (_matched == 0)
        {
            _state = State.OpenLine;
            ReadFenceLineEnd(character);
        }
        else
        {
            Fail("A code fence may have only a JSON language label.");
        }
    }

    private void ReadFenceLineEnd(char character)
    {
        bool opening = _state is State.OpenLine or State.OpenCarriageReturn;
        if (character == '\n')
        {
            if (opening)
            {
                AddDiagnostic(StreamDiagnosticKind.CodeFence, _markerOffset);
                _fenced = true;
                _state = State.Payload;
            }
            else
            {
                _separated = true;
                _state = State.Trailing;
            }
        }
        else if (_state is State.OpenCarriageReturn or State.CloseCarriageReturn)
        {
            Fail("Expected a line feed after the code fence carriage return.");
        }
        else if (character == '\r')
        {
            _state = opening ? State.OpenCarriageReturn : State.CloseCarriageReturn;
        }
        else if (character is not (' ' or '\t'))
        {
            Fail("A code fence marker must end its line.");
        }
    }

    private void StartPayload(char character)
    {
        _state = State.Payload;
        ReadPayload(character);
    }

    private void ReadPayload(char character)
    {
        bool consumed = _tokenizer.Append(character, _offset);
        CheckPayload();
        if (!consumed && Error is null)
        {
            Read(character);
        }
    }

    private void CheckPayload()
    {
        Error = _tokenizer.Error;
        if (Error is not null || !_tokenizer.RootComplete)
        {
            return;
        }

        try
        {
            Payload = SchemaDocument.ParseJson(_tokenizer.GetJson()!);
            if (validate?.Invoke(Payload) is { Count: > 0 } errors)
            {
                Error = errors[0];
            }
        }
        catch (JsonException exception)
        {
            Fail(exception.Message);
            return;
        }
        _state = _fenced ? State.CloseStart : State.Trailing;
    }

    private void ReadClosingStart(char character)
    {
        if (StreamTokenizer.IsSpace(character))
        {
            _separated |= character == '\n';
        }
        else if (character == '`' && _separated)
        {
            StartFence(State.CloseTicks);
        }
        else
        {
            Fail("Expected a closing code fence on its own line.");
        }
    }

    private void ReadTrailing(char character)
    {
        if (StreamTokenizer.IsSpace(character))
        {
            _separated = true;
        }
        else if (options.AllowTrailingProse && _separated && char.IsLetter(character))
        {
            if (character is 't' or 'f' or 'n')
            {
                StartProbe(character, State.TrailingLiteral);
            }
            else
            {
                AddDiagnostic(StreamDiagnosticKind.TrailingProse, _offset);
                _state = State.TrailingProse;
            }
        }
        else
        {
            Fail("Unexpected text after the JSON payload.");
        }
    }

    private void AddDiagnostic(StreamDiagnosticKind kind, long offset) => _diagnostics.Add(new(kind, offset));

    private void Fail(string message) =>
        Error = new ValidationError("", "", FormattableString.Invariant($"{message} Offset {_offset}."));

    private enum State
    {
        Leading, LeadingLiteral, LeadingProse, OpenTicks, OpenInfo, OpenLine, OpenCarriageReturn, Payload,
        CloseStart, CloseTicks, CloseLine, CloseCarriageReturn, Trailing, TrailingLiteral, TrailingProse,
    }
}
