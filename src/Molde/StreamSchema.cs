using System.Globalization;
using System.Text.Json;

namespace Molde;

// These checks overapproximate the set of valid completions. Only conjunctive
// schema locations are followed, so a failure is also a failure of the whole schema.
internal sealed class StreamSchema(SchemaDocument document)
{
    private readonly Dictionary<string, Rule[]> _rules = new(StringComparer.Ordinal);
    private readonly SchemaWorkBudget _patternWork = new();

    public Rule[] Root => RulesAt("");

    public Rule[] Property(Rule[] parent, string name, StreamPath path, out ValidationError? error)
    {
        error = null;
        var children = new List<Rule[]>();
        foreach (Rule rule in parent)
        {
            JsonElement schema = rule.Schema;
            if (schema.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string properties = rule.Keyword("properties");
            bool matched = document.HasProperty(properties, name);
            if (matched)
            {
                children.Add(RulesAt(JsonPointer.Append(properties, name)));
            }

            if (schema.TryGetProperty("patternProperties", out JsonElement patterns))
            {
                string patternPath = rule.Keyword("patternProperties");
                foreach (JsonProperty pattern in patterns.EnumerateObject())
                {
                    string location = JsonPointer.Append(patternPath, pattern.Name);
                    _patternWork.Consume(location);
                    if (document.MatchPattern(location, name))
                    {
                        children.Add(RulesAt(location));
                        matched = true;
                    }
                }
            }

            if (!matched && schema.TryGetProperty("additionalProperties", out JsonElement additional))
            {
                if (additional.ValueKind == JsonValueKind.False)
                {
                    error = rule.Fail(path, "additionalProperties", "Additional properties are forbidden.");
                    return [];
                }
                children.Add(RulesAt(rule.Keyword("additionalProperties")));
            }
        }
        return Combine(children);
    }

    public Rule[] Item(Rule[] parent, int index)
    {
        var children = new List<Rule[]>();
        foreach (Rule rule in parent)
        {
            JsonElement schema = rule.Schema;
            if (schema.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            if (schema.TryGetProperty("prefixItems", out JsonElement prefix) && index < prefix.GetArrayLength())
            {
                children.Add(RulesAt(JsonPointer.Append(rule.Keyword("prefixItems"), index)));
            }
            else if (schema.TryGetProperty("items", out _))
            {
                children.Add(RulesAt(rule.Keyword("items")));
            }
        }
        return Combine(children);
    }

    private static Rule[] Combine(List<Rule[]> children) => children switch
    {
        [] => [],
        [var rules] => rules,
        _ => [.. children.SelectMany(rules => rules).DistinctBy(rule => rule.Location, StringComparer.Ordinal)],
    };

    private Rule[] RulesAt(string location)
    {
        if (!_rules.TryGetValue(location, out Rule[]? rules))
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>();
            var found = new List<Rule>();
            pending.Push(location);
            while (pending.TryPop(out string? path))
            {
                if (!visited.Add(path))
                {
                    continue;
                }

                JsonElement schema = document[path];
                if (schema.ValueKind == JsonValueKind.True)
                {
                    continue;
                }
                var rule = new Rule(schema, path);
                found.Add(rule);
                if (schema.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                if (schema.TryGetProperty("allOf", out JsonElement all))
                {
                    for (int index = all.GetArrayLength() - 1; index >= 0; index--)
                    {
                        pending.Push(JsonPointer.Append(rule.Keyword("allOf"), index));
                    }
                }
                if (schema.TryGetProperty("$ref", out _))
                {
                    pending.Push(document.ReferenceTarget(rule.Keyword("$ref")));
                }
            }
            rules = [.. found];
            _rules.Add(location, rules);
        }
        return rules;
    }

    internal sealed class Rule
    {
        private readonly HashSet<JsonValueKind>? _types;
        private readonly HashSet<JsonValueKind>? _enumKinds;

        public Rule(JsonElement schema, string location)
        {
            Schema = schema;
            Location = location;
            if (schema.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (schema.TryGetProperty("type", out JsonElement type))
            {
                string[] names = type.ValueKind == JsonValueKind.Array ?
                    type.EnumerateArray().Select(item => item.GetString()!).ToArray() : [type.GetString()!];
                _types = names.Select(Kind).ToHashSet();
                if (_types.Contains(JsonValueKind.True))
                {
                    _types.Add(JsonValueKind.False);
                }
                RequiresInteger = names.Contains("integer", StringComparer.Ordinal) && !names.Contains("number", StringComparer.Ordinal);
            }
            if (schema.TryGetProperty("enum", out JsonElement values))
            {
                _enumKinds = values.EnumerateArray().Select(value => value.ValueKind).ToHashSet();
                EnumStrings = values.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
                    .Select(value => value.GetString()!).ToArray();
            }
            if (schema.TryGetProperty("maxLength", out JsonElement maximum))
            {
                MaxLength = ReadMaximum(maximum);
            }
        }

        public JsonElement Schema { get; }
        public string Location { get; }
        public bool RequiresInteger { get; }
        public string[]? EnumStrings { get; }
        public int MaxLength { get; } = int.MaxValue;

        public string Keyword(string name) => JsonPointer.Append(Location, name);

        public ValidationError Fail(StreamPath path, string keyword, string message) => new(path.ToString(), Keyword(keyword), message);

        public ValidationError? CheckKind(JsonValueKind kind, StreamPath path)
        {
            if (Schema.ValueKind == JsonValueKind.False)
            {
                return new(path.ToString(), Location, "The boolean schema forbids this value.");
            }
            if (_types is not null && !_types.Contains(kind))
            {
                return Fail(path, "type", "The JSON value starts with a token of a forbidden type.");
            }
            if (_enumKinds is not null && !_enumKinds.Contains(kind))
            {
                return Fail(path, "enum", "No enum value has this JSON type or literal.");
            }
            return null;
        }

        private static JsonValueKind Kind(string name) => name switch
        {
            "object" => JsonValueKind.Object,
            "array" => JsonValueKind.Array,
            "string" => JsonValueKind.String,
            "number" or "integer" => JsonValueKind.Number,
            "boolean" => JsonValueKind.True,
            _ => JsonValueKind.Null,
        };

        private static int ReadMaximum(JsonElement maximum)
        {
            JsonDecimal number = JsonDecimal.Parse(maximum);
            if (number.CompareTo(JsonDecimal.FromCount(int.MaxValue)) >= 0)
            {
                return int.MaxValue;
            }
            int value = int.Parse(number.Digits, CultureInfo.InvariantCulture);
            for (int shift = 0; shift < (int)number.Exponent; shift++)
            {
                value *= 10;
            }
            return value;
        }
    }

    // Each candidate compares only the newly decoded UTF-16 units. Each call
    // receives one complete Unicode scalar for maxLength accounting.
    internal sealed class StringCheck(Rule rule)
    {
        private readonly List<string>? _candidates = rule.EnumStrings is { } values ? [.. values] : null;
        private int _position;
        private int _length;

        public ValidationError? Append(StreamPath path, char first, char? second)
        {
            if (++_length > rule.MaxLength)
            {
                return rule.Fail(path, "maxLength", "The string already exceeds its maximum length.");
            }
            Match(first);
            if (second is { } low)
            {
                Match(low);
            }
            return _candidates is { Count: 0 } ? EnumError(path) : null;
        }

        public ValidationError? Close(StreamPath path) =>
            _candidates is not null && !_candidates.Exists(candidate => candidate.Length == _position) ? EnumError(path) : null;

        private ValidationError EnumError(StreamPath path) => rule.Fail(path, "enum", "The string cannot match any enum value.");

        private void Match(char character)
        {
            if (_candidates is null)
            {
                return;
            }
            for (int index = _candidates.Count - 1; index >= 0; index--)
            {
                string candidate = _candidates[index];
                if (candidate.Length <= _position || candidate[_position] != character)
                {
                    _candidates[index] = _candidates[^1];
                    _candidates.RemoveAt(_candidates.Count - 1);
                }
            }
            _position++;
        }
    }
}
