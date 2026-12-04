namespace Molde;

/// <summary>Controls the optional wrappers accepted around a streamed JSON payload.</summary>
public sealed class MoldeStreamOptions
{
    /// <summary>Allows a triple-backtick fence with an optional JSON language label.</summary>
    public bool AllowCodeFence { get; init; }

    /// <summary>Allows text before the first object, array, or enabled fence.</summary>
    public bool AllowLeadingProse { get; init; }

    /// <summary>Allows prose after the payload or closing fence, separated by whitespace.</summary>
    public bool AllowTrailingProse { get; init; }
}
