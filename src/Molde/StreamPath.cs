using System.Globalization;

namespace Molde;

// Store parent links so scanning a value never copies its ancestor property names.
internal sealed class StreamPath(StreamPath? parent, string token)
{
    public static StreamPath Root { get; } = new(null, "");

    private string? _pointer;

    public StreamPath Child(string name) => new(this, name);

    public StreamPath Child(int index) => Child(index.ToString(CultureInfo.InvariantCulture));

    public override string ToString() => parent is null ? "" : _pointer ??= JsonPointer.Append(parent.ToString(), token);
}
