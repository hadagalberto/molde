using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;

namespace Molde;

/// <summary>Exports a generic draft 2020-12 schema from a System.Text.Json contract.</summary>
public static class SchemaExporter
{
    /// <summary>Exports a type using the supplied serializer options, or the default contract.</summary>
    [RequiresUnreferencedCode("Use the JsonTypeInfo overload with source-generated metadata when trimming.")]
    [RequiresDynamicCode("Use the JsonTypeInfo overload with source-generated metadata for Native AOT.")]
    public static JsonObject Export(Type type, JsonSerializerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(type);
        options ??= JsonSerializerOptions.Default;
        if (options.TypeInfoResolver is null)
        {
            // A new options instance has no resolver until first used by JsonSerializer.
            options = new JsonSerializerOptions(options) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        }

        options.MakeReadOnly();
        return Export(options.GetTypeInfo(type));
    }

    /// <summary>Exports a type and compiles its schema for the selected dialect.</summary>
    [RequiresUnreferencedCode("Use the JsonTypeInfo overload with source-generated metadata when trimming.")]
    [RequiresDynamicCode("Use the JsonTypeInfo overload with source-generated metadata for Native AOT.")]
    public static CompiledSchema ExportForDialect(Type type, SchemaDialect dialect, JsonSerializerOptions? options = null) =>
        SchemaCompiler.Compile(Export(type, options).ToJsonString(), dialect);

    /// <summary>Exports an existing serialization contract for the selected dialect.</summary>
    public static CompiledSchema ExportForDialect(JsonTypeInfo typeInfo, SchemaDialect dialect) =>
        SchemaCompiler.Compile(Export(typeInfo).ToJsonString(), dialect);

    /// <summary>Exports an existing serialization contract, including source-generated metadata.</summary>
    public static JsonObject Export(JsonTypeInfo typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        const string root = "#/$defs/root";
        bool hasReferences = false;
        JsonNode exported = typeInfo.GetJsonSchemaAsNode(new JsonSchemaExporterOptions
        {
            TransformSchemaNode = (context, node) =>
            {
                JsonNode enriched = SchemaAnnotations.Apply(context, node);
                if (enriched is JsonObject schema && schema["$ref"] is { } reference)
                {
                    // The exporter escapes Pointer tokens but leaves the URI fragment unencoded.
                    string[] tokens = reference.GetValue<string>()[1..].Split('/');
                    schema["$ref"] = root + string.Join('/', tokens.Select(Uri.EscapeDataString));
                    hasReferences = true;
                }

                return enriched;
            },
        });

        // The exporter marks every reference-type root as nullable because it cannot
        // see the annotation of a type argument. A request for T asks for a T, so the
        // root is non-null. Nullable<T> roots keep their explicit null alternative.
        bool nonNullRoot = !typeInfo.Type.IsValueType && exported is JsonObject { } entry && AcceptsNullType(entry);
        if (hasReferences)
        {
            if (nonNullRoot)
            {
                // References into the graph keep the exporter's contract for nested uses.
                JsonObject copy = WithoutNullType((JsonObject)exported.DeepClone());
                copy.Insert(0, "$schema", SchemaDocument.Dialect);
                copy["$defs"] = new JsonObject { ["root"] = exported };
                return copy;
            }
            return new JsonObject
            {
                ["$schema"] = SchemaDocument.Dialect,
                ["$ref"] = root,
                ["$defs"] = new JsonObject { ["root"] = exported },
            };
        }

        JsonObject result = SchemaAnnotations.AsObject(exported);
        if (nonNullRoot)
        {
            WithoutNullType(result);
        }
        else if (!typeInfo.Type.IsValueType && result.All(property => DialectRules.IsAnnotation(property.Key)))
        {
            // An opaque converter or System.Object can have no exported type
            // assertion. Keep its remaining shapes open while rejecting null.
            result["not"] = new JsonObject { ["type"] = "null" };
        }
        result.Insert(0, "$schema", SchemaDocument.Dialect);
        return result;
    }

    private static bool AcceptsNullType(JsonObject schema) =>
        schema["type"] is JsonArray types && types.Count > 1 && types.Any(type => type?.GetValue<string>() == "null");

    private static JsonObject WithoutNullType(JsonObject schema)
    {
        if (AcceptsNullType(schema))
        {
            string[] types = [.. ((JsonArray)schema["type"]!).Select(type => type!.GetValue<string>()).Where(type => type != "null")];
            schema["type"] = types.Length == 1 ? JsonValue.Create(types[0]) : new JsonArray([.. types.Select(type => JsonValue.Create(type))]);
        }
        return schema;
    }
}
