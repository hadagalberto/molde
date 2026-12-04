namespace Molde;

/// <summary>Generates a JSON Schema and a streaming reader for a partial type.</summary>
/// <remarks>Reference the Molde.Generator package and register the type in the supplied serializer context.</remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class MoldeSchemaAttribute : Attribute
{
    /// <summary>Identifies a System.Text.Json source-generated metadata context for the annotated type.</summary>
    public MoldeSchemaAttribute(Type serializerContext)
    {
        ArgumentNullException.ThrowIfNull(serializerContext);
        SerializerContext = serializerContext;
    }

    /// <summary>Gets the context type registered for the model.</summary>
    public Type SerializerContext { get; }
}
