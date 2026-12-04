using System.Text.Json;

namespace Molde;

/// <summary>Describes how a rewrite affects validation or the response.</summary>
public enum SchemaSemanticImpact
{
    /// <summary>The rewrite preserves the schema's assertions.</summary>
    None,
    /// <summary>Molde enforces the original assertion when validating the response.</summary>
    PostValidation,
    /// <summary>The provider is asked to generate a narrower set of values.</summary>
    ProviderRestriction,
    /// <summary>Molde decodes a change to the response shape before validating the payload.</summary>
    WireShape,
}

/// <summary>A recorded change at a JSON Pointer in the source schema.</summary>
public sealed class SchemaTransform
{
    internal SchemaTransform(string path, string rule, JsonElement? before, JsonElement? after, SchemaSemanticImpact impact)
    {
        Path = path;
        Rule = rule;
        Before = before;
        After = after;
        SemanticImpact = impact;
    }

    /// <summary>The source location, or the intended location for an added keyword.</summary>
    public string Path { get; }
    /// <summary>A stable identifier for the transformation rule.</summary>
    public string Rule { get; }
    /// <summary>The original JSON value. A missing value is distinct from JSON null.</summary>
    public JsonElement? Before { get; }
    /// <summary>The replacement JSON value. A missing value indicates removal.</summary>
    public JsonElement? After { get; }
    /// <summary>The effect on schema semantics or response handling.</summary>
    public SchemaSemanticImpact SemanticImpact { get; }
}
