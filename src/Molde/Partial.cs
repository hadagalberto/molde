using System.Diagnostics.CodeAnalysis;

namespace Molde;

/// <summary>A point-in-time result from a <see cref="MoldeStream{T}"/>.</summary>
[SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "The public name is specified by the streaming API contract.")]
public sealed class Partial<T>
{
    internal Partial(T? value, bool hasValue, bool isFinal, IReadOnlyList<string> completed,
        IReadOnlyList<StreamDiagnostic> diagnostics, ValidationError? error)
    {
        Value = value;
        HasValue = hasValue;
        IsFinal = isFinal;
        Completed = completed;
        Diagnostics = diagnostics;
        Error = error;
    }

    /// <summary>The deserialized snapshot when <see cref="HasValue"/> is true.</summary>
    public T? Value { get; }

    /// <summary>Whether the snapshot could be materialized, including an explicit JSON null.</summary>
    public bool HasValue { get; }

    /// <summary>Whether the input ended or a terminal failure was found.</summary>
    public bool IsFinal { get; }

    /// <summary>Whether the reader found a terminal failure.</summary>
    [MemberNotNullWhen(true, nameof(Error))]
    public bool Doomed => Error is not null;

    /// <summary>The terminal failure, if any. Locations use JSON Pointers.</summary>
    public ValidationError? Error { get; }

    /// <summary>Cumulative JSON Pointers to completed values, in completion order. The root pointer is empty.</summary>
    public IReadOnlyList<string> Completed { get; }

    /// <summary>Cumulative diagnostics for tolerated wrappers.</summary>
    public IReadOnlyList<StreamDiagnostic> Diagnostics { get; }
}
