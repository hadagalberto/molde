namespace Molde;

/// <summary>Describes a failed JSON Schema assertion.</summary>
public sealed class ValidationError
{
    internal ValidationError(string instanceLocation, string keywordLocation, string message)
    {
        InstanceLocation = instanceLocation;
        KeywordLocation = keywordLocation;
        Message = message;
    }

    /// <summary>The JSON Pointer to the relevant instance value.</summary>
    public string InstanceLocation { get; }

    /// <summary>The JSON Pointer to the assertion in the schema document.</summary>
    public string KeywordLocation { get; }

    /// <summary>A human-readable description of the failure.</summary>
    public string Message { get; }
}
