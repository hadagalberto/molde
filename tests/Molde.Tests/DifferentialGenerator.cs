using System.Text.Json.Nodes;

namespace Molde.Tests;

// Generates schemas from Molde's documented draft 2020-12 subset and arbitrary JSON
// instances over a small alphabet, so that generated documents often hit keyword
// boundaries. The generator never consults Molde: JsonSchema.Net is the oracle.
internal static class DifferentialGenerator
{
    private static readonly string[] Types = ["null", "boolean", "integer", "number", "string", "array", "object"];
    private static readonly string[] Names = ["a", "b", "ab", "c"];
    private static readonly string[] Strings = ["", "a", "b", "ab", "ba", "b1", "abc", "é", "\U0001F600", "a\U0001F600"];
    private static readonly string[] Patterns = ["^a", "b$", "[0-9]", "^.{0,2}$", "^(a|b)+$", "\\p{L}"];
    private static readonly JsonNode[] Numbers = [0, 1, -1, 2, 3, 1.5m, 2.0m, -0.5m, 10, 1e2m];

    public static JsonNode Schema(Random random, int depth)
    {
        if (depth == 0 || random.Next(8) == 0)
        {
            return random.Next(4) switch
            {
                0 => JsonValue.Create(random.Next(2) == 0),
                _ => new JsonObject { ["type"] = Types[random.Next(Types.Length)] },
            };
        }

        var schema = new JsonObject();
        int keywords = 1 + random.Next(4);
        for (int index = 0; index < keywords; index++)
        {
            AddKeyword(schema, random, depth - 1);
        }
        return schema;
    }

    private static void AddKeyword(JsonObject schema, Random random, int depth)
    {
        switch (random.Next(34))
        {
            case 0:
                schema["type"] = Types[random.Next(Types.Length)];
                break;
            case 1:
                int first = random.Next(Types.Length);
                schema["type"] = new JsonArray(Types[first], Types[(first + 1 + random.Next(Types.Length - 1)) % Types.Length]);
                break;
            case 2:
                schema["enum"] = new JsonArray(Instance(random, 1), Instance(random, 1), Instance(random, 0));
                break;
            case 3:
                schema["const"] = Instance(random, 1);
                break;
            case 4:
                schema["minimum"] = Number(random);
                break;
            case 5:
                schema["maximum"] = Number(random);
                break;
            case 6:
                schema["exclusiveMinimum"] = Number(random);
                break;
            case 7:
                schema["exclusiveMaximum"] = Number(random);
                break;
            case 8:
                schema["multipleOf"] = random.Next(3) switch { 0 => 0.5m, 1 => 2, _ => 1.5m };
                break;
            case 9:
                schema["minLength"] = random.Next(3);
                break;
            case 10:
                schema["maxLength"] = random.Next(3);
                break;
            case 11:
                schema["pattern"] = Patterns[random.Next(Patterns.Length)];
                break;
            case 12:
                schema["items"] = Schema(random, depth);
                break;
            case 13:
                schema["prefixItems"] = new JsonArray(Schema(random, depth), Schema(random, depth));
                break;
            case 14:
                schema["contains"] = Schema(random, depth);
                break;
            case 15:
                schema["minContains"] = random.Next(3);
                break;
            case 16:
                schema["maxContains"] = random.Next(3);
                break;
            case 17:
                schema["minItems"] = random.Next(3);
                break;
            case 18:
                schema["maxItems"] = random.Next(3);
                break;
            case 19:
                schema["uniqueItems"] = random.Next(2) == 0;
                break;
            case 20:
                var properties = new JsonObject();
                foreach (string name in Names.Where(_ => random.Next(2) == 0))
                {
                    properties[name] = Schema(random, depth);
                }
                schema["properties"] = properties;
                break;
            case 21:
                schema["patternProperties"] = new JsonObject { [Patterns[random.Next(3)]] = Schema(random, depth) };
                break;
            case 22:
                schema["additionalProperties"] = Schema(random, depth);
                break;
            case 23:
                schema["propertyNames"] = Schema(random, depth);
                break;
            case 24:
                schema["required"] = new JsonArray([.. Names.Where(_ => random.Next(3) == 0).Select(name => JsonValue.Create(name))]);
                break;
            case 25:
                schema["dependentRequired"] = new JsonObject { [Names[random.Next(Names.Length)]] = new JsonArray(Names[random.Next(Names.Length)]) };
                break;
            case 26:
                schema["dependentSchemas"] = new JsonObject { [Names[random.Next(Names.Length)]] = Schema(random, depth) };
                break;
            case 27:
                schema["minProperties"] = random.Next(3);
                break;
            case 28:
                schema["maxProperties"] = random.Next(3);
                break;
            case 29:
                schema["allOf"] = new JsonArray(Schema(random, depth), Schema(random, depth));
                break;
            case 30:
                schema["anyOf"] = new JsonArray(Schema(random, depth), Schema(random, depth));
                break;
            case 31:
                schema["oneOf"] = new JsonArray(Schema(random, depth), Schema(random, depth));
                break;
            case 32:
                schema["not"] = Schema(random, depth);
                break;
            default:
                schema["if"] = Schema(random, depth);
                if (random.Next(2) == 0)
                {
                    schema["then"] = Schema(random, depth);
                }
                if (random.Next(2) == 0)
                {
                    schema["else"] = Schema(random, depth);
                }
                break;
        }
    }

    private static JsonNode Number(Random random) => Numbers[random.Next(Numbers.Length)].DeepClone();

    public static JsonNode? Instance(Random random, int depth)
    {
        int kind = random.Next(depth == 0 ? 5 : 7);
        switch (kind)
        {
            case 0:
                return null;
            case 1:
                return JsonValue.Create(random.Next(2) == 0);
            case 2:
                return Number(random);
            case 3:
            case 4:
                return JsonValue.Create(Strings[random.Next(Strings.Length)]);
            case 5:
                var array = new JsonArray();
                for (int index = random.Next(4); index > 0; index--)
                {
                    array.Add(Instance(random, depth - 1));
                }
                return array;
            default:
                var obj = new JsonObject();
                foreach (string name in Names.Where(_ => random.Next(2) == 0))
                {
                    obj[name] = Instance(random, depth - 1);
                }
                return obj;
        }
    }
}
