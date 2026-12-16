using System.Buffers;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Molde.Extensions.AI;

/// <summary>Compiles Microsoft.Extensions.AI function parameters for provider dialects.</summary>
public static class MoldeFunctionExtensions
{
    /// <summary>Compiles an existing function parameter contract and keeps its original assertions.</summary>
    public static CompiledSchema CompileParameterSchema(this AIFunction function, SchemaDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(function);
        function = function is DialectFunction adapted ? adapted.Original : function;
        if (function.JsonSchema is not { ValueKind: JsonValueKind.Object } schema)
        {
            throw new ArgumentException("Expected an object schema for the function parameters.", nameof(function));
        }

        var compiled = SchemaCompiler.Compile(schema.GetRawText(), dialect == SchemaDialect.Anthropic ? SchemaDialect.AnthropicTool : dialect);
        if (compiled.Schema.TryGetProperty("type", out var type) && (type.ValueKind != JsonValueKind.String ||
            !(type.ValueEquals("object") || dialect == SchemaDialect.GeminiResponseSchema && type.ValueEquals("OBJECT"))) ||
            compiled.Transforms.Any(transform => transform.Rule == "wrap-root"))
        {
            throw new ArgumentException("Function parameters must describe a JSON object.", nameof(function));
        }
        return compiled;
    }

    /// <summary>Exposes a compiled schema and validates provider arguments before invoking the original function.</summary>
    public static AIFunction WithMoldeSchema(this AIFunction function, SchemaDialect dialect) =>
        new DialectFunction(function is DialectFunction adapted ? adapted.Original : function, function.CompileParameterSchema(dialect));

    private sealed class DialectFunction(AIFunction function, CompiledSchema schema) : AIFunction
    {
        private readonly IReadOnlyDictionary<string, object?> _properties = WithStrictFlag(function.AdditionalProperties, schema.Dialect);

        public AIFunction Original => function;
        public override string Name => function.Name;
        public override string Description => function.Description;
        public override IReadOnlyDictionary<string, object?> AdditionalProperties => _properties;
        public override JsonElement JsonSchema => schema.Schema;
        public override JsonElement? ReturnJsonSchema => function.ReturnJsonSchema;
        public override MethodInfo? UnderlyingMethod => function.UnderlyingMethod;
        public override JsonSerializerOptions JsonSerializerOptions => function.JsonSerializerOptions;

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement wire = ToJson(arguments);
            var errors = schema.Validate(wire, out var payload, out _);
            if (errors.Count != 0)
            {
                var error = errors[0];
                throw new ArgumentException($"Invalid tool arguments at '{error.InstanceLocation}'. {error.Message}", nameof(arguments));
            }

            if (JsonElement.DeepEquals(payload, wire))
            {
                return function.InvokeAsync(arguments, cancellationToken);
            }
            var decoded = new AIFunctionArguments { Services = arguments.Services, Context = arguments.Context };
            foreach (var parameter in payload.EnumerateObject())
            {
                decoded.Add(parameter.Name, JsonElement.DeepEquals(parameter.Value, wire.GetProperty(parameter.Name))
                    ? arguments[parameter.Name] : parameter.Value);
            }
            return function.InvokeAsync(decoded, cancellationToken);
        }

        private JsonElement ToJson(AIFunctionArguments arguments)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (var (name, value) in arguments)
                {
                    SchemaDocument.CheckUtf16(name);
                    writer.WritePropertyName(name);
                    switch (value)
                    {
                        case null:
                            writer.WriteNullValue();
                            break;
                        case JsonElement element:
                            // Writing a JsonElement can replace malformed UTF-8.
                            SchemaDocument.CheckElementUnicode(element);
                            element.WriteTo(writer);
                            break;
                        default:
                            if (value is string text)
                            {
                                SchemaDocument.CheckUtf16(text);
                            }
                            else if (value is char character)
                            {
                                SchemaDocument.CheckUtf16([character]);
                            }
                            JsonSerializer.Serialize(writer, value, JsonSerializerOptions.GetTypeInfo(value.GetType()));
                            break;
                    }
                }
                writer.WriteEndObject();
            }
            // Nested arguments may already have been parsed by the SDK. Check
            // for duplicates that are still present in their JSON representation.
            return SchemaDocument.ParseJson(buffer.WrittenSpan);
        }

        private static IReadOnlyDictionary<string, object?> WithStrictFlag(IReadOnlyDictionary<string, object?> properties, SchemaDialect dialect)
        {
            // The SDK adapters use different option keys for strict tools.
            string? name = dialect switch
            {
                SchemaDialect.OpenAIStrict => "strict",
                SchemaDialect.AnthropicTool => "Strict",
                _ => null,
            };
            return name is null ? properties : new Dictionary<string, object?>(properties, StringComparer.Ordinal) { [name] = true }.AsReadOnly();
        }
    }
}
