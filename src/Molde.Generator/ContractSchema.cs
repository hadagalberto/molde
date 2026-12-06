using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;

namespace Molde.Generator;

internal sealed class ContractSchema
{
    private static readonly HashSet<string> ContextOptions = new(StringComparer.Ordinal)
    {
        "PropertyNamingPolicy", "UseStringEnumConverter", "RespectRequiredConstructorParameters",
        "RespectNullableAnnotations", "IncludeFields", "IgnoreReadOnlyFields", "IgnoreReadOnlyProperties",
        "GenerationMode", "UnmappedMemberHandling", "WriteIndented", "DefaultIgnoreCondition",
    };

    private readonly AttributeData? _options;
    private readonly CancellationToken _cancellation;
    private readonly JsonNamingPolicy? _namingPolicy;
    private readonly JsonObject _definitions = [];
    private readonly Dictionary<ITypeSymbol, string> _objectNames = new(SymbolEqualityComparer.Default);
    private readonly HashSet<string> _reusedObjects = new(StringComparer.Ordinal);

    public ContractSchema(AttributeData? options, CancellationToken cancellation)
    {
        _options = options;
        _cancellation = cancellation;
        if (options is not null && (options.ConstructorArguments is [{ Value: not 0 }] ||
            options.NamedArguments.Any(pair => !ContextOptions.Contains(pair.Key))))
        {
            throw new ContractException($"Unsupported serializer context settings: {string.Join(", ", options.NamedArguments.Select(pair => pair.Key))}. " +
                "Use the parameterless JsonSourceGenerationOptions constructor and supported named options.");
        }
        _namingPolicy = (JsonKnownNamingPolicy)ContractSymbols.Option(options, "PropertyNamingPolicy", 0) switch
        {
            JsonKnownNamingPolicy.Unspecified => null,
            JsonKnownNamingPolicy.CamelCase => JsonNamingPolicy.CamelCase,
            JsonKnownNamingPolicy.SnakeCaseLower => JsonNamingPolicy.SnakeCaseLower,
            JsonKnownNamingPolicy.SnakeCaseUpper => JsonNamingPolicy.SnakeCaseUpper,
            JsonKnownNamingPolicy.KebabCaseLower => JsonNamingPolicy.KebabCaseLower,
            JsonKnownNamingPolicy.KebabCaseUpper => JsonNamingPolicy.KebabCaseUpper,
            _ => throw new ContractException("Unsupported JSON property naming policy."),
        };
    }

    public JsonObject Build(INamedTypeSymbol model)
    {
        JsonObject root = SchemaFor(model, nullable: false);
        if (_objectNames.TryGetValue(model, out string? name) && _definitions[name] is JsonObject definition)
        {
            root = (JsonObject)definition.DeepClone();
            if (!_reusedObjects.Contains(name))
            {
                _definitions.Remove(name);
            }
        }
        root.Insert(0, "$schema", "https://json-schema.org/draft/2020-12/schema");
        if (_definitions.Count != 0)
        {
            root["$defs"] = _definitions;
        }
        return root;
    }

