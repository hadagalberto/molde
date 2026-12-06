using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Molde;

internal sealed class DialectCompiler(SchemaDocument source, SchemaDialect dialect)
{
    internal const string WrapperProperty = "value";
    private const int MaxExpandedNodes = 20_000;
    private const int MaxSnapshotLength = 16 * 1024 * 1024;
    private const int MaxWireSchemaDepth = 60;
    private const int MaxInlineDepth = 256;
    private static readonly JsonElement Null = JsonElement.Parse("null");
    private readonly List<SchemaTransform> _transforms = [];
    private readonly HashSet<string> _nullSentinels = new(StringComparer.Ordinal);
    private readonly HashSet<string> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _definitionNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reservedNames = new(StringComparer.Ordinal);
    private readonly List<(string Path, string Name)> _definitions = [];
    private readonly bool _openAi = dialect == SchemaDialect.OpenAIStrict;
    private readonly bool _anthropic = DialectRules.IsAnthropic(dialect);
    private readonly bool _openApi = dialect == SchemaDialect.GeminiResponseSchema;
    private readonly bool _inline = dialect is SchemaDialect.GeminiResponseSchema or SchemaDialect.Ollama;
    private string _root = "";
    private bool _wrapped;
    private int _expandedNodes;
    private int _remainingSnapshotLength = MaxSnapshotLength;

    public CompiledSchema Compile()
    {
        _root = FindRoot();
        bool objectRoot = IsObjectRoot(source[_root]);
        _wrapped = _openAi && !objectRoot;
        bool tool = dialect == SchemaDialect.AnthropicTool;
        bool nullableToolRoot = tool && IsNullableObjectRoot(source[_root]);
        if (tool && !objectRoot && !nullableToolRoot)
        {
            throw Unsupported(_root, "Strict tool inputs require an object root.");
        }

        ReserveDefinitions();
        string wireRoot = _wrapped ? "/properties/" + WrapperProperty : "";
        JsonObject schema = Build(_root, wireRoot, depth: _wrapped ? 2 : 0);
        if (tool && schema["type"] is JsonArray)
        {
            schema["type"] = "object";
            Record(JsonPointer.Append(_root, "type"), "require-tool-object-root", source[_root].GetProperty("type"),
                schema["type"], nullableToolRoot ? SchemaSemanticImpact.ProviderRestriction : SchemaSemanticImpact.None);
        }
        if (_wrapped)
        {
            JsonObject wrapper = new()
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { [WrapperProperty] = schema },
                ["required"] = new JsonArray(WrapperProperty),
                ["additionalProperties"] = false,
            };
            Record("", "wrap-root", Snapshot(schema), wrapper, SchemaSemanticImpact.WireShape);
            schema = wrapper;
        }
        if (_root.Length != 0)
        {
            Record("/$ref", "promote-root-reference", source[""].GetProperty("$ref"), null);
            if (source[""].TryGetProperty("$schema", out JsonElement declaration))
            {
                Record("/$schema", "drop-keyword", declaration, null);
            }
        }

        var definitions = new JsonObject();
        for (int index = 0; index < _definitions.Count; index++)
        {
            (string path, string name) = _definitions[index];
            string wirePath = JsonPointer.Append("/$defs", name);
            definitions.Add(name, Build(path, wirePath, depth: 2));
        }
        if (definitions.Count != 0)
        {
            schema.Add("$defs", definitions);
        }

