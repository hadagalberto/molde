using Microsoft.Extensions.AI;

namespace Molde.Extensions.AI;

/// <summary>The final outcome of a typed chat exchange.</summary>
public sealed class MoldeChatResult<T>
{
    internal MoldeChatResult(CompiledSchema schema, T? value, IReadOnlyList<MoldeChatAttempt> attempts, UsageDetails? usage)
    {
        Schema = schema;
        Value = value;
        Attempts = attempts;
        Usage = usage;
    }

    /// <summary>The schema used in every request and its transformation log.</summary>
    public CompiledSchema Schema { get; }

    /// <summary>Whether the last response passed schema validation, deserialization, and DataAnnotations.</summary>
    public bool Success => Attempts[^1].Errors.Count == 0;

    /// <summary>The final value on success. An explicit JSON null can be successful.</summary>
    public T? Value { get; }

    /// <summary>All responses in request order, with validation errors and framing diagnostics.</summary>
    public IReadOnlyList<MoldeChatAttempt> Attempts { get; }

    /// <summary>Sum of reported usage across attempts, or null if no attempt reported usage.</summary>
    public UsageDetails? Usage { get; }
}

/// <summary>A provider response and the outcome of validating it.</summary>
public sealed class MoldeChatAttempt
{
    internal MoldeChatAttempt(ChatResponse response, IReadOnlyList<MoldeChatError> errors, IReadOnlyList<StreamDiagnostic> diagnostics)
    {
        Response = response;
        Errors = errors;
        Diagnostics = diagnostics;
    }

    /// <summary>The original or aggregated provider response.</summary>
    public ChatResponse Response { get; }

    /// <summary>Validation errors for this attempt.</summary>
    public IReadOnlyList<MoldeChatError> Errors { get; }

    /// <summary>Framing accepted around a streamed response.</summary>
    public IReadOnlyList<StreamDiagnostic> Diagnostics { get; }
}

/// <summary>A response validation error with JSON and CLR locations when available.</summary>
public sealed class MoldeChatError
{
    internal MoldeChatError(string instanceLocation, string keywordLocation, string message, string? memberPath,
        string? repairLocation, string? repairCheck = null)
    {
        InstanceLocation = instanceLocation;
        KeywordLocation = keywordLocation;
        Message = message;
        MemberPath = memberPath;
        RepairLocation = repairLocation;
        RepairCheck = repairCheck;
    }

    /// <summary>JSON Pointer into the wire response or decoded payload, according to the failing check.</summary>
    public string InstanceLocation { get; }

    /// <summary>JSON Pointer to a failing schema assertion, or an empty string for other checks.</summary>
    public string KeywordLocation { get; }

    /// <summary>Human-readable validation detail.</summary>
    public string Message { get; }

    /// <summary>The CLR member path, or null when it cannot be mapped to the serializer contract.</summary>
    public string? MemberPath { get; }

    internal string? RepairLocation { get; }
    internal string? RepairCheck { get; }
}
