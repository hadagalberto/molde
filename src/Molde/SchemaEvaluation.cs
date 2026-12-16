using System.Text.Json;

namespace Molde;

internal sealed class SchemaEvaluation(SchemaDocument document, IReadOnlySet<string>? nullSentinels = null)
{
    private const int MaxEvaluationDepth = 256;
    private readonly SchemaWorkBudget _work = new();
    private readonly HashSet<(string Schema, string Instance)> _active = [];
    private readonly List<ValidationError> _errors = [];
    private readonly List<string> _omittedProperties = [];

    public IReadOnlyList<string> OmittedProperties => _omittedProperties;

    public IReadOnlyList<ValidationError> Validate(JsonElement instance, string schemaPath = "")
    {
        Evaluate(instance, "", schemaPath);
        return _errors.AsReadOnly();
    }

    private void Evaluate(JsonElement instance, string location, string schemaPath)
    {
        _work.Consume(schemaPath);
        JsonElement schema = document[schemaPath];
        if (schema.ValueKind == JsonValueKind.False)
        {
            _errors.Add(new ValidationError(location, schemaPath, "The false schema rejects every value."));
        }

        if (schema.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (_active.Count == MaxEvaluationDepth)
        {
            throw new InvalidOperationException($"Schema evaluation exceeded depth {MaxEvaluationDepth} at '{schemaPath}'.");
        }

        if (!_active.Add((schemaPath, location)))
        {
            throw new InvalidOperationException($"A reference cycle at '{schemaPath}' revisits instance location '{location}'.");
        }

        try
        {
            EvaluateSchema(schema, instance, location, schemaPath);
        }
        finally
        {
            _active.Remove((schemaPath, location));
        }
    }

    private void EvaluateSchema(JsonElement schema, JsonElement instance, string location, string path)
    {
        if (schema.TryGetProperty("$ref", out _))
        {
            Evaluate(instance, location, document.ReferenceTarget(JsonPointer.Append(path, "$ref")));
        }

        if (schema.TryGetProperty("type", out JsonElement type))
        {
            bool matches = type.ValueKind == JsonValueKind.Array
                ? type.EnumerateArray().Any(candidate => MatchesType(instance, candidate.GetString()!))
                : MatchesType(instance, type.GetString()!);
            Check(matches, location, path, "type", $"Expected JSON type {type.GetRawText()}.");
        }

        if (schema.TryGetProperty("const", out JsonElement constant))
        {
            Check(Equal(instance, constant), location, path, "const", "Value differs from the constant.");
        }
        if (schema.TryGetProperty("enum", out JsonElement choices))
        {
            Check(choices.EnumerateArray().Any(choice => Equal(instance, choice)),
                location, path, "enum", "Value is not one of the enumerated values.");
        }

        EvaluateApplicators(schema, instance, location, path);
        switch (instance.ValueKind)
        {
            case JsonValueKind.Object:
                EvaluateObject(schema, instance, location, path);
                break;
            case JsonValueKind.Array:
                EvaluateArray(schema, instance, location, path);
                break;
            case JsonValueKind.String:
                EvaluateString(schema, instance.GetString()!, location, path);
                break;
            case JsonValueKind.Number:
                EvaluateNumber(schema, instance, location, path);
                break;
        }
    }

    private void EvaluateApplicators(JsonElement schema, JsonElement instance, string location, string path)
    {
        if (schema.TryGetProperty("allOf", out JsonElement all))
        {
            string branches = JsonPointer.Append(path, "allOf");
            for (int index = 0; index < all.GetArrayLength(); index++)
            {
                Evaluate(instance, location, JsonPointer.Append(branches, index));
            }
        }

        EvaluateChoice(schema, instance, location, path, "anyOf");
        EvaluateChoice(schema, instance, location, path, "oneOf");

        if (schema.TryGetProperty("not", out _))
        {
            Check(!Satisfies(instance, location, JsonPointer.Append(path, "not")),
                location, path, "not", "Value satisfied the forbidden subschema.");
        }
        if (schema.TryGetProperty("if", out _))
        {
            string branch = Satisfies(instance, location, JsonPointer.Append(path, "if")) ? "then" : "else";
            if (schema.TryGetProperty(branch, out _))
            {
                Evaluate(instance, location, JsonPointer.Append(path, branch));
            }
        }
    }

    private void EvaluateChoice(JsonElement schema, JsonElement instance, string location, string path, string keyword)
    {
        if (!schema.TryGetProperty(keyword, out JsonElement choice))
        {
            return;
        }

        bool exactlyOne = keyword == "oneOf";
        int matches = 0;
        string branches = JsonPointer.Append(path, keyword);
        for (int index = 0; index < choice.GetArrayLength(); index++)
        {
            if (Satisfies(instance, location, JsonPointer.Append(branches, index), keepOmissions: !exactlyOne))
            {
                matches++;
                if (!exactlyOne || matches == 2)
                {
                    break;
                }
            }
        }
        Check(matches == 1, location, path, keyword,
            exactlyOne ? "Value must satisfy exactly one alternative." : "Value must satisfy at least one alternative.");
    }

    private void EvaluateObject(JsonElement schema, JsonElement instance, string location, string path)
    {
        CheckCount(schema, instance.GetPropertyCount(), location, path, "minProperties", "maxProperties");
        bool checkRequired = schema.TryGetProperty("required", out JsonElement required);
        bool checkDependentRequired = schema.TryGetProperty("dependentRequired", out JsonElement dependentRequired);
        bool checkDependentSchemas = schema.TryGetProperty("dependentSchemas", out JsonElement dependentSchemas);
        if (checkRequired || checkDependentRequired || checkDependentSchemas)
        {
            CheckObjectDependencies(instance, location, path, required, dependentRequired, dependentSchemas);
        }
        bool checkNames = schema.TryGetProperty("propertyNames", out _);
        bool checkAdditional = schema.TryGetProperty("additionalProperties", out _);
        bool checkProperties = schema.TryGetProperty("properties", out _);
        bool checkPatterns = schema.TryGetProperty("patternProperties", out JsonElement patterns);
        if (!checkNames && !checkAdditional && !checkProperties && !checkPatterns)
        {
            return;
        }

        string propertiesPath = JsonPointer.Append(path, "properties");
        string patternsPath = JsonPointer.Append(path, "patternProperties");
        foreach (JsonProperty property in instance.EnumerateObject())
        {
            _work.Consume(path);
            string name = property.Name;
            string propertyLocation = JsonPointer.Append(location, name);
            if (checkNames)
            {
                string encoded = JsonEncodedText.Encode(name).ToString();
                Evaluate(JsonElement.Parse($"\"{encoded}\""), propertyLocation, JsonPointer.Append(path, "propertyNames"));
            }

            bool matched = checkProperties && document.HasProperty(propertiesPath, name);
            if (matched)
            {
                string propertyPath = JsonPointer.Append(propertiesPath, name);
                Evaluate(property.Value, propertyLocation, propertyPath);
                if (property.Value.ValueKind == JsonValueKind.Null && nullSentinels?.Contains(propertyPath) == true)
                {
                    _omittedProperties.Add(propertyLocation);
                }
            }
            if (checkPatterns)
            {
                foreach (JsonProperty pattern in patterns.EnumerateObject())
                {
                    string patternPath = JsonPointer.Append(patternsPath, pattern.Name);
                    _work.Consume(patternPath);
                    if (document.MatchPattern(patternPath, name))
                    {
                        matched = true;
                        Evaluate(property.Value, propertyLocation, patternPath);
                    }
                }
            }
            if (!matched && checkAdditional)
            {
                Evaluate(property.Value, propertyLocation, JsonPointer.Append(path, "additionalProperties"));
            }
        }
    }

    private void CheckObjectDependencies(JsonElement instance, string location, string path,
        JsonElement required, JsonElement dependentRequired, JsonElement dependentSchemas)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in instance.EnumerateObject())
        {
            _work.Consume(path);
            names.Add(property.Name);
        }
        if (required.ValueKind != JsonValueKind.Undefined)
        {
            CheckRequired(required, names, location, JsonPointer.Append(path, "required"));
        }
        if (dependentRequired.ValueKind != JsonValueKind.Undefined)
        {
            string dependencyPath = JsonPointer.Append(path, "dependentRequired");
            foreach (JsonProperty entry in dependentRequired.EnumerateObject())
            {
                _work.Consume(dependencyPath);
                if (names.Contains(entry.Name))
                {
                    CheckRequired(entry.Value, names, location, JsonPointer.Append(dependencyPath, entry.Name));
                }
            }
        }
        if (dependentSchemas.ValueKind != JsonValueKind.Undefined)
        {
            string dependencyPath = JsonPointer.Append(path, "dependentSchemas");
            foreach (JsonProperty entry in dependentSchemas.EnumerateObject())
            {
                _work.Consume(dependencyPath);
                if (names.Contains(entry.Name))
                {
                    Evaluate(instance, location, JsonPointer.Append(dependencyPath, entry.Name));
                }
            }
        }
    }

    private void CheckRequired(JsonElement required, HashSet<string> names, string location, string keywordLocation)
    {
        foreach (JsonElement item in required.EnumerateArray())
        {
            _work.Consume(keywordLocation);
            string name = item.GetString()!;
            if (!names.Contains(name))
            {
                _errors.Add(new ValidationError(location, keywordLocation, $"Required property '{name}' is missing."));
            }
        }
    }

    private void EvaluateArray(JsonElement schema, JsonElement instance, string location, string path)
    {
        int count = instance.GetArrayLength();
        CheckCount(schema, count, location, path, "minItems", "maxItems");
        if (schema.TryGetProperty("uniqueItems", out JsonElement unique) && unique.GetBoolean())
        {
            CheckUnique(instance, location, path);
        }

        int prefixCount = schema.TryGetProperty("prefixItems", out JsonElement prefix) ? prefix.GetArrayLength() : 0;
        bool checkItems = schema.TryGetProperty("items", out _);
        bool checkContains = schema.TryGetProperty("contains", out _);
        int contained = 0;
        if (prefixCount != 0 || checkItems || checkContains)
        {
            int index = 0;
            foreach (JsonElement item in instance.EnumerateArray())
            {
                string itemLocation = JsonPointer.Append(location, index);
                if (index < prefixCount)
                {
                    Evaluate(item, itemLocation, JsonPointer.Append(JsonPointer.Append(path, "prefixItems"), index));
                }
                else if (checkItems)
                {
                    Evaluate(item, itemLocation, JsonPointer.Append(path, "items"));
                }
                if (checkContains && Satisfies(item, itemLocation, JsonPointer.Append(path, "contains")))
                {
                    contained++;
                }
                index++;
            }
        }

        if (checkContains)
        {
            CheckCount(schema, contained, location, path, "minContains", "maxContains");
            if (!schema.TryGetProperty("minContains", out _))
            {
                Check(contained > 0, location, path, "contains", "No array item satisfies the subschema.");
            }
        }
    }

    private void CheckUnique(JsonElement instance, string location, string path)
    {
        var seen = new HashSet<JsonElement>(InstanceComparer.Instance);
        int index = 0;
        foreach (JsonElement item in instance.EnumerateArray())
        {
            if (!seen.Add(item))
            {
                Check(false, JsonPointer.Append(location, index), path, "uniqueItems", "Item duplicates an earlier array item.");
                return;
            }
            index++;
        }
    }

    private void EvaluateString(JsonElement schema, string value, string location, string path)
    {
        if (schema.TryGetProperty("minLength", out _) || schema.TryGetProperty("maxLength", out _))
        {
            int length = 0;
            foreach (var rune in value.EnumerateRunes())
            {
                length++;
            }
            CheckCount(schema, length, location, path, "minLength", "maxLength");
        }
        if (schema.TryGetProperty("pattern", out _))
        {
            Check(document.MatchPattern(JsonPointer.Append(path, "pattern"), value),
                location, path, "pattern", "String does not match the pattern.");
        }
    }

    private void EvaluateNumber(JsonElement schema, JsonElement instance, string location, string path)
    {
        JsonDecimal? number = null;
        foreach (JsonProperty keyword in schema.EnumerateObject())
        {
            if (keyword.Name is not ("multipleOf" or "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum"))
            {
                continue;
            }

            number ??= JsonDecimal.Parse(instance);
            JsonDecimal bound = JsonDecimal.Parse(keyword.Value);
            bool valid = keyword.Name switch
            {
                "multipleOf" => number.Value.IsMultipleOf(bound),
                "minimum" => number.Value.CompareTo(bound) >= 0,
                "maximum" => number.Value.CompareTo(bound) <= 0,
                "exclusiveMinimum" => number.Value.CompareTo(bound) > 0,
                _ => number.Value.CompareTo(bound) < 0,
            };
            Check(valid, location, path, keyword.Name, $"Number violates {keyword.Name} {keyword.Value.GetRawText()}.");
        }
    }

    private void CheckCount(JsonElement schema, int count, string location, string path, string min, string max)
    {
        if (schema.TryGetProperty(min, out JsonElement minimum))
        {
            Check(JsonDecimal.FromCount(count).CompareTo(JsonDecimal.Parse(minimum)) >= 0, location, path,
                min, $"Count must be at least {minimum.GetRawText()}.");
        }
        if (schema.TryGetProperty(max, out JsonElement maximum))
        {
            Check(JsonDecimal.FromCount(count).CompareTo(JsonDecimal.Parse(maximum)) <= 0, location, path,
                max, $"Count must be at most {maximum.GetRawText()}.");
        }
    }

    private bool Satisfies(JsonElement instance, string location, string path, bool keepOmissions = false)
    {
        int start = _errors.Count;
        int omissions = _omittedProperties.Count;
        Evaluate(instance, location, path);
        int added = _errors.Count - start;
        _errors.RemoveRange(start, added);
        if (added != 0 || !keepOmissions)
        {
            _omittedProperties.RemoveRange(omissions, _omittedProperties.Count - omissions);
        }
        return added == 0;
    }

    private void Check(bool valid, string location, string path, string keyword, string message)
    {
        if (!valid)
        {
            _errors.Add(new ValidationError(location, JsonPointer.Append(path, keyword), message));
        }
    }

    private static bool MatchesType(JsonElement value, string type) => type switch
    {
        "null" => value.ValueKind == JsonValueKind.Null,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "number" => value.ValueKind == JsonValueKind.Number,
        "string" => value.ValueKind == JsonValueKind.String,
        _ => value.ValueKind == JsonValueKind.Number && JsonDecimal.Parse(value).IsInteger,
    };

    private static bool Equal(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }

        switch (left.ValueKind)
        {
            case JsonValueKind.Number:
                return JsonDecimal.Parse(left) == JsonDecimal.Parse(right);
            case JsonValueKind.Array:
                return left.GetArrayLength() == right.GetArrayLength() &&
                    left.EnumerateArray().Zip(right.EnumerateArray()).All(pair => Equal(pair.First, pair.Second));
            case JsonValueKind.Object:
                return left.GetPropertyCount() == right.GetPropertyCount() && left.EnumerateObject().All(property =>
                    right.TryGetProperty(property.Name, out JsonElement value) && Equal(property.Value, value));
            default:
                return JsonElement.DeepEquals(left, right);
        }
    }

    private sealed class InstanceComparer : IEqualityComparer<JsonElement>
    {
        public static InstanceComparer Instance { get; } = new();

        public bool Equals(JsonElement x, JsonElement y) => Equal(x, y);

        public int GetHashCode(JsonElement element)
        {
            var hash = new HashCode();
            hash.Add(element.ValueKind);
            switch (element.ValueKind)
            {
                case JsonValueKind.Number:
                    hash.Add(JsonDecimal.Parse(element));
                    break;
                case JsonValueKind.String:
                    hash.Add(element.GetString(), StringComparer.Ordinal);
                    break;
                case JsonValueKind.Array:
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        hash.Add(GetHashCode(item));
                    }
                    break;
                case JsonValueKind.Object:
                    // Object equality ignores member order. The sum is order
                    // independent, and each entry mixes the name with its value.
                    int members = 0;
                    foreach (JsonProperty property in element.EnumerateObject())
                    {
                        members = unchecked(members + HashCode.Combine(property.Name, GetHashCode(property.Value)));
                    }
                    hash.Add(element.GetPropertyCount());
                    hash.Add(members);
                    break;
            }
            return hash.ToHashCode();
        }
    }
}
