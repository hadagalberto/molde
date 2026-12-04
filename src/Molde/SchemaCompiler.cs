using System.Text.Json;

namespace Molde;

/// <summary>Compiles a draft 2020-12 schema into a provider's structured-output dialect.</summary>
public static class SchemaCompiler
{
    /// <summary>Compiles the supported subset of draft 2020-12 and retains its original assertions.</summary>
    /// <exception cref="JsonException">The source is malformed JSON or has duplicate properties.</exception>
    /// <exception cref="ArgumentException">A source keyword has an invalid value.</exception>
    /// <exception cref="NotSupportedException">A schema feature or provider limit prevents compilation.</exception>
    public static CompiledSchema Compile(string schema, SchemaDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (!Enum.IsDefined(dialect))
        {
            throw new ArgumentOutOfRangeException(nameof(dialect));
        }

        var document = new SchemaDocument(schema);
        return dialect == SchemaDialect.Generic
            ? new CompiledSchema(dialect, document[""], document)
            : new DialectCompiler(document, dialect).Compile();
    }
}
