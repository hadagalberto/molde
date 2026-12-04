using System.Text.Json;
using Json.Schema;

namespace Molde.Tests;

// Differential tests over generated schemas.
//
// The other JsonSchema.Net comparisons use schemas that Molde's own exporter
// produced, so they cannot reach keyword combinations the exporter never emits.
// These tests draw random schemas from the whole documented draft 2020-12 subset
// (docs/validation.md) and random instances over a small alphabet. JsonSchema.Net
// is the independent oracle; the generator never consults Molde.
// https://json-everything.net/json-schema/
// https://json-schema.org/draft/2020-12/json-schema-validation
public sealed class DifferentialTests
{
    private const int Schemas = 4000;
    private const int InstancesPerSchema = 8;

    [Fact]
    public void ValidatorAgreesWithJsonSchemaNetOnGeneratedSchemas()
    {
        var mismatches = new List<string>();
        int valid = 0;
        for (int seed = 0; seed < Schemas; seed++)
        {
            var random = new Random(seed);
            string schema = DifferentialGenerator.Schema(random, 3).ToJsonString();
            var oracle = JsonSchema.FromText(schema);
            var validator = SchemaValidator.Parse(schema);
            for (int index = 0; index < InstancesPerSchema; index++)
            {
                string instance = DifferentialGenerator.Instance(random, 3)?.ToJsonString() ?? "null";
                bool expected = oracle.Evaluate(JsonElement.Parse(instance)).IsValid;
                valid += expected ? 1 : 0;
                if (expected != (validator.Validate(instance).Count == 0) && mismatches.Count < 5)
                {
                    mismatches.Add($"seed {seed}: expected {expected} for {instance} against {schema}");
                }
            }
        }

        Assert.Empty(mismatches);
        // Both outcomes must be well represented, or the comparison proves little.
        Assert.InRange(valid, Schemas * InstancesPerSchema / 5, Schemas * InstancesPerSchema * 4 / 5);
    }

    [Fact]
    public void StreamNeverDoomsAPrefixOfAValidDocumentForGeneratedSchemas()
    {
        // A prefix is doomed only when no continuation can be valid. A complete
        // document that the oracle accepts is such a continuation for each of its
        // prefixes, so every prefix of it must stay open. The final verdict must
        // also agree with the oracle for invalid documents.
        var mismatches = new List<string>();
        int checkedDocuments = 0;
        for (int seed = 0; seed < Schemas; seed++)
        {
            var random = new Random(seed);
            string schema = DifferentialGenerator.Schema(random, 3).ToJsonString();
            var oracle = JsonSchema.FromText(schema);
            var validator = SchemaValidator.Parse(schema);
            for (int index = 0; index < InstancesPerSchema; index++)
            {
                string instance = DifferentialGenerator.Instance(random, 3)?.ToJsonString() ?? "null";
                bool expected = oracle.Evaluate(JsonElement.Parse(instance)).IsValid;
                var parser = new StreamParser(validator, new MoldeStreamOptions());
                int doomedAt = -1;
                for (int position = 0; position < instance.Length && doomedAt < 0; position++)
                {
                    parser.Append(instance[position]);
                    doomedAt = parser.Error is null ? -1 : position;
                }
                if (doomedAt < 0)
                {
                    parser.Finish();
                }

                checkedDocuments += expected ? 1 : 0;
                if (expected != (parser.Error is null) && mismatches.Count < 5)
                {
                    mismatches.Add($"seed {seed}: expected {expected}, doomed at {doomedAt} ({parser.Error?.KeywordLocation}) for {instance} against {schema}");
                }
            }
        }

        Assert.Empty(mismatches);
        Assert.True(checkedDocuments > Schemas, $"Only {checkedDocuments} valid documents were checked.");
    }
}
