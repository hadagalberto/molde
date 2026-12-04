namespace Molde.Extensions.AI;

/// <summary>Controls the schema dialect, retries, and JSON framing for typed chat responses.</summary>
public sealed class MoldeChatOptions
{
    private int _maxRepairAttempts;

    /// <summary>Overrides the dialect selected from the client's provider name.</summary>
    public SchemaDialect? Dialect { get; init; }

    /// <summary>Number of correction requests allowed after the initial request. Defaults to zero.</summary>
    public int MaxRepairAttempts
    {
        get => _maxRepairAttempts;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxRepairAttempts = value;
        }
    }

    /// <summary>Optional framing rules for streaming responses. The default accepts only bare JSON.</summary>
    public MoldeStreamOptions? StreamOptions { get; init; }
}