        JsonElement result = Snapshot(schema);
        SchemaDocument? wire = _openAi || _anthropic || dialect == SchemaDialect.Gemini
            ? new SchemaDocument(result)
            : null;
        if (wire is not null)
        {
            ProviderSchemaLimits.Check(wire, dialect);
        }
        return new CompiledSchema(dialect, result, source, _transforms.AsReadOnly(),
            _openAi || _anthropic ? wire : null, _openAi ? _nullSentinels : null, _wrapped);
    }

    private string FindRoot()
    {
        if (!_openAi && dialect != SchemaDialect.AnthropicTool)
        {
            return "";
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        string path = "";
        while (IsReferenceAlias(source[path]))
        {
            if (!visited.Add(path))
            {
                throw Unsupported(path, "The root reference cycle does not describe an instance.");
            }
            path = source.ReferenceTarget(JsonPointer.Append(path, "$ref"));
        }
        return path;
    }

    private void ReserveDefinitions()
    {
        if (source[""].ValueKind != JsonValueKind.Object || !source[""].TryGetProperty("$defs", out JsonElement definitions))
        {
            return;
        }
        foreach (JsonProperty definition in definitions.EnumerateObject())
        {
            string path = JsonPointer.Append("/$defs", definition.Name);
            _reservedNames.Add(definition.Name);
            if (_inline || path == _root)
            {
                Record(path, "remove-definition", definition.Value, null);
            }
            else
            {
                AddDefinition(path, definition.Name);
            }
        }
    }

    private JsonObject Build(string path, string wirePath, int depth, IReadOnlyList<string>? inherited = null)
    {
        if (depth > MaxWireSchemaDepth || ++_expandedNodes > MaxExpandedNodes)
        {
            throw Unsupported(path, $"Provider schema expansion exceeds {MaxWireSchemaDepth} JSON levels or {MaxExpandedNodes} schema nodes.");
        }
        if (_active.Count == MaxInlineDepth)
        {
            throw Unsupported(path, $"Reference expansion exceeds {MaxInlineDepth} nested schemas and reference hops.");
        }
        JsonElement node = source[path];
        if (node.ValueKind != JsonValueKind.Object)
        {
            throw Unsupported(path, "Boolean schemas require an explicit type or structure for this provider.");
        }
        if (!_active.Add(path))
        {
            throw Unsupported(path, "A reference cycle cannot be inlined for this dialect.");
        }
        try
        {
            return BuildObject(node, path, wirePath, depth, inherited ?? []);
        }
        finally
        {
            _active.Remove(path);
        }
    }

    private JsonObject BuildObject(JsonElement node, string path, string wirePath, int depth, IReadOnlyList<string> inherited)
    {
        if (node.TryGetProperty("$ref", out JsonElement reference))
        {
            if (inherited.Count != 0 && !_inline)
            {
                throw Unsupported(path, "A union branch reference cannot carry the required properties of its union.");
            }
            return BuildReference(node, reference, path, wirePath, depth, inherited);
        }
        if (node.TryGetProperty("anyOf", out _) && node.TryGetProperty("oneOf", out _))
        {
            throw Unsupported(path, "Intersecting anyOf and oneOf are outside the provider profile.");
        }

        var result = new JsonObject();
        bool hasChoice = node.TryGetProperty("anyOf", out _) || node.TryGetProperty("oneOf", out _);
        node.TryGetProperty("type", out JsonElement type);
        // A union's sibling `required` applies to the same instance as each branch.
        // Distributing it into the branches preserves the accepted instances.
        IReadOnlyList<string> required = Union(RequiredList(node), inherited);
        IReadOnlyList<string> branchRequired = hasChoice ? required : [];
        foreach (JsonProperty keyword in node.EnumerateObject())
        {
            string location = JsonPointer.Append(path, keyword.Name);
            string wireLocation = JsonPointer.Append(wirePath, keyword.Name);
            if (!DialectRules.AppliesToType(keyword, type))
            {
                Record(location, "drop-inapplicable-keyword", keyword.Value, null);
                continue;
            }
            if (hasChoice && keyword.Name is not ("anyOf" or "oneOf" or "$defs") && !DialectRules.IsAnnotation(keyword.Name))
            {
                if (keyword.Name == "required" && !node.TryGetProperty("properties", out _))
                {
                    Record(location, "distribute-required", keyword.Value, null);
                    continue;
                }
                if (keyword.Name is "properties" or "items" or "required")
                {
                    throw Unsupported(location, "A union with sibling properties, items or required needs explicit branches.");
                }
                Drop(keyword, location);
                continue;
            }
            switch (keyword.Name)
            {
                case "$defs":
                    if (path.Length != 0)
                    {
                        Record(location, "relocate-definitions", keyword.Value, null);
                    }
                    break;
                case "properties":
                    result.Add("properties", BuildProperties(keyword.Value, required, location, wireLocation, depth));
                    break;
                case "anyOf" or "oneOf":
                    JsonArray branches = BuildArray(keyword.Value, location, JsonPointer.Append(wirePath, "anyOf"), depth, branchRequired);
                    result.Add("anyOf", branches);
                    if (keyword.Name == "oneOf")
                    {
                        Record(location, "one-of-to-any-of", keyword.Value, branches, SchemaSemanticImpact.PostValidation);
                    }
                    break;
                case "additionalProperties" when _openAi || _anthropic:
                    if (keyword.Value.ValueKind == JsonValueKind.Object || keyword.Value.ValueKind == JsonValueKind.True &&
                        (!node.TryGetProperty("properties", out JsonElement declared) || declared.GetPropertyCount() == 0))
                    {
                        throw Unsupported(location, "The provider requires a closed object and cannot represent a dictionary of arbitrary keys.");
                    }
                    result.Add(keyword.Name, Copy(keyword.Value));
                    break;
                case "patternProperties" when _openAi || _anthropic:
                    throw Unsupported(location, "The provider requires a closed object and cannot generate arbitrary keys.");
                case "items" when dialect == SchemaDialect.Gemini && keyword.Value.ValueKind == JsonValueKind.False &&
                    node.TryGetProperty("prefixItems", out _):
                    break; // Applied as a bound after the tuple's other keywords have been read.
                case "items" when dialect == SchemaDialect.Gemini && keyword.Value.ValueKind == JsonValueKind.True:
                    Record(location, "drop-unconstrained-items", keyword.Value, null);
                    break;
                default:
                    AddKeyword(result, node, keyword, location, wireLocation, depth);
                    break;
            }
        }

        if (result["prefixItems"] is JsonArray prefix && node.TryGetProperty("items", out JsonElement items) && items.ValueKind == JsonValueKind.False)
        {
            JsonNode? maximum = result["maxItems"];
            if (maximum is null ||
                JsonDecimal.Parse(Snapshot(maximum)).CompareTo(JsonDecimal.FromCount(prefix.Count)) > 0)
            {
                JsonElement? previous = maximum is null ? null : Snapshot(maximum);
                result["maxItems"] = prefix.Count;
                Record(JsonPointer.Append(path, "maxItems"), "limit-tuple-length", previous, result["maxItems"]);
            }
            Record(JsonPointer.Append(path, "items"), "replace-closed-tuple-items", items, null);
        }
        NormalizeShape(result, node, path, hasChoice, hasChoice ? [] : required, distribute: !hasChoice && inherited.Count != 0);
        return result;
    }

    // Writes the inherited names into an object branch. `required` ignores other
    // instance types, so a branch that cannot accept an object needs no change.
    private void DistributeRequired(JsonObject result, JsonElement node, string path, IReadOnlyList<string> required)
    {
        if (!HasType(result["type"], "object"))
        {
            if (result["type"] is null && (Values(result["enum"]).Any(value => value is JsonObject) || result["const"] is JsonObject || result.ContainsKey("allOf")))
            {
                throw Unsupported(path, "An untyped union branch cannot carry the required properties of its union.");
            }
            return;
        }
        if (_openAi)
        {
            return; // Every declared property is already required.
        }
        JsonElement? before = node.TryGetProperty("required", out JsonElement original) ? original : null;
        if (before is null || before.Value.GetArrayLength() != required.Count)
        {
            result["required"] = new JsonArray([.. required.Select(name => JsonValue.Create(name))]);
            Record(JsonPointer.Append(path, "required"), "distribute-required", before, result["required"]);
        }
    }

    private static JsonArray Values(JsonNode? array) => array as JsonArray ?? [];

    private static IReadOnlyList<string> Union(IReadOnlyList<string> local, IReadOnlyList<string> inherited) =>
        inherited.Count == 0 ? local : [.. local.Concat(inherited).Distinct(StringComparer.Ordinal)];

    private static List<string> RequiredList(JsonElement node) => node.TryGetProperty("required", out JsonElement required)
        ? [.. required.EnumerateArray().Select(item => item.GetString()!)]
        : [];

    private JsonObject BuildReference(JsonElement node, JsonElement reference, string path, string wirePath, int depth,
        IReadOnlyList<string> inherited)
    {
        string location = JsonPointer.Append(path, "$ref");
        string target = source.ReferenceTarget(location);
        if (_inline)
        {
            JsonObject expanded = Build(target, wirePath, depth, inherited);
            Record(location, "inline-reference", reference, expanded);
            foreach (JsonProperty annotation in node.EnumerateObject().Where(property => property.Name is "description" or "title"))
            {
                expanded[annotation.Name] = Copy(annotation.Value);
            }
            DropReferenceSiblings(node, path, keepAnnotations: true);
            return expanded;
        }

        string pointer = !_wrapped && (target == _root || target.Length == 0) ? "#" : DefinitionReference(target);
        var result = new JsonObject { ["$ref"] = pointer };
        if (!reference.ValueEquals(pointer))
        {
            Record(location, "rebase-reference", reference, result["$ref"]);
        }
        DropReferenceSiblings(node, path, keepAnnotations: false);
        return result;
    }

    private void DropReferenceSiblings(JsonElement node, string path, bool keepAnnotations)
    {
        foreach (JsonProperty property in node.EnumerateObject())
        {
            if (property.Name is not ("$ref" or "$defs") &&
                !(keepAnnotations && property.Name is "description" or "title"))
            {
                Drop(property, JsonPointer.Append(path, property.Name));
            }
        }
    }

    private string DefinitionReference(string target)
    {
        if (!_definitionNames.TryGetValue(target, out string? name))
        {
            int index = _definitionNames.Count;
            do
            {
                name = "ref" + index++.ToString(CultureInfo.InvariantCulture);
            }
            while (!_reservedNames.Add(name));
            AddDefinition(target, name);
            Record(target, "hoist-reference-target", source[target], JsonValue.Create("#/$defs/" + name));
        }
        return "#/$defs/" + Uri.EscapeDataString(JsonPointer.Append("", name)[1..]);
    }

    private void AddDefinition(string path, string name)
    {
        _definitionNames.Add(path, name);
        _definitions.Add((path, name));
    }

    private void AddKeyword(JsonObject result, JsonElement sourceNode, JsonProperty keyword, string path, string wirePath, int depth)
    {
        if (keyword.Name == "enum" && keyword.Value.GetArrayLength() == 0)
        {
            throw Unsupported(path, "An empty enum has no generatable values.");
        }
        if (!DialectRules.Keep(dialect, sourceNode, keyword))
        {
            Drop(keyword, path);
            return;
        }
        JsonNode? value = keyword.Name switch
        {
            "items" => Build(path, wirePath, depth + 1),
            "additionalProperties" when keyword.Value.ValueKind == JsonValueKind.Object => Build(path, wirePath, depth + 1),
            "allOf" or "prefixItems" => BuildArray(keyword.Value, path, wirePath, depth),
            _ => Copy(keyword.Value),
        };
        if ((_openApi || dialect == SchemaDialect.Gemini) && keyword.Name == "const")
        {
            if (sourceNode.TryGetProperty("enum", out _))
            {
                Drop(keyword, path);
                return;
            }
            var choices = new JsonArray(value);
            result.Add("enum", choices);
            Record(path, "const-to-enum", keyword.Value, choices);
        }
        else
        {
            result.Add(keyword.Name, value);
        }
    }

    private JsonObject BuildProperties(JsonElement properties, IReadOnlyList<string> required, string path, string wirePath, int depth)
    {
        var result = new JsonObject();
        foreach (JsonProperty property in properties.EnumerateObject())
        {
            string child = JsonPointer.Append(path, property.Name);
            string wireChild = JsonPointer.Append(wirePath, property.Name);
            bool optionalNull = _openAi && !required.Contains(property.Name) && RejectsNull(child);
            bool inlineType = optionalNull && CanExtendType(property.Value);
            string valuePath = optionalNull && !inlineType ? wireChild + "/anyOf/0" : wireChild;
            JsonObject compiled = Build(child, valuePath, depth + (optionalNull && !inlineType ? 4 : 2));
            if (optionalNull)
            {
                JsonElement before = Snapshot(compiled);
                compiled = inlineType ? ExtendType(compiled) : new JsonObject
                {
                    ["anyOf"] = new JsonArray(compiled, new JsonObject { ["type"] = "null" }),
                };
                _nullSentinels.Add(wireChild);
                Record(child, "optional-as-null", before, compiled, SchemaSemanticImpact.WireShape);
            }
            result.Add(property.Name, compiled);
        }
        return result;
    }

    private bool RejectsNull(string path)
    {
        try
        {
            return new SchemaEvaluation(source).Validate(Null, path).Count != 0;
        }
        catch (InvalidOperationException error)
        {
            throw new NotSupportedException($"{dialect} schema at '{path}'. Cannot determine if the property accepts null.", error);
        }
    }

    private static bool CanExtendType(JsonElement property) => property.ValueKind == JsonValueKind.Object &&
        property.TryGetProperty("type", out _) && !property.TryGetProperty("$ref", out _) &&
        !property.TryGetProperty("anyOf", out _) && !property.TryGetProperty("oneOf", out _) &&
        !property.TryGetProperty("const", out _);

    private static JsonObject ExtendType(JsonObject schema)
    {
        if (schema["type"] is JsonArray types)
        {
            if (!types.Any(type => HasType(type, "null")))
            {
                types.Add((JsonNode?)JsonValue.Create("null"));
            }
        }
        else if (!HasType(schema["type"], "null"))
        {
            JsonNode type = schema["type"]!.DeepClone();
            schema["type"] = new JsonArray(type, "null");
        }
        if (schema["enum"] is JsonArray choices && !choices.Contains(null))
        {
            choices.Add((JsonNode?)null);
        }
        return schema;
    }

    private JsonArray BuildArray(JsonElement array, string path, string wirePath, int depth, IReadOnlyList<string>? inherited = null)
    {
        var result = new JsonArray();
        for (int index = 0; index < array.GetArrayLength(); index++)
        {
            result.Add((JsonNode)Build(JsonPointer.Append(path, index), JsonPointer.Append(wirePath, index), depth + 2, inherited));
        }
        return result;
    }

    private void NormalizeShape(JsonObject result, JsonElement node, string path, bool hasChoice, IReadOnlyList<string> required,
        bool distribute)
    {
        if (result["allOf"] is JsonArray intersections)
        {
            CheckIntersection(result, intersections, path);
        }

        JsonNode? type = result["type"];
        bool objectType = HasType(type, "object");
        bool arrayType = HasType(type, "array");
        if (type is null && !hasChoice && (result.ContainsKey("properties") || node.TryGetProperty("additionalProperties", out _)))
        {
            result["type"] = type = JsonValue.Create("object");
            objectType = true;
            Record(JsonPointer.Append(path, "type"), "infer-object-type", null, type, SchemaSemanticImpact.ProviderRestriction);
        }
        if (objectType)
        {
            NormalizeProperties(result, node, path, required);
        }
        if (arrayType && !result.ContainsKey("items") && !result.ContainsKey("prefixItems"))
        {
            throw Unsupported(JsonPointer.Append(path, "items"), "An array requires a representable item schema.");
        }
        if (type is null && !hasChoice && !result.ContainsKey("allOf") && !result.ContainsKey("enum") && !result.ContainsKey("const"))
        {
            throw Unsupported(path, "The provider requires a type, a literal, or a supported union.");
        }

        if (distribute)
        {
            DistributeRequired(result, node, path, required);
        }

        if (_openApi)
        {
            ConvertOpenApi(result, path);
        }
        else if (_openAi && type is JsonArray types)
        {
            NormalizeOpenAiType(result, types, path);
        }
    }

    private void NormalizeOpenAiType(JsonObject result, JsonArray types, string path)
    {
        string location = JsonPointer.Append(path, "type");
        JsonElement before = Snapshot(types);
        if (types.Count == 1)
        {
            result["type"] = types[0]!.DeepClone();
        }
        else if (types.Count != 2 || !HasType(types, "null"))
        {
            throw Unsupported(location, "Use anyOf for an OpenAI union with multiple non-null types.");
        }
        else if (HasType(types[0], "null"))
        {
            result["type"] = new JsonArray(types[1]!.DeepClone(), "null");
        }
        else
        {
            return;
        }
        Record(location, "normalize-openai-type", before, result["type"]);
    }

    private void NormalizeProperties(JsonObject result, JsonElement node, string path, IReadOnlyList<string> required)
    {
        var properties = result["properties"] as JsonObject;
        if (required.Any(name => properties?.ContainsKey(name) != true))
        {
            throw Unsupported(JsonPointer.Append(path, "required"), "Required property names must be declared in properties.");
        }
        if (_openAi)
        {
            if (properties is null)
            {
                properties = new JsonObject();
                result.Add("properties", properties);
                Record(JsonPointer.Append(path, "properties"), "declare-properties", null, properties);
            }
            JsonElement? previous = node.TryGetProperty("required", out JsonElement original) ? original : null;
            if (previous is null || previous.Value.GetArrayLength() != properties.Count)
            {
                var all = new JsonArray([.. properties.Select(property => JsonValue.Create(property.Key))]);
                result["required"] = all;
                Record(JsonPointer.Append(path, "required"), "require-all-properties", previous, all, SchemaSemanticImpact.WireShape);
            }
        }
        if (_openAi || _anthropic)
        {
            CheckDroppedNames(node, path, properties);
        }
        if ((_openAi || _anthropic) && result["additionalProperties"]?.GetValue<bool>() != false)
        {
            string location = JsonPointer.Append(path, "additionalProperties");
            JsonElement? before = node.TryGetProperty("additionalProperties", out JsonElement original) ? original : null;
            result["additionalProperties"] = false;
            Record(location, "close-object", before, result["additionalProperties"], SchemaSemanticImpact.ProviderRestriction);
        }
    }

    // The provider closes this object, so it can only contain declared properties.
    // In-place keywords that the provider drops may name other members. Their
    // assertions remain in post-validation, but a document that needs such a member
    // could never be generated. This is a sufficient check, not a satisfiability proof.
    private void CheckDroppedNames(JsonElement node, string path, JsonObject? properties)
    {
        foreach (JsonProperty keyword in node.EnumerateObject())
        {
            IEnumerable<string> subschemas = keyword.Name switch
            {
                "allOf" => Indexes(keyword.Value).Select(index => JsonPointer.Append(JsonPointer.Append(path, "allOf"), index)),
                "if" or "then" or "else" => [JsonPointer.Append(path, keyword.Name)],
                "dependentSchemas" => keyword.Value.EnumerateObject().Select(entry =>
                    JsonPointer.Append(JsonPointer.Append(path, "dependentSchemas"), entry.Name)),
                _ => [],
            };
            var names = new HashSet<string>(StringComparer.Ordinal);
            bool open = false;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            foreach (string subschema in subschemas)
            {
                open |= CollectNames(subschema, names, visited, depth: 0);
            }
            if (keyword.Name == "dependentRequired")
            {
                foreach (JsonProperty dependency in keyword.Value.EnumerateObject())
                {
                    names.UnionWith(dependency.Value.EnumerateArray().Select(name => name.GetString()!));
                }
            }
            string? undeclared = names.FirstOrDefault(name => properties?.ContainsKey(name) != true);
            if (open || undeclared is not null)
            {
                string member = undeclared is null ? "undeclared properties" : $"property '{undeclared}'";
                throw Unsupported(JsonPointer.Append(path, keyword.Name),
                    $"The provider closes this object, so it cannot generate the {member} named by '{keyword.Name}'. Declare it in properties.");
            }
        }
    }

    private bool CollectNames(string path, HashSet<string> names, HashSet<string> visited, int depth)
    {
        JsonElement schema = source[path];
        if (!visited.Add(path) || schema.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        if (depth >= MaxInlineDepth)
        {
            throw Unsupported(path, $"Reference traversal exceeds {MaxInlineDepth} levels while checking closed-object properties.");
        }
        bool open = schema.TryGetProperty("patternProperties", out _) ||
            schema.TryGetProperty("additionalProperties", out JsonElement additional) && additional.ValueKind != JsonValueKind.False;
        if (schema.TryGetProperty("properties", out JsonElement declared))
        {
            names.UnionWith(declared.EnumerateObject().Select(property => property.Name));
        }
        names.UnionWith(Required(schema));
        foreach (JsonProperty keyword in schema.EnumerateObject())
        {
            string location = JsonPointer.Append(path, keyword.Name);
            switch (keyword.Name)
            {
                case "$ref":
                    open |= CollectNames(source.ReferenceTarget(location), names, visited, depth + 1);
                    break;
                case "allOf" or "anyOf" or "oneOf":
                    foreach (int index in Indexes(keyword.Value))
                    {
                        open |= CollectNames(JsonPointer.Append(location, index), names, visited, depth + 1);
                    }
                    break;
                case "if" or "then" or "else":
                    open |= CollectNames(location, names, visited, depth + 1);
                    break;
                case "dependentSchemas":
                    foreach (JsonProperty dependency in keyword.Value.EnumerateObject())
                    {
                        open |= CollectNames(JsonPointer.Append(location, dependency.Name), names, visited, depth + 1);
                    }
                    break;
                case "dependentRequired":
                    foreach (JsonProperty dependency in keyword.Value.EnumerateObject())
                    {
                        names.UnionWith(dependency.Value.EnumerateArray().Select(name => name.GetString()!));
                    }
                    break;
            }
        }
        return open;
    }

    private static IEnumerable<int> Indexes(JsonElement array) => Enumerable.Range(0, array.GetArrayLength());

    private void ConvertOpenApi(JsonObject result, string path)
    {
        JsonNode? type = result["type"];
        JsonElement? beforeType = type is null ? null : Snapshot(type);
        if (type is JsonArray types)
        {
            string[] nonNull = [.. types.Select(type => type!.GetValue<string>()).Where(name => name != "null")];
            if (types.Count > 1 && (nonNull.Length != 1 || types.Count != 2))
            {
                throw Unsupported(JsonPointer.Append(path, "type"), "Use anyOf for OpenAPI unions with multiple non-null types.");
            }
            type = JsonValue.Create(nonNull.Length == 0 ? "null" : nonNull[0]);
            if (types.Count == 2)
            {
                result["nullable"] = true;
                Record(JsonPointer.Append(path, "nullable"), "openapi-nullable", null, result["nullable"]);
            }
        }
        if (type is null && result.ContainsKey("enum"))
        {
            result["type"] = type = JsonValue.Create("string");
            Record(JsonPointer.Append(path, "type"), "infer-enum-type", null, type);
        }
        if (type is not null)
        {
            result["type"] = type.GetValue<string>().ToUpperInvariant();
            Record(JsonPointer.Append(path, "type"), "openapi-type", beforeType ?? Snapshot(type), result["type"]);
        }
        foreach (string name in new[] { "minItems", "maxItems" })
        {
            if (result[name] is { } count)
            {
                JsonElement before = Snapshot(count);
                JsonDecimal number = JsonDecimal.Parse(before);
                if (number.CompareTo(JsonDecimal.Parse(JsonElement.Parse("9223372036854775807"))) > 0)
                {
                    throw Unsupported(JsonPointer.Append(path, name), "The REST field must fit in a signed 64-bit integer.");
                }
                result[name] = number.Digits + new string('0', (int)number.Exponent);
                Record(JsonPointer.Append(path, name), "openapi-integer-string", before, result[name]);
            }
        }
    }

    private void CheckIntersection(JsonObject result, JsonArray branches, string path)
    {
        if (result.Any(entry => entry.Key != "allOf" && !DialectRules.IsAnnotation(entry.Key)) ||
            branches.Count > 1 && branches.Any(branch => branch!.AsObject().Any(entry => entry.Key is not ("type" or "enum" or "const") &&
                !DialectRules.IsAnnotation(entry.Key))) ||
            branches.Select(branch => branch!["type"]?.ToJsonString()).Where(type => type is not null).Distinct(StringComparer.Ordinal).Skip(1).Any())
        {
            throw Unsupported(JsonPointer.Append(path, "allOf"), "Only standalone, compatible Anthropic intersections are supported.");
        }
        if (branches.Count <= 1)
        {
            return;
        }

        JsonElement intersection = Snapshot(result);
        IEnumerable<JsonElement>? candidates = null;
        int candidateCount = int.MaxValue;
        foreach (JsonElement branch in intersection.GetProperty("allOf").EnumerateArray())
        {
            if (branch.TryGetProperty("const", out JsonElement constant))
            {
                candidates = [constant];
                break;
            }
            if (branch.TryGetProperty("enum", out JsonElement choices) && choices.GetArrayLength() < candidateCount)
            {
                candidates = choices.EnumerateArray();
                candidateCount = choices.GetArrayLength();
            }
        }
        if (candidates is not null)
        {
            var document = new SchemaDocument(intersection);
            if (!candidates.Any(candidate => new SchemaEvaluation(document).Validate(candidate).Count == 0))
            {
                throw Unsupported(JsonPointer.Append(path, "allOf"), "The Anthropic intersection has incompatible literals.");
            }
        }
    }

    private void Drop(JsonProperty keyword, string path) => Drop(keyword.Value, keyword.Name, path);

    private void Drop(JsonElement value, string keyword, string path) =>
        Record(path, "drop-keyword", value, null, DialectRules.IsAnnotation(keyword) ? SchemaSemanticImpact.None : SchemaSemanticImpact.PostValidation);

    private void Record(string path, string rule, JsonElement? before, JsonNode? after, SchemaSemanticImpact impact = SchemaSemanticImpact.None) =>
        _transforms.Add(new SchemaTransform(path, rule, before, after is null ? null : Snapshot(after, path), impact));

    private NotSupportedException Unsupported(string path, string reason) => DialectRules.Unsupported(dialect, path, reason);

    internal static HashSet<string> Required(JsonElement node) => node.TryGetProperty("required", out JsonElement required)
        ? required.EnumerateArray().Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal)
        : new HashSet<string>(StringComparer.Ordinal);

    private static bool IsReferenceAlias(JsonElement node) => node.ValueKind == JsonValueKind.Object &&
        node.TryGetProperty("$ref", out _) && node.EnumerateObject().All(property => property.Name is "$schema" or "$defs" or "$ref");

    private static bool IsObjectRoot(JsonElement node) => node.ValueKind == JsonValueKind.Object &&
        (node.TryGetProperty("type", out JsonElement type) &&
         (type.ValueKind == JsonValueKind.String && type.ValueEquals("object") ||
          type.ValueKind == JsonValueKind.Array && type.GetArrayLength() == 1 && type[0].ValueEquals("object")) ||
         !node.TryGetProperty("type", out _) && (node.TryGetProperty("properties", out _) || node.TryGetProperty("additionalProperties", out _))) &&
        !node.TryGetProperty("$ref", out _) && !node.TryGetProperty("anyOf", out _) && !node.TryGetProperty("oneOf", out _);

    private static bool IsNullableObjectRoot(JsonElement node) => node.ValueKind == JsonValueKind.Object &&
        node.TryGetProperty("type", out JsonElement types) && types.ValueKind == JsonValueKind.Array && types.GetArrayLength() == 2 &&
        types.EnumerateArray().Any(type => type.ValueEquals("object")) && types.EnumerateArray().Any(type => type.ValueEquals("null")) &&
        !node.TryGetProperty("$ref", out _) && !node.TryGetProperty("anyOf", out _) && !node.TryGetProperty("oneOf", out _);

    private static bool HasType(JsonNode? node, string type) => node is JsonArray types
        ? types.Any(item => item!.GetValue<string>() == type)
        : node?.GetValue<string>() == type;

    private static JsonNode? Copy(JsonElement value) => JsonNode.Parse(value.GetRawText());

    private JsonElement Snapshot(JsonNode node, string path = "")
    {
        string json = node.ToJsonString();
        if (json.Length > _remainingSnapshotLength)
        {
            throw Unsupported(path, $"Provider schema snapshots exceed {MaxSnapshotLength} UTF-16 code units in total.");
        }
        _remainingSnapshotLength -= json.Length;
        return SchemaDocument.ParseJson(json);
    }
}
