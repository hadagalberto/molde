using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using FsCheck.Xunit;

namespace Molde.Tests;

public sealed class StreamingTests
{
    private const string Shape = """
        {
          "type":"object", "additionalProperties":false,
          "required":["code","label","items","flag"],
          "properties":{
            "code":{"enum":["a😀","ab","ac"]},
            "label":{"type":"string","maxLength":8e0},
            "items":{"type":"array","prefixItems":[{"type":"integer"}],"items":{"type":"number"}},
            "flag":{"type":["boolean","null"]}
          }
        }
        """;

    [Fact]
    public async Task PublishesIndependentTypedSnapshotsAndCompletedPaths()
    {
        // RFC 8259 §§4–7 describe object, array, number and escape boundaries.
        // https://www.rfc-editor.org/rfc/rfc8259.txt
        // Required properties and constructor parameters use the final serializer contract.
        // https://learn.microsoft.com/en-us/dotnet/standard/serialization/system-text-json/required-properties
        var stream = new MoldeStream<StreamStock>(StreamingJsonContext.Default.StreamStock);
        List<Partial<StreamStock>> states = await Collect(stream, Deltas(
            "{\"label\":\"A", "\\uD83D", "\\uDE00", "\",\"items\":[1", "2,", "3]", ",\"code\":\"ab\"}"));

        Assert.Equal<string>(["A", "A😀", "A😀", "A😀", "A😀", "A😀", "A😀"], states.Select(state => state.Value!.Label));
        Assert.Empty(states[0].Completed);
        Assert.Null(states[0].Value!.Code);
        Assert.Equal<string>(["/label"], states[2].Completed);
        Assert.Empty(states[2].Value!.Items!);
        Assert.Equal<int>([12], states[3].Value!.Items!);
        Assert.Equal<int>([12, 3], states[4].Value!.Items!);
        Assert.Equal<string>(["/label", "/items/0", "/items/1", "/items", "/code", ""], states[^1].Completed);
        Assert.All(states[..^1], state => Assert.False(state.IsFinal));
        Assert.Equal("ab", states[^2].Value!.Code);
        Assert.NotSame(states[^2].Value, states[^1].Value);
        Assert.True(states[^1].IsFinal);
        Assert.True(states[^1].HasValue);
        Assert.False(states[^1].Doomed);
        Assert.Equal("ab", states[^1].Value!.Code);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("{\"label\":\"A\"}", StreamingJsonContext.Default.StreamStock));
    }

    [Property(MaxTest = 150, Replay = "64103,51377")]
    public void ChunkingPreservesCompletedValuesAndTheirOrder(int seed, string? text, int number)
    {
        string json = ValidDocument(text, number);
        JsonElement expected = JsonElement.Parse(json);
        // RFC 6901 §§3–4 and RFC 8259 §§4–7: children complete before their enclosing value.
        // https://www.rfc-editor.org/rfc/rfc6901
        string[] paths = ["/code", "/label", "/items/0", "/items/1", "/items/2", "/items", "/flag", ""];
        var random = new Random(seed);
        CheckPartition(() => random.Next(1, 16));
        CheckPartition(() => 1);
        CheckPartition(() => json.Length);

        void CheckPartition(Func<int> nextSize)
        {
            var parser = Parser(Shape);
            int checkedCount = 0;
            for (int offset = 0; offset < json.Length;)
            {
                int size = Math.Min(nextSize(), json.Length - offset);
                parser.Append(json.AsSpan(offset, size));
                offset += size;
                Assert.Null(parser.Error);
                AssertCompletedValues(parser, expected, paths, ref checkedCount);
            }
            parser.Finish();
            Assert.Null(parser.Error);
            AssertCompletedValues(parser, expected, paths, ref checkedCount);
            Assert.Equal(paths.Length, checkedCount);
            Assert.True(JsonElement.DeepEquals(expected, JsonElement.Parse(parser.GetJson()!)));
        }
    }

    [Property(MaxTest = 150, Replay = "51377,64103")]
    public void EveryPrefixOfAValidDocumentCanStillComplete(string? text, int number)
    {
        // Each generated value is valid by construction: the enum spelling is listed,
        // the label contains <= 8 code points, and an exponent may turn a fraction into an integer.
        // https://json-schema.org/draft/2020-12/json-schema-validation
        string json = ValidDocument(text, number);
        var parser = Parser(Shape);
        Assert.Null(parser.Error);
        foreach (char character in json)
        {
            parser.Append(character);
            Assert.Null(parser.Error);
        }
        parser.Finish();
        Assert.Null(parser.Error);
    }

    [Theory]
    [InlineData("{\"label\":[", "/label", "/properties/label/type")]
    [InlineData("{\"unknown/~\"", "/unknown~1~0", "/additionalProperties")]
    [InlineData("{\"code\":\"ad", "/code", "/properties/code/enum")]
    [InlineData("{\"code\":\"a\"", "/code", "/properties/code/enum")]
    [InlineData("{\"code\":false", "/code", "/properties/code/enum")]
    [InlineData("{\"label\":\"😀12345678", "/label", "/properties/label/maxLength")]
    [InlineData("{\"items\":[1.5,", "/items/0", "/properties/items/prefixItems/0/type")]
    [InlineData("{}", "", "/required")]
    public async Task StopsTheUpstreamIteratorOnAnIrrecoverablePrefix(string prefix, string path, string keyword)
    {
        // An append cannot change a value's opening token, a closed property name,
        // decoded characters, or a terminated value. Draft 2020-12 §§6.1, 6.3 and 6.5.
        // https://json-schema.org/draft/2020-12/json-schema-validation
        bool disposed = false;
        async IAsyncEnumerable<string> Input()
        {
            try
            {
                await Task.Yield();
                yield return prefix;
                throw new InvalidOperationException("The stream requested another delta after failure.");
            }
            finally
            {
                disposed = true;
            }
        }

        Partial<JsonElement> last = Assert.Single(await Collect(ElementStream(Shape), Input()));
        Assert.True(last.Doomed);
        Assert.True(last.IsFinal);
        Assert.False(last.HasValue);
        Assert.Equal(path, last.Error!.InstanceLocation);
        Assert.Equal(keyword, last.Error.KeywordLocation);
        Assert.False(string.IsNullOrWhiteSpace(last.Error.Message));
        Assert.True(disposed);
    }

    [Theory]
    [InlineData("{\"x\":1,}")]
    [InlineData("[1,]")]
    [InlineData("[01]")]
    [InlineData("[1.e2]")]
    [InlineData("[-]")]
    [InlineData("[1e+]")]
    [InlineData("[+1]")]
    [InlineData("[truE]")]
    [InlineData("[truefalse]")]
    [InlineData("[1/* ignored */]")]
    [InlineData("{\"x\" 1}")]
    [InlineData("{\"x\":1 \"y\":2}")]
    [InlineData("[1 2]")]
    [InlineData("{\"x\":1,\"\\u0078\":2}")]
    [InlineData("\"\\q\"")]
    [InlineData("\"\\u12k4\"")]
    [InlineData("\"\\uD83D!\"")]
    [InlineData("\"\\uDE00\"")]
    [InlineData("\"\n\"")]
    [InlineData("")]
    [InlineData(" \t\n")]
    [InlineData("{\"x\":")]
    [InlineData("[1e")]
    [InlineData("\"unfinished")]
    [InlineData("{")]
    [InlineData("[1")]
    [InlineData("1e")]
    [InlineData("  ")]
    [InlineData("null null")]
    [InlineData("\u00a0{}")]
    public async Task RejectsMalformedOrAmbiguousJson(string input)
    {
        // RFC 8259 grammar, §4 name uniqueness and §8.2 interoperable Unicode.
        // https://www.rfc-editor.org/rfc/rfc8259.txt
        Partial<JsonElement> last = (await Collect(ElementStream(), Deltas(Split(input))))[^1];
        Assert.True(last.Doomed);
        Assert.False(last.HasValue);
        Assert.False(string.IsNullOrWhiteSpace(last.Error!.Message));
    }

    [Theory]
    [InlineData("-0", "-0")]
    [InlineData("1.20e+3", "1.20e+3")]
    [InlineData("true", "true")]
    [InlineData("false", "false")]
    [InlineData("null", "null")]
    [InlineData(" \r\n\t\"a\\/\\b\\f\\n\\r\\t\\\\\\\"é\" ", "\"a\\/\\b\\f\\n\\r\\t\\\\\\\"é\"")]
    [InlineData("\"😀\"", "\"😀\"")]
    [InlineData("{}", "{}")]
    [InlineData("[]", "[]")]
    public async Task AcceptsBareRootValuesAtEveryTokenBoundary(string input, string expected)
    {
        // RFC 8259 §§2, 6, 7 allow scalar roots, exponents and these escapes.
        // https://www.rfc-editor.org/rfc/rfc8259.txt
        Partial<JsonElement> last = (await Collect(ElementStream(), Deltas(Split(input))))[^1];
        Assert.True(last.HasValue);
        Assert.False(last.Doomed);
        Assert.Equal(expected, last.Value.GetRawText());
        Assert.Equal<string>([""], last.Completed);
    }

    [Theory]
    [InlineData(0xD800)]
    [InlineData(0xDFFF)]
    public async Task RejectsUnpairedRawSurrogatesBeforeClrConversion(int codeUnit)
    {
        // RFC 8259 §8.2 describes the interoperability issue with unpaired surrogate code units.
        // https://www.rfc-editor.org/rfc/rfc8259.txt
        Partial<JsonElement> last = (await Collect(ElementStream(), Deltas("\"", ((char)codeUnit).ToString(), "\"")))[^1];
        Assert.True(last.Doomed);
        Assert.Contains("surrogate", last.Error!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Here is the result:\r\n```JSON\r\n{\"a/~\":[\"```\",true]}\r\n```\r\nDone.")]
    [InlineData("First result:\n```\n{\"a/~\":[\"```\",true]}\n```\nDone.")]
    [InlineData("Finally, the result:\n```json\n{\"a/~\":[\"```\",true]}\n```\nDone.")]
    public async Task RecordsWrappersAcrossChunksAndPreservesJsonContent(string input)
    {
        // Only framing text is discarded. RFC 6901 §3 escapes '/' as '~1' and '~' as '~0'.
        // https://www.rfc-editor.org/rfc/rfc6901
        var options = new MoldeStreamOptions { AllowLeadingProse = true, AllowTrailingProse = true, AllowCodeFence = true };
        Partial<JsonElement> last = (await Collect(ElementStream(options: options), Deltas(Split(input))))[^1];
        Assert.False(last.Doomed);
        Assert.Equal("```", last.Value.GetProperty("a/~")[0].GetString());
        Assert.Equal<string>(["/a~1~0/0", "/a~1~0/1", "/a~1~0", ""], last.Completed);
        Assert.Equal(new[] { StreamDiagnosticKind.LeadingProse, StreamDiagnosticKind.CodeFence, StreamDiagnosticKind.TrailingProse },
            last.Diagnostics.Select(diagnostic => diagnostic.Kind));
        Assert.Equal(new long[] { 0, input.IndexOf('`'), input.IndexOf("Done.", StringComparison.Ordinal) },
            last.Diagnostics.Select(diagnostic => diagnostic.Offset));
    }

    [Theory]
    [InlineData("```json\n{}\n```", false, false, false)]
    [InlineData("```json\n{}", true, true, true)]
    [InlineData("```yaml\n{}\n```", true, true, true)]
    [InlineData("```js\n{}\n```", true, true, true)]
    [InlineData("```json\r{}\n```", true, true, true)]
    [InlineData("```json\n{}\n```,", true, true, true)]
    [InlineData("```json\n{}\n```\rX", true, true, true)]
    [InlineData("``", true, true, true)]
    [InlineData("`{}`,", true, true, true)]
    [InlineData("```json\n{}\n````", true, true, true)]
    [InlineData("```json\n{} ```", true, true, true)]
    [InlineData("```json\n{}\nExtra\n```", true, true, true)]
    [InlineData("{}\n{}", false, true, true)]
    [InlineData("{} true", false, true, true)]
    [InlineData("{} true\n", false, true, true)]
    [InlineData("null {}", true, true, true)]
    [InlineData("{}Done", false, true, true)]
    [InlineData("{} trailing", false, false, false)]
    [InlineData("Here is {}", false, true, false)]
    [InlineData("Here is {invalid} then {}", true, true, true)]
    public async Task WrapperSettingsCannotHideMalformedPayloadsOrFences(string input, bool leading, bool trailing, bool fence)
    {
        // The configured grammar selects one payload and requires a complete fence if one opens.
        var options = new MoldeStreamOptions { AllowLeadingProse = leading, AllowTrailingProse = trailing, AllowCodeFence = fence };
        Partial<JsonElement> last = (await Collect(ElementStream(options: options), Deltas(Split(input))))[^1];
        Assert.True(last.Doomed);
        Assert.False(last.HasValue);
    }

    [Theory]
    [InlineData("\"ok\"", "ok")]
    [InlineData("```json\n\"ok\"\n```", "ok")]
    public async Task AcceptsOptInWrappingForScalarRoots(string input, string expected)
    {
        var options = new MoldeStreamOptions { AllowLeadingProse = true, AllowTrailingProse = true, AllowCodeFence = true };
        Partial<JsonElement> last = (await Collect(ElementStream(options: options), Deltas(Split(input))))[^1];
        Assert.False(last.Doomed);
        Assert.Equal(expected, last.Value.GetString());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("false")]
    [InlineData("true")]
    public async Task BareLiteralsRemainJsonWithProseToleranceEnabled(string input)
    {
        Partial<JsonElement> last = (await Collect(ElementStream(options: new() { AllowLeadingProse = true }), Deltas(Split(input))))[^1];
        Assert.True(last.HasValue);
        Assert.Equal(input, last.Value.GetRawText());
        Assert.Empty(last.Diagnostics);
    }

    [Theory]
    [InlineData("``, not a fence\n{}", false, StreamDiagnosticKind.LeadingProse, 0)]
    [InlineData("[] fine", true, StreamDiagnosticKind.TrailingProse, 3)]
    [InlineData("[] tr", true, StreamDiagnosticKind.TrailingProse, 3)]
    [InlineData("true \r\n", false, null, 0)]
    [InlineData("```json\n[]\n```\r\n", true, StreamDiagnosticKind.CodeFence, 0)]
    public async Task WrapperDiagnosticsReflectTheAcceptedGrammar(string input, bool fence, StreamDiagnosticKind? kind, long offset)
    {
        var options = new MoldeStreamOptions { AllowLeadingProse = true, AllowTrailingProse = true, AllowCodeFence = fence };
        Partial<JsonElement> last = (await Collect(ElementStream(options: options), Deltas("", input, "")))[^1];
        Assert.False(last.Doomed);
        if (kind is { } expected)
        {
            StreamDiagnostic diagnostic = Assert.Single(last.Diagnostics);
            Assert.Equal(expected, diagnostic.Kind);
            Assert.Equal(offset, diagnostic.Offset);
        }
        else
        {
            Assert.Empty(last.Diagnostics);
        }
    }

    [Theory]
    [InlineData("{\"x\":\"a", "{\"additionalProperties\":{\"maxLength\":0}}", "/x", "/additionalProperties/maxLength")]
    [InlineData("[\"\"", "{\"items\":false}", "/0", "/items")]
    [InlineData("[false,\"", "{\"items\":{\"type\":\"boolean\"}}", "/1", "/items/type")]
    [InlineData("\"ab", "{\"maxLength\":10e-1}", "", "/maxLength")]
    [InlineData("\"0123456789x", "{\"maxLength\":1e1}", "", "/maxLength")]
    public async Task InterpretsSchemasForAdditionalPropertiesArrayItemsAndExactLimits(string input, string schema, string path, string keyword)
    {
        // Draft 2020-12 core §10.3 applies these schemas to otherwise unmatched members.
        // JSON numbers written 10e-1 and 1e1 represent the integers 1 and 10.
        // https://json-schema.org/draft/2020-12/json-schema-core
        // https://www.rfc-editor.org/rfc/rfc8259.txt
        Partial<JsonElement> last = (await Collect(ElementStream(schema), Deltas(Split(input))))[^1];
        Assert.True(last.Doomed);
        Assert.Equal(path, last.Error!.InstanceLocation);
        Assert.Equal(keyword, last.Error.KeywordLocation);
    }

    [Fact]
    public async Task AppliesReferencesAllOfAndPatternPropertiesWithoutFalsePositives()
    {
        // Draft 2020-12 core §§8.2.3, 10.2, 10.3: refs and allOf apply conjunctively,
        // and patternProperties exempts a matched name from additionalProperties.
        // https://json-schema.org/draft/2020-12/json-schema-core
        const string schema = """
            {"$defs":{"short":{"maxLength":1}},"allOf":[{"type":"object",
             "properties":{"fixed":{"anyOf":[{"type":"integer"},{"type":"string"}]}},
             "patternProperties":{"^p":{"$ref":"#/$defs/short"}},"additionalProperties":false}]}
            """;
        Partial<JsonElement> valid = (await Collect(ElementStream(schema), Deltas(Split("{\"fixed\":\"yes\",\"p1\":\"😀\"}"))))[^1];
        Assert.False(valid.Doomed);
        Partial<JsonElement> invalid = (await Collect(ElementStream(schema), Deltas(Split("{\"p1\":\"😀b"))))[^1];
        Assert.Equal("/p1", invalid.Error!.InstanceLocation);
        Assert.Equal("/$defs/short/maxLength", invalid.Error.KeywordLocation);
    }

    [Fact]
    public async Task FinalSchemaValidationStillChecksAssertionsThatCannotBeDecidedFromAnOpenString()
    {
        // Draft 2020-12 §6.3.3: an anchored pattern can be tested once the value is closed.
        // https://json-schema.org/draft/2020-12/json-schema-validation#name-pattern
        var stream = ElementStream("""{"type":"object","properties":{"code":{"pattern":"^ab$"}}}""");
        List<Partial<JsonElement>> states = await Collect(stream, Deltas("{\"code\":\"a", "\"}"));
        Assert.False(states[0].Doomed);
        Assert.Equal("a", states[0].Value.GetProperty("code").GetString());
        Assert.Equal("/properties/code/pattern", states[^1].Error!.KeywordLocation);
    }

    [Fact]
    public async Task PublishesTheCompletedRootWhileStillWaitingForFraming()
    {
        bool previewObserved = false;
        async IAsyncEnumerable<string> Input()
        {
            await Task.Yield();
            yield return "```json\n{\"x\":42}";
            Assert.True(previewObserved);
            yield return "\n```";
        }

        var stream = ElementStream(options: new() { AllowCodeFence = true });
        await foreach (Partial<JsonElement> state in stream.ReadAsync(Input(), TestContext.Current.CancellationToken))
        {
            Assert.False(state.Doomed);
            Assert.True(state.HasValue);
            Assert.Equal(42, state.Value.GetProperty("x").GetInt32());
            Assert.Equal<string>(["/x", ""], state.Completed);
            previewObserved |= !state.IsFinal;
        }
        Assert.True(previewObserved);
    }

    [Fact]
    public async Task FinalDeserializerRejectsPayloadsIncompatibleWithTheClrContract()
    {
        var stream = new MoldeStream<StreamStock>(StreamingJsonContext.Default.StreamStock, SchemaValidator.Parse("true"));
        Partial<StreamStock> last = (await Collect(stream, Deltas("{\"label\":\"ok\"}")))[^1];
        Assert.True(last.Doomed);
        Assert.False(last.HasValue);
        Assert.Contains("deserialize", last.Error!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CanUseSeparatePreviewMetadataAndDeferAConverterUntilItsValueCanDeserialize()
    {
        // System.Text.Json's string enum converter accepts complete enum names.
        // https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/customize-properties#enums-as-strings
        var stream = new MoldeStream<StockState>(StreamingJsonContext.Default.StockState,
            previewTypeInfo: StreamingJsonContext.Default.StockState);
        List<Partial<StockState>> states = await Collect(stream, Deltas("{\"status\":\"Sta", "ged\"", "}"));
        Assert.False(states[0].HasValue);
        Assert.False(states[0].Doomed);
        Assert.True(states[1].HasValue);
        Assert.Equal<string>(["/status"], states[1].Completed);
        Assert.Equal(StockStatus.Staged, states[^1].Value!.Status);
    }

    [Fact]
    public async Task CancellationStopsAnUncooperativeSourceBetweenDeltas()
    {
        using var cancellation = new CancellationTokenSource();
        await using IAsyncEnumerator<Partial<JsonElement>> reader = ElementStream().ReadAsync(Deltas("[", "1]"), cancellation.Token)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.True(await reader.MoveNextAsync());
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.MoveNextAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CancellationDuringDeserializationDoesNotYieldSnapshot(int cancelOnRead)
    {
        // A serializer callback requests cancellation before the preview or final
        // value can be published. The preceding preview is valid for the final case.
        using var cancellation = new CancellationTokenSource();
        int reads = 0;
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type == typeof(ChatIntegrationTests.Slot))
            {
                info.OnDeserialized = _ =>
                {
                    if (++reads == cancelOnRead)
                    {
                        cancellation.Cancel();
                    }
                };
            }
        });
        var contract = (JsonTypeInfo<ChatIntegrationTests.Slot>)new JsonSerializerOptions { TypeInfoResolver = resolver }
            .GetTypeInfo(typeof(ChatIntegrationTests.Slot));
        var stream = new MoldeStream<ChatIntegrationTests.Slot>(contract);
        await using var reader = stream.ReadAsync(Deltas("""{"Label":"A7"}"""), cancellation.Token)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);
        if (cancelOnRead == 2)
        {
            Assert.True(await reader.MoveNextAsync());
            Assert.Equal("A7", reader.Current.Value!.Label);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.MoveNextAsync());
    }

    [Fact]
    public void TokenizerOperationsGrowLinearlyForSingleCharacterDeltas()
    {
        // Each UTF-16 unit takes one transition, except a number delimiter can be
        // dispatched once to finish the number and once to the enclosing grammar.
        long baseline = CountOperations(4096);
        Assert.Equal(2 * baseline - CountOperations(0), CountOperations(8192));

        static long CountOperations(int size)
        {
            string json = "[\"" + new string('x', size) + "\\uD83D\\uDE00\",1" + new string('0', size) + ",false]";
            var parser = Parser("true");
            foreach (char character in json)
            {
                parser.Append(character);
            }
            parser.Finish();
            Assert.Null(parser.Error);
            Assert.Equal(json.Length + 1L, parser.Operations);
            return parser.Operations;
        }
    }

    [Fact]
    public void TokenizerAllocationsGrowLinearlyForSingleCharacterDeltas()
    {
        // The operation counter above increments once per Append call, so it cannot see
        // work hidden inside a transition. Allocation is an independent measure: copying or
        // re-parsing the buffer on each character would allocate O(n) per character and
        // O(n^2) in total, so doubling the input would roughly quadruple the bytes.
        // https://learn.microsoft.com/dotnet/api/system.gc.getallocatedbytesforcurrentthread
        const string Schema = """
            {"type":"object","properties":{"code":{"type":"string","maxLength":100000,"pattern":"^x"},
             "items":{"type":"array","items":{"type":"number","minimum":0}}}}
            """;
        Measure(256);
        long small = Measure(16384);
        long large = Measure(32768);
        Assert.True(large < 3 * small, $"{small} bytes for n, {large} bytes for 2n");

        static long Measure(int size)
        {
            var builder = new System.Text.StringBuilder("{\"code\":\"").Append('x', size).Append("\",\"items\":[");
            for (int index = 0; index < size / 8; index++)
            {
                builder.Append(index == 0 ? "" : ",").Append("1.5");
            }
            string json = builder.Append("]}").ToString();
            var parser = Parser(Schema);
            long before = GC.GetAllocatedBytesForCurrentThread();
            foreach (char character in json)
            {
                parser.Append(character);
            }
            parser.Finish();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Null(parser.Error);
            return allocated;
        }
    }

    [Fact]
    public void SameDepthBoundAsTheFinalJsonReader()
    {
        // Independently use the default System.Text.Json depth limit as the oracle.
        string supported = new string('[', 64) + new string(']', 64);
        string unsupported = "[" + supported + "]";
        Assert.Equal(JsonValueKind.Array, JsonElement.Parse(supported).ValueKind);
        Assert.ThrowsAny<JsonException>(() => JsonElement.Parse(unsupported));
        Assert.Null(Parse(supported).Error);
        Assert.Contains("depth", Parse(unsupported).Error!.Message, StringComparison.OrdinalIgnoreCase);

        static StreamParser Parse(string json)
        {
            var parser = Parser("true");
            foreach (char character in json)
            {
                parser.Append(character);
            }
            parser.Finish();
            return parser;
        }
    }

    private static string ValidDocument(string? text, int number)
    {
        string label = string.Concat((text ?? "").Take(6).Select(character => char.IsSurrogate(character) ? 'q' : character)) + "😀";
        string item = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string code = (number % 3) switch { 0 => "ab", 1 or -1 => "a😀", _ => "\\u0061\\uD83D\\uDE00" };
        string flag = (number % 3) switch { 0 => "true", 1 or -1 => "false", _ => "null" };
        return " \r\n{\"code\":\"" + code + "\",\"label\":" + JsonSerializer.Serialize(label) +
            ",\"items\":[1.5e1," + item + ",-0.23e-2],\"\\u0066lag\":" + flag + "}\t";
    }

    private static void AssertCompletedValues(StreamParser parser, JsonElement expected, string[] paths, ref int checkedCount)
    {
        if (checkedCount == parser.Completed.Count)
        {
            return;
        }

        JsonElement actual = JsonElement.Parse(parser.GetJson()!);
        for (; checkedCount < parser.Completed.Count; checkedCount++)
        {
            string path = paths[checkedCount];
            Assert.Equal(path, parser.Completed[checkedCount]);
            Assert.True(JsonElement.DeepEquals(At(expected, path), At(actual, path)));
        }

        static JsonElement At(JsonElement value, string path)
        {
            foreach (string segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                value = value.ValueKind == JsonValueKind.Array
                    ? value[int.Parse(segment, System.Globalization.CultureInfo.InvariantCulture)]
                    : value.GetProperty(segment);
            }
            return value;
        }
    }

    private static StreamParser Parser(string schema) => new(SchemaValidator.Parse(schema), new MoldeStreamOptions());

    private static MoldeStream<JsonElement> ElementStream(string schema = "true", MoldeStreamOptions? options = null) =>
        new((JsonTypeInfo<JsonElement>)JsonSerializerOptions.Default.GetTypeInfo(typeof(JsonElement)), SchemaValidator.Parse(schema), options);

    private static string[] Split(string text) => text.Select(character => character.ToString()).ToArray();

    private static async Task<List<Partial<T>>> Collect<T>(MoldeStream<T> stream, IAsyncEnumerable<string> input)
    {
        var result = new List<Partial<T>>();
        await foreach (Partial<T> state in stream.ReadAsync(input, TestContext.Current.CancellationToken))
        {
            result.Add(state);
        }
        return result;
    }

    private static async IAsyncEnumerable<string> Deltas(params string[] input)
    {
        await Task.Yield();
        foreach (string delta in input)
        {
            yield return delta;
        }
    }
}

public sealed record StreamStock([property: JsonRequired] string Code, string Label, int[] Items);

public sealed record StockState(StockStatus Status);

[JsonConverter(typeof(JsonStringEnumConverter<StockStatus>))]
public enum StockStatus { Staged, Shipped }

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(StreamStock))]
[JsonSerializable(typeof(StockState))]
internal sealed partial class StreamingJsonContext : JsonSerializerContext;
