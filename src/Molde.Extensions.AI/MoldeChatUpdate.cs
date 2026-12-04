namespace Molde.Extensions.AI;

/// <summary>A provisional typed snapshot or the final result of a streaming exchange.</summary>
public sealed class MoldeChatUpdate<T>
{
    internal MoldeChatUpdate(int attemptNumber, Partial<T>? snapshot, MoldeChatResult<T>? result)
    {
        AttemptNumber = attemptNumber;
        Snapshot = snapshot;
        Result = result;
    }

    /// <summary>One-based request number. A repair starts a fresh sequence of previews.</summary>
    public int AttemptNumber { get; }

    /// <summary>The provisional snapshot at a text boundary, with completed wire JSON paths.</summary>
    public Partial<T>? Snapshot { get; }

    /// <summary>The final result, present only on the last update.</summary>
    public MoldeChatResult<T>? Result { get; }
}
