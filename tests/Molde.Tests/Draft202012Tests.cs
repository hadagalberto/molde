using System.Text.Json;

namespace Molde.Tests;

public sealed class Draft202012Tests
{
    // Oracle: https://github.com/json-schema-org/JSON-Schema-Test-Suite/tree/d69537acea93fd7481ad80ff3015d88ab0b13d5a/tests/draft2020-12
    public static TheoryData<string, string, string, bool> Cases()
    {
        var cases = new TheoryData<string, string, string, bool>();
        string directory = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Draft202012");
        string[] files = Directory.GetFiles(directory, "*.json");
        Assert.Equal(38, files.Length);
        Array.Sort(files, StringComparer.Ordinal);

        foreach (string file in files)
        {
            string name = Path.GetFileNameWithoutExtension(file);
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            foreach (JsonElement group in document.RootElement.EnumerateArray())
            {
                string description = group.GetProperty("description").GetString()!;
                string schema = group.GetProperty("schema").GetRawText();
                if (IsOutsideSubset(name, description))
                {
                    cases.Add($"{name} / {description}", schema, "", false);
                    continue;
                }

                foreach (JsonElement test in group.GetProperty("tests").EnumerateArray())
                {
                    cases.Add($"{name} / {description} / {test.GetProperty("description").GetString()}",
                        schema, test.GetProperty("data").GetRawText(), test.GetProperty("valid").GetBoolean());
                }
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesDraft202012(string description, string schema, string instance, bool valid)
    {
        if (instance.Length == 0)
        {
            Assert.Throws<NotSupportedException>(() => SchemaValidator.Parse(schema));
            return;
        }

        var validator = SchemaValidator.Parse(schema);
        Assert.True(valid == (validator.Validate(instance).Count == 0), description);
    }

    private static bool IsOutsideSubset(string file, string group) => file switch
    {
        "defs" => group == "validate definition against metaschema",
        "not" => group == "collect annotations inside a 'not', even if collection is disabled",
        "ref" => group is not ("root pointer ref" or "relative pointer ref to object" or
            "relative pointer ref to array" or "escaped pointer ref" or "nested refs" or
            "ref applies alongside sibling keywords" or "property named $ref that is not a reference" or
            "property named $ref, containing an actual $ref" or "$ref to boolean schema true" or
            "$ref to boolean schema false" or "refs with quote" or
            "naive replacement of $ref with its destination is not correct" or
            "empty tokens in $ref json-pointer"),
        _ => false,
    };
}
