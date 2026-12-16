using System.Text.Json;

namespace Molde;

/// <summary>Validates JSON instances against Molde's supported subset of draft 2020-12.</summary>
public sealed class SchemaValidator
{
    private readonly SchemaDocument _schema;

    private SchemaValidator(SchemaDocument schema) => _schema = schema;

    internal SchemaDocument Document => _schema;

    /// <summary>Parses and checks a JSON Schema document before evaluating any instances.</summary>
    /// <exception cref="JsonException">The schema is malformed JSON or contains duplicate property names.</exception>
    /// <exception cref="ArgumentException">A supported keyword has an invalid value.</exception>
    /// <exception cref="NotSupportedException">The schema uses a feature outside the supported subset.</exception>
    public static SchemaValidator Parse(string schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return new SchemaValidator(new SchemaDocument(schema));
    }

    /// <summary>Returns the failed assertions. An empty result means the instance satisfied the schema.</summary>
    /// <exception cref="JsonException">The instance is malformed JSON or contains duplicate property names.</exception>
    /// <exception cref="InvalidOperationException">Evaluation encountered a reference cycle, exceeded a depth or work limit, or timed out matching a pattern.</exception>
    public IReadOnlyList<ValidationError> Validate(string instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        return Validate(SchemaDocument.ParseJson(instance));
    }

    internal IReadOnlyList<ValidationError> Validate(JsonElement instance) => new SchemaEvaluation(_schema).Validate(instance);
}
