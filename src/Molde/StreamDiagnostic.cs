namespace Molde;

/// <summary>An accepted wrapper in the response stream.</summary>
public sealed class StreamDiagnostic
{
    internal StreamDiagnostic(StreamDiagnosticKind kind, long offset)
    {
        Kind = kind;
        Offset = offset;
    }

    /// <summary>The wrapper that was accepted.</summary>
    public StreamDiagnosticKind Kind { get; }

    /// <summary>The zero-based UTF-16 offset of the wrapper in the original stream.</summary>
    public long Offset { get; }
}

/// <summary>The kinds of wrappers reported by the stream reader.</summary>
public enum StreamDiagnosticKind
{
    /// <summary>Text before the JSON payload or its opening fence.</summary>
    LeadingProse,
    /// <summary>A Markdown code fence around the JSON payload.</summary>
    CodeFence,
    /// <summary>Text after the JSON payload or its closing fence.</summary>
    TrailingProse,
}