    private JsonObject SchemaFor(ITypeSymbol type, bool nullable)
    {
        _cancellation.ThrowIfCancellationRequested();
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } optional)
        {
            return NullableSchema(SchemaFor(optional.TypeArguments[0], nullable: false));
        }

        var shape = Scalar(type) ?? Complex(type);
        return nullable ? NullableSchema(shape) : shape;
    }

    private static JsonObject? Scalar(ITypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_Boolean => Shape("boolean"),
        SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16 or
            SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64 => Shape("integer"),
        SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal => Shape("number"),
        SpecialType.System_String => Shape("string"),
        SpecialType.System_Char => new() { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 1, ["pattern"] = SchemaPattern.CharPattern },
        _ => ContractSymbols.Name(type) switch
        {
            "System.Half" => Shape("number"),
            "System.Int128" or "System.UInt128" => Shape("integer"),
            "System.DateTime" or "System.DateTimeOffset" => Formatted("date-time"),
            "System.DateOnly" => Formatted("date"),
            "System.TimeOnly" => Formatted("time"),
            "System.TimeSpan" => new()
            {
                ["type"] = "string",
                ["pattern"] = @"^-?(?:[0-9]+\.)?[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?![\s\S])",
            },
            "System.Guid" => Formatted("uuid"),
            "System.Uri" => Formatted("uri"),
            _ => null,
        },
    };

    private JsonObject Complex(ITypeSymbol type)
    {
        CheckSerializerAttributes(type);
        if (type is IArrayTypeSymbol { Rank: 1 } array)
        {
            return array.ElementType.SpecialType == SpecialType.System_Byte
                ? new() { ["type"] = "string", ["contentEncoding"] = "base64" }
                : new() { ["type"] = "array", ["items"] = SchemaFor(array.ElementType, AllowsNull(array.ElementType)) };
        }
        if (type.TypeKind == TypeKind.Enum && type is INamedTypeSymbol enumType)
        {
            return EnumSchema(enumType);
        }
        if (type is INamedTypeSymbol { IsGenericType: true } generic)
        {
            var arguments = generic.TypeArguments;
            switch (generic.OriginalDefinition.ToDisplayString())
            {
                case "System.Collections.Generic.Dictionary<TKey, TValue>":
                case "System.Collections.Generic.IDictionary<TKey, TValue>":
                case "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>":
                    if (arguments[0].SpecialType != SpecialType.System_String)
                    {
                        throw ContractSymbols.Unsupported(type, "Only string-keyed dictionaries are supported.");
                    }
                    return new() { ["type"] = "object", ["additionalProperties"] = SchemaFor(arguments[1], AllowsNull(arguments[1])) };
                case "System.Collections.Generic.List<T>":
                case "System.Collections.Generic.IList<T>":
                case "System.Collections.Generic.ICollection<T>":
                case "System.Collections.Generic.IEnumerable<T>":
                case "System.Collections.Generic.IReadOnlyList<T>":
                case "System.Collections.Generic.IReadOnlyCollection<T>":
                case "System.Collections.Generic.HashSet<T>":
                    return new() { ["type"] = "array", ["items"] = SchemaFor(arguments[0], AllowsNull(arguments[0])) };
                default:
                    throw ContractSymbols.Unsupported(type, "Unsupported generic contract.");
            }
        }
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } named && type.SpecialType == SpecialType.None &&
            type.Locations.Any(location => location.IsInSource) &&
            !type.AllInterfaces.Any(item => item.SpecialType == SpecialType.System_Collections_IEnumerable))
        {
            return ObjectReference(named);
        }
        throw ContractSymbols.Unsupported(type, "No compile-time JSON shape is supported for this type.");
    }

    private JsonObject EnumSchema(INamedTypeSymbol type)
    {
        if (!ContractSymbols.Option(_options, "UseStringEnumConverter", false))
        {
            return Shape("integer");
        }
        if (ContractSymbols.Attribute(type, "System.FlagsAttribute") is not null)
        {
            throw ContractSymbols.Unsupported(type, "String flags enums are unsupported.");
        }

        var names = new JsonArray();
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in type.GetMembers().OfType<IFieldSymbol>().Where(field => field.HasConstantValue))
        {
            string name = ContractSymbols.Attribute(field, ContractSymbols.Json + "StringEnumMemberNameAttribute")
                ?.ConstructorArguments[0].Value as string ?? field.Name;
            if (unique.Add(name))
            {
                names.Add((JsonNode)name);
            }
        }
        return names.Count == 0 ? Shape("integer") : new()
        {
            ["anyOf"] = new JsonArray(new JsonObject { ["type"] = "string", ["enum"] = names }, Shape("integer")),
        };
    }

    private JsonObject ObjectReference(INamedTypeSymbol type)
    {
        if (!_objectNames.TryGetValue(type, out string? name))
        {
            name = "type" + _objectNames.Count.ToString(CultureInfo.InvariantCulture);
            _objectNames.Add(type, name);
            _definitions[name] = ObjectSchema(type);
        }
        else
        {
            _reusedObjects.Add(name);
        }
        return new JsonObject { ["$ref"] = "#/$defs/" + name };
    }

    private JsonObject ObjectSchema(INamedTypeSymbol type)
    {
        var polymorphic = ContractSymbols.Attribute(type, ContractSymbols.Json + "PolymorphicAttribute");
        var derived = type.GetAttributes().Where(attribute =>
            ContractSymbols.IsAttribute(attribute, ContractSymbols.Json + "DerivedTypeAttribute")).ToArray();
        if (polymorphic is not null || derived.Length != 0 || type.IsAbstract)
        {
            return PolymorphicSchema(type, polymorphic, derived);
        }
        return DeclaredObject(type);
    }

    private JsonObject PolymorphicSchema(INamedTypeSymbol type, AttributeData? options, AttributeData[] derived)
    {
        if (!type.IsAbstract || derived.Length == 0 ||
            ContractSymbols.Option(options, "IgnoreUnrecognizedTypeDiscriminators", false))
        {
            throw ContractSymbols.Unsupported(type, "Polymorphic models require an abstract base and explicit discriminated derived types.");
        }
        string discriminator = ContractSymbols.Option(options, "TypeDiscriminatorPropertyName", "$type");
        var alternatives = new JsonArray();
        var seen = new HashSet<object>();
        foreach (var attribute in derived)
        {
            if (attribute.ConstructorArguments is not [{ Value: INamedTypeSymbol subtype }, { Value: { } id }] ||
                id is not (string or int) || !seen.Add(id) || subtype.IsAbstract || subtype.IsGenericType || !Inherits(subtype, type) ||
                ContractSymbols.Attribute(subtype, ContractSymbols.Json + "DerivedTypeAttribute") is not null)
            {
                throw ContractSymbols.Unsupported(type, "Use unique string or integer discriminators on concrete derived types.");
            }
            JsonObject branch = DeclaredObject(subtype);
            var properties = (JsonObject)branch["properties"]!;
            if (properties.ContainsKey(discriminator))
            {
                throw ContractSymbols.Unsupported(type, $"Discriminator '{discriminator}' conflicts with a serialized property.");
            }
            var kind = new JsonObject
            {
                ["type"] = id is int ? "integer" : "string",
                ["const"] = id is int numeric ? JsonValue.Create(numeric) : JsonValue.Create((string)id),
            };
            properties.Insert(0, discriminator, kind);
            var required = branch["required"] as JsonArray ?? [];
            required.Insert(0, discriminator);
            if (required.Parent is null)
            {
                branch["required"] = required;
            }
            alternatives.Add((JsonNode)branch);
        }
        JsonObject result = new() { ["anyOf"] = alternatives };
        ContractAnnotations.ApplyDescription(result, type, null, _cancellation);
        return result;
    }

    private static bool Inherits(INamedTypeSymbol subtype, INamedTypeSymbol parent)
    {
        for (var current = subtype.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, parent))
            {
                return true;
            }
        }
        return false;
    }

    private JsonObject DeclaredObject(INamedTypeSymbol type)
    {
        var parameters = ConstructorParameters(type);
        var properties = new JsonObject();
        var required = new JsonArray();
        bool requiredParameters = ContractSymbols.Option(_options, "RespectRequiredConstructorParameters", false);
        bool disallowUnmapped = ContractSymbols.Option(_options, "UnmappedMemberHandling", 0) == (int)JsonUnmappedMemberHandling.Disallow;
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        for (INamedTypeSymbol? current = type; current is { SpecialType: SpecialType.None }; current = current.BaseType)
        {
            CheckSerializerAttributes(current);
            foreach (ISymbol member in current.GetMembers())
            {
                if (MemberType(member) is not { } memberType || !hidden.Add(member.Name))
                {
                    continue;
                }
                var ignore = ContractSymbols.Attribute(member, ContractSymbols.Json + "IgnoreAttribute");
                if (ignore is not null && ContractSymbols.Option(ignore, "Condition", (int)JsonIgnoreCondition.Always)
                    == (int)JsonIgnoreCondition.Always)
                {
                    continue;
                }
                CheckSerializerAttributes(member);
                string name = ContractSymbols.Attribute(member, ContractSymbols.Json + "PropertyNameAttribute")
                    ?.ConstructorArguments[0].Value as string ?? _namingPolicy?.ConvertName(member.Name) ?? member.Name;
                if (properties.ContainsKey(name))
                {
                    throw ContractSymbols.Unsupported(member, $"Duplicate JSON property name '{name}'.");
                }
                var parameter = parameters.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, member.Name, StringComparison.OrdinalIgnoreCase) &&
                    SymbolEqualityComparer.Default.Equals(candidate.Type, memberType));
                JsonObject schema = SchemaFor(memberType, AllowsNull(parameter?.Type ?? memberType));
                ContractAnnotations.Apply(schema, memberType, member, parameter, _cancellation);
                properties.Add(name, schema);
                if (member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true } ||
                    ContractSymbols.Attribute(member, ContractSymbols.Json + "RequiredAttribute") is not null ||
                    requiredParameters && parameter is { IsOptional: false })
                {
                    required.Add((JsonNode)name);
                }
            }
        }

        JsonObject result = new() { ["type"] = "object", ["properties"] = properties };
        if (required.Count != 0)
        {
            result["required"] = required;
        }
        var unmapped = ContractSymbols.Attribute(type, ContractSymbols.Json + "UnmappedMemberHandlingAttribute");
        if (unmapped?.ConstructorArguments is [{ Value: int handling }])
        {
            disallowUnmapped = handling == (int)JsonUnmappedMemberHandling.Disallow;
        }
        if (disallowUnmapped)
        {
            result["additionalProperties"] = false;
        }
        ContractAnnotations.ApplyDescription(result, type, null, _cancellation);
        return result;
    }

    private ITypeSymbol? MemberType(ISymbol member)
    {
        if (member.IsStatic || member.IsImplicitlyDeclared || member is not (IPropertySymbol or IFieldSymbol))
        {
            return null;
        }
        bool include = ContractSymbols.Attribute(member, ContractSymbols.Json + "IncludeAttribute") is not null;
        if (!include && member.DeclaredAccessibility != Accessibility.Public)
        {
            return null;
        }
        return member switch
        {
            IPropertySymbol { IsIndexer: false } property
                when include || property.GetMethod?.DeclaredAccessibility == Accessibility.Public ||
                    property.SetMethod?.DeclaredAccessibility == Accessibility.Public
                => property.Type,
            IFieldSymbol field when include || ContractSymbols.Option(_options, "IncludeFields", false) => field.Type,
            _ => null,
        };
    }

    private static ImmutableArray<IParameterSymbol> ConstructorParameters(INamedTypeSymbol type)
    {
        var selected = type.InstanceConstructors.FirstOrDefault(constructor =>
            ContractSymbols.Attribute(constructor, ContractSymbols.Json + "ConstructorAttribute") is not null);
        if (selected is null && type.IsReferenceType)
        {
            var publicConstructors = type.InstanceConstructors.Where(constructor =>
                constructor.DeclaredAccessibility == Accessibility.Public).ToArray();
            if (publicConstructors is [var only])
            {
                selected = only;
            }
            else if (!publicConstructors.Any(static constructor => constructor.Parameters.IsEmpty))
            {
                throw ContractSymbols.Unsupported(type, "Select a deserialization constructor with [JsonConstructor].");
            }
        }
        return selected?.Parameters ?? [];
    }

    private static void CheckSerializerAttributes(ISymbol symbol)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            for (var type = attribute.AttributeClass; type is not null; type = type.BaseType)
            {
                if (type.ToDisplayString() is ContractSymbols.Json + "ConverterAttribute" or ContractSymbols.Json + "ExtensionDataAttribute" or
                    ContractSymbols.Json + "NumberHandlingAttribute" or ContractSymbols.Json + "ObjectCreationHandlingAttribute")
                {
                    throw ContractSymbols.Unsupported(symbol, $"Unsupported serializer attribute [{attribute.AttributeClass!.Name}].");
                }
            }
        }
    }

    private static bool AllowsNull(ITypeSymbol type) => type.IsReferenceType && type.NullableAnnotation != NullableAnnotation.NotAnnotated;

    private static JsonObject NullableSchema(JsonObject schema)
    {
        if (schema["type"] is JsonValue type)
        {
            schema["type"] = new JsonArray(type.GetValue<string>(), "null");
            return schema;
        }
        if (schema["anyOf"] is JsonArray alternatives)
        {
            alternatives.Add((JsonNode)Shape("null"));
            return schema;
        }
        return new JsonObject { ["anyOf"] = new JsonArray(schema, Shape("null")) };
    }

    private static JsonObject Shape(string type) => new() { ["type"] = type };

    private static JsonObject Formatted(string format) => new() { ["type"] = "string", ["format"] = format };
}
