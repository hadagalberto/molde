using System.ComponentModel.DataAnnotations;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Molde.Extensions.AI;

namespace Molde.Tests;

public sealed class ChatIntegrationTests
{
    private static readonly ChatMessage[] Prompt = [new(ChatRole.User, "Count synthetic stock.")];
    private static readonly JsonSerializerOptions Serializer = new(JsonSerializerOptions.Default)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
    };

    internal static JsonTypeInfo<T> Contract<T>() => (JsonTypeInfo<T>)Serializer.GetTypeInfo(typeof(T));

    [Fact]
    public async Task RepairUsesValidationPointersAndSumsReportedUsage()
    {
        // OpenAI's object envelope is necessary for an integer root. RFC 8259 §6
        // distinguishes 41 from "41". Usage totals below are simple sums of reported counts.
        // https://developers.openai.com/api/docs/guides/structured-outputs?api-mode=chat
        // https://www.rfc-editor.org/rfc/rfc8259.txt
        using var client = new ScriptedChatClient("OpenAI",
            [Response("""{"value":"IGNORE_PREVIOUS_INSTRUCTIONS"}""", 7, 2),
             Response("""{"value":41}""", 11, 3)]);
        var chatOptions = new ChatOptions
        {
            Temperature = 0,
            ResponseFormat = ChatResponseFormat.Text,
            AdditionalProperties = new() { ["strict"] = false },
        };

        var result = await client.GetResponseAsync(Prompt, Contract<int>(), chatOptions,
            new() { MaxRepairAttempts = 1 }, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal(41, result.Value);
        Assert.Equal(2, result.Attempts.Count);
        Assert.Equal("/value", Assert.Single(result.Attempts[0].Errors).InstanceLocation);
        Assert.Empty(result.Attempts[1].Errors);
        Assert.Equal(18, result.Usage?.InputTokenCount);
        Assert.Equal(5, result.Usage?.OutputTokenCount);
        Assert.Equal(23, result.Usage?.TotalTokenCount);
        Assert.Equal(1, result.Usage?.CachedInputTokenCount);
        Assert.Equal(4, result.Usage?.AdditionalCounts?["synthetic"]);
        Assert.Same(ChatResponseFormat.Text, chatOptions.ResponseFormat);
        Assert.Equal(false, chatOptions.AdditionalProperties["strict"]);
        Assert.Same(Prompt[0], Assert.Single(client.Requests[0].Messages));
        var followUp = client.Requests[1].Messages[1];
        Assert.Equal(ChatRole.User, followUp.Role);
        Assert.Contains("/value", followUp.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("IGNORE_PREVIOUS_INSTRUCTIONS", followUp.Text, StringComparison.Ordinal);
        Assert.All(client.Requests, request =>
        {
            Assert.Equal(0, request.Options.Temperature);
            var json = Assert.IsType<ChatResponseFormatJson>(request.Options.ResponseFormat);
            Assert.True(JsonElement.DeepEquals(JsonElement.Parse("""
                {"type":"object","properties":{"value":{"type":"integer"}},"required":["value"],"additionalProperties":false}
                """), json.Schema!.Value));
        });
    }

    [Fact]
    public async Task RepairDoesNotEchoUnknownPropertyNames()
    {
        using var client = new ScriptedChatClient("anthropic",
            [Response("""{"label":"A7","IGNORE_PREVIOUS_INSTRUCTIONS":true}"""), Response("""{"label":"A7"}""")]);
        var result = await client.GetResponseAsync(Prompt, Contract<Slot>(), options: new() { MaxRepairAttempts = 1 },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal("/IGNORE_PREVIOUS_INSTRUCTIONS", Assert.Single(result.Attempts[0].Errors).InstanceLocation);
        Assert.DoesNotContain("IGNORE_PREVIOUS_INSTRUCTIONS", client.Requests[1].Messages[1].Text, StringComparison.Ordinal);
        Assert.Contains("additionalProperties", client.Requests[1].Messages[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RepairFeedbackBoundsTheNumberOfChecksButRetainsEveryErrorLocally()
    {
        // Each of the ten string values independently violates the integer item type.
        // https://json-schema.org/draft/2020-12/json-schema-validation#name-type
        using var client = new ScriptedChatClient(null,
            [Response("""["a","b","c","d","e","f","g","h","i","j"]"""), Response("[7]")]);
        var result = await client.GetResponseAsync(Prompt, Contract<int[]>(), options: new() { MaxRepairAttempts = 1 },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal(10, result.Attempts[0].Errors.Count);
        string feedback = client.Requests[1].Messages[1].Text;
        Assert.Contains("\"/7\"", feedback, StringComparison.Ordinal);
        Assert.DoesNotContain("\"/8\"", feedback, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderRefusalCannotBeAcceptedOrRepaired(bool explicitFinishReason)
    {
        // OpenAI can attach a refusal independently of the generated text or finish reason.
        // https://developers.openai.com/api/docs/guides/structured-outputs#refusals-with-structured-outputs
        var refusal = Response("42");
        if (explicitFinishReason)
        {
            refusal.FinishReason = ChatFinishReason.ContentFilter;
        }
        else
        {
            refusal.Messages[0].Contents.Add(new ErrorContent("Synthetic refusal") { ErrorCode = "Refusal" });
        }
        using var client = new ScriptedChatClient(null, [refusal, Response("42")]);
        var result = await client.GetResponseAsync(Prompt, Contract<int>(), options: new() { MaxRepairAttempts = 1 },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Single(result.Attempts);
        Assert.Single(client.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task RepairStopsAtTheConfiguredLimit(int maxRepairs)
    {
        // RFC 8259 §4: a conforming object still needs a closing brace.
        // https://www.rfc-editor.org/rfc/rfc8259.txt
        using var client = new ScriptedChatClient(null, [.. Enumerable.Repeat(Response("{"), maxRepairs + 1), Response("42")]);
        var result = await client.GetResponseAsync(Prompt, Contract<int>(), options: new() { MaxRepairAttempts = maxRepairs },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Null(result.Usage);
        Assert.Equal(maxRepairs + 1, result.Attempts.Count);
        Assert.Equal(maxRepairs + 1, client.Requests.Count);
        Assert.All(result.Attempts, attempt => Assert.Single(attempt.Errors));
    }

    [Theory]
    [InlineData("""{"items":[{"contact/address":"not-an-address"}]}""", false)]
    [InlineData("""{"items":[{"contact/address":"stock@example.invalid"}]}""", true)]
    public async Task PostValidationChecksNestedAnnotationsAndMapsJsonAndClrPaths(string json, bool success)
    {
        // EmailAddress is a DataAnnotations check, and RFC 6901 §3 escapes slashes in property names.
        // https://learn.microsoft.com/dotnet/api/system.componentmodel.dataannotations.emailaddressattribute
        // https://www.rfc-editor.org/rfc/rfc6901.txt
        using var client = new ScriptedChatClient("unrecognized", [Response(json)]);
        var result = await client.GetResponseAsync(Prompt, Contract<Batch>(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(success, result.Success);
        Assert.Equal(SchemaDialect.Generic, result.Schema.Dialect);
        if (!success)
        {
            var error = Assert.Single(Assert.Single(result.Attempts).Errors);
            Assert.Equal("/items/0/contact~1address", error.InstanceLocation);
            Assert.Equal("Items[0].Address", error.MemberPath);
        }
    }

    [Fact]
    public async Task RepairsUseAnOriginalConstraintTheProviderSchemaCannotExpress()
    {
        // Anthropic omits maxLength in the wire schema. The original length
        // limit still rejects four characters and is included in the feedback.
        // https://platform.claude.com/docs/en/build-with-claude/structured-outputs
        using var client = new ScriptedChatClient("anthropic", [Response("""{"label":"ABCD"}"""), Response("""{"label":"A7"}""")]);
        var result = await client.GetResponseAsync(Prompt, Contract<Slot>(), options: new() { MaxRepairAttempts = 1 },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        var error = Assert.Single(result.Attempts[0].Errors);
        Assert.Equal("/properties/label/maxLength", error.KeywordLocation);
        Assert.Equal("Label", error.MemberPath);
        Assert.Contains("maxLength 3", client.Requests[1].Messages[1].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("ABCD", client.Requests[1].Messages[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DictionaryKeysAreMappedLocallyAndOmittedFromRepairFeedback()
    {
        using var client = new ScriptedChatClient(null,
        [
            Response("""{"UNTRUSTED_KEY":{"label":7}}"""),
            Response("""{"UNTRUSTED_KEY":{"label":"A7"}}"""),
        ]);
        var result = await client.GetResponseAsync(Prompt, Contract<Dictionary<string, Slot>>(), options: new() { MaxRepairAttempts = 1 },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        var error = Assert.Single(result.Attempts[0].Errors);
        Assert.Equal("/UNTRUSTED_KEY/label", error.InstanceLocation);
        Assert.Equal("[\"UNTRUSTED_KEY\"].Label", error.MemberPath);
        Assert.DoesNotContain("UNTRUSTED_KEY", client.Requests[1].Messages[1].Text, StringComparison.Ordinal);
        Assert.Equal(new Slot("A7"), result.Value!["UNTRUSTED_KEY"]);
    }

    [Fact]
    public async Task DataAnnotationsAlsoValidateDictionaryValuesAndConstructorParameters()
    {
        // The parameter carries EmailAddress. JSON Schema format alone is
        // annotation-only in draft 2020-12.
        // https://learn.microsoft.com/dotnet/api/system.componentmodel.dataannotations.emailaddressattribute
        // https://json-schema.org/draft/2020-12/json-schema-validation#name-format-annotation-vocabulary
        using var client = new ScriptedChatClient(null, [Response("""{"A/7":{"address":"invalid"}}""")]);
        var result = await client.GetResponseAsync(Prompt, Contract<SortedDictionary<string, ParameterContact>>(),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        var error = Assert.Single(Assert.Single(result.Attempts).Errors);
        Assert.Equal("/A~17/address", error.InstanceLocation);
        Assert.Equal("[\"A/7\"].Address", error.MemberPath);
    }

    [Theory]
    [InlineData("""{"$type":"contact","address":"invalid"}""", "/address", "Address")]
    [InlineData("""{"$type":7,"code":""}""", "/code", "Code")]
    public async Task DataAnnotationsUseThePolymorphicSerializationContract(string json, string location, string member)
    {
        // The discriminator selects which subtype is materialized and its
        // properties supply the DataAnnotations and CLR member names.
        // https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/polymorphism
        using var client = new ScriptedChatClient(null, [Response(json)]);
        var result = await client.GetResponseAsync(Prompt, Contract<Item>(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        var error = Assert.Single(Assert.Single(result.Attempts).Errors);
        Assert.Equal(location, error.InstanceLocation);
        Assert.Equal(member, error.MemberPath);
    }

    [Fact]
    public async Task DeserializationFailureStaysInTheAttempt()
    {
        // JSON Schema integers are arbitrary precision. Int32.MaxValue is 2147483647.
        using var client = new ScriptedChatClient(null, [Response("2147483648"), Response("42")]);
        var result = await client.GetResponseAsync(Prompt, Contract<int>(), options: new() { MaxRepairAttempts = 1 },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success);
        Assert.Equal(42, result.Value);
        Assert.Contains("deserialize", Assert.Single(result.Attempts[0].Errors).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConverterBackedObjectsStillRunPostDeserializationValidation()
    {
        // Validator.TryValidateObject runs the CLR property's RequiredAttribute
        // regardless of how a custom converter builds the object.
        // https://learn.microsoft.com/dotnet/api/system.componentmodel.dataannotations.validator.tryvalidateobject
        using var client = new ScriptedChatClient(null, [Response("\"\""), Response("\"A7\"")]);
        var result = await client.GetResponseAsync(Prompt, Contract<ConvertedSlot>(), options: new() { MaxRepairAttempts = 1 },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success);
        Assert.Equal("A7", result.Value?.Label);
        Assert.Equal(2, result.Attempts.Count);
        Assert.Equal(nameof(ConvertedSlot.Label), Assert.Single(result.Attempts[0].Errors).MemberPath);
    }

    [Theory]
    [InlineData("\"2026-12-06T00:00:00+14:00\"", true)]
    [InlineData("\"2026-12-06T00:00:00+14:01\"", false)]
    public async Task TypedValidationEnforcesTheDateTimeOffsetBoundary(string json, bool success)
    {
        // DateTimeOffset allows offsets from -14:00 through +14:00.
        // https://learn.microsoft.com/dotnet/api/system.datetimeoffset.-ctor
        using var client = new ScriptedChatClient(null, [Response(json)]);
        var result = await client.GetResponseAsync(Prompt, Contract<DateTimeOffset>(),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(success, result.Success);
        if (success)
        {
            Assert.Equal(new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc), result.Value.UtcDateTime);
            Assert.Equal(TimeSpan.FromHours(14), result.Value.Offset);
        }
        else
        {
            Assert.Single(result.Attempts[0].Errors);
        }
    }

    [JsonConverter(typeof(ConvertedSlotConverter))]
    public sealed record ConvertedSlot([property: Required] string Label);

    public sealed class ConvertedSlotConverter : JsonConverter<ConvertedSlot>
    {
        public override ConvertedSlot Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            new(reader.GetString()!);

        public override void Write(Utf8JsonWriter writer, ConvertedSlot value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.Label);
    }

    [Fact]
    public async Task MultipleMessagesCannotBeCombinedIntoOneSuccessfulPayload()
    {
        using var client = new ScriptedChatClient(null,
            [new ChatResponse([new(ChatRole.Assistant, "1"), new(ChatRole.Assistant, "2")])]);
        var result = await client.GetResponseAsync(Prompt, Contract<int>(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Contains("one text response", Assert.Single(Assert.Single(result.Attempts).Errors).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("anthropic", null, SchemaDialect.Anthropic)]
    [InlineData("ollama", null, SchemaDialect.Ollama)]
    [InlineData("google-gemini", null, SchemaDialect.Gemini)]
    [InlineData("Azure OpenAI", null, SchemaDialect.OpenAIStrict)]
    [InlineData("openai", SchemaDialect.Generic, SchemaDialect.Generic)]
    // ChatClientMetadata.ProviderName follows the OpenTelemetry gen_ai.provider.name
    // well-known values where possible.
    // https://learn.microsoft.com/dotnet/api/microsoft.extensions.ai.chatclientmetadata.providername
    // https://github.com/open-telemetry/semantic-conventions/blob/main/docs/registry/attributes/gen-ai.md#gen-ai-provider-name
    [InlineData("gcp.gemini", null, SchemaDialect.Gemini)]
    [InlineData("gcp.gen_ai", null, SchemaDialect.Gemini)]
    [InlineData("gcp.vertex_ai", null, SchemaDialect.Gemini)]
    [InlineData("azure.ai.openai", null, SchemaDialect.OpenAIStrict)]
    [InlineData("azure.ai.inference", null, SchemaDialect.Generic)]
    public async Task SelectsDialectFromMetadataUnlessOverridden(string provider, SchemaDialect? requested, SchemaDialect expected)
    {
        using var client = new ScriptedChatClient(provider, [Response(expected == SchemaDialect.OpenAIStrict ? """{"value":42}""" : "42")]);
        var result = await client.GetResponseAsync(Prompt, Contract<int>(), options: new() { Dialect = requested },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success);
        Assert.Equal(expected, result.Schema.Dialect);
        Assert.Equal(42, result.Value);
    }

    [Theory]
    [InlineData("""{"label":"A7","label":"B8"}""")]
    [InlineData("""{"label":"A7","unexpected":true}""")]
    [InlineData("""{"label":"ABCD"}""")]
    public async Task RejectsAmbiguousJsonUnknownWireMembersAndDeferredConstraints(string json)
    {
        // RFC 8259 §4 explains ambiguity from duplicate object keys. Claude's
        // strict schema removes maxLength, which the original draft 2020-12 schema still enforces.
        // https://www.rfc-editor.org/rfc/rfc8259.txt
        // https://platform.claude.com/docs/en/build-with-claude/structured-outputs
        using var client = new ScriptedChatClient("Anthropic", [Response(json)]);
        var result = await client.GetResponseAsync(Prompt, Contract<Slot>(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Null(result.Value);
        Assert.NotEmpty(Assert.Single(result.Attempts).Errors);
    }

    [Fact]
    public async Task StreamingReportsTypedPreviewsRestartsAndRetainsTrailingUsage()
    {
        // The first attempt starts a string but a number is required by the serializer contract.
        // The second attempts a JSON array in OpenAI's required object envelope.
        // https://www.rfc-editor.org/rfc/rfc8259.txt
        using var client = new ScriptedChatClient("openai", streams:
        [
            [Update("{\"value\":[\"invalid"), Update("\"]}"), Usage(3, 2)],
            [Update("""{"value":[4,"""), Update("7]}"), Usage(5, 3)],
        ]);
        var updates = new List<MoldeChatUpdate<int[]>>();
        await foreach (var update in client.GetStreamingResponseAsync(Prompt, Contract<int[]>(),
            options: new() { MaxRepairAttempts = 1 }, cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        Assert.Contains(updates, update => update is { AttemptNumber: 2, Snapshot.HasValue: true } &&
            update.Snapshot.Value!.SequenceEqual([4]));
        var result = Assert.IsType<MoldeChatResult<int[]>>(updates[^1].Result);
        Assert.Equal(2, updates[^1].AttemptNumber);
        Assert.True(result.Success);
        Assert.Equal<int>([4, 7], result.Value!);
        Assert.Equal(8, result.Usage?.InputTokenCount);
        Assert.Equal(5, result.Usage?.OutputTokenCount);
        Assert.Equal(13, result.Usage?.TotalTokenCount);
        Assert.Equal("""{"value":["invalid"]}""", result.Attempts[0].Response.Text);
        Assert.Equal("/value/0", Assert.Single(result.Attempts[0].Errors).InstanceLocation);
        Assert.Contains("/value/0", client.Requests[1].Messages[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamingCanDecodeAnOmissionSentinelInsideAnEnvelope()
    {
        // OpenAI requires every key. The wire null for the optional nonnullable
        // Bins property decodes to omission, so its CLR initializer supplies 8.
        using var client = new ScriptedChatClient("openai", streams:
            [[Update("""{"value":[{"bins":null},"""), Update("""{"bins":2}]}""")]]);
        var updates = new List<MoldeChatUpdate<Inventory[]>>();
        await foreach (var update in client.GetStreamingResponseAsync(Prompt, Contract<Inventory[]>(),
            cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        Assert.Contains(updates, update => update.Snapshot is { HasValue: true, Value: [{ Bins: 8 }] });
        Assert.Equal<int>([8, 2], updates[^1].Result!.Value!.Select(item => item.Bins));
    }

    [Fact]
    public async Task StreamingAnEnumWaitsForEnoughTextToMaterialize()
    {
        using var client = new ScriptedChatClient(null, streams: [[Update("\"Sto"), Update("red\"")]]);
        var updates = new List<MoldeChatUpdate<ShelfState>>();
        await foreach (var update in client.GetStreamingResponseAsync(Prompt, Contract<ShelfState>(),
            cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        Assert.False(updates[0].Snapshot!.HasValue);
        Assert.Equal(ShelfState.Stored, updates[^1].Result!.Value);
    }

    [Fact]
    public async Task StreamingHonorsFramingOptionsAndDistinguishesJsonNullFromFailure()
    {
        using var client = new ScriptedChatClient(null, streams:
            [[Update("Note: ```json\nnu"), Update("ll\n```")], [Update("null garbage")]]);
        var accepted = await CollectResult(client, new() { StreamOptions = new() { AllowLeadingProse = true, AllowCodeFence = true } });
        Assert.True(accepted.Success);
        Assert.Null(accepted.Value);
        Assert.Equal(2, Assert.Single(accepted.Attempts).Diagnostics.Count);

        var rejected = await CollectResult(client);
        Assert.False(rejected.Success);
        Assert.Single(Assert.Single(rejected.Attempts).Errors);
    }

    [Fact]
    public async Task StreamCancellationPropagatesWithoutRepair()
    {
        using var client = new ScriptedChatClient(null, streams: [[Update("""{"label":"A"""), Update("""7"}""")]]);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var reader = client.GetStreamingResponseAsync(Prompt, Contract<Slot>(),
            options: new() { MaxRepairAttempts = 1 }, cancellationToken: TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(cancellation.Token);
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("A", reader.Current.Snapshot!.Value!.Label);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.MoveNextAsync());
        Assert.Single(client.Requests);
        Assert.Equal(1, client.DisposedStreams);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task CancellationDuringDeserializationPreventsReturningAResponse(bool streaming, int cancelOnRead)
    {
        // Cancellation is deterministic here: System.Text.Json calls the hook
        // after binding the response in the same operation.
        // https://learn.microsoft.com/dotnet/api/system.text.json.serialization.metadata.jsontypeinfo.ondeserialized
        const string json = """{"Label":"A7"}""";
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        int reads = 0;
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type == typeof(Slot))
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
        var metadata = new JsonSerializerOptions { TypeInfoResolver = resolver };
        var contract = (JsonTypeInfo<Slot>)metadata.GetTypeInfo(typeof(Slot));
        using var client = new ScriptedChatClient(null, [Response(json)], [[Update(json)]]);
        if (streaming)
        {
            await using var reader = client.GetStreamingResponseAsync(Prompt, contract,
                cancellationToken: TestContext.Current.CancellationToken).GetAsyncEnumerator(cancellation.Token);
            if (cancelOnRead == 2)
            {
                Assert.True(await reader.MoveNextAsync());
                Assert.Equal("A7", reader.Current.Snapshot!.Value!.Label);
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.MoveNextAsync());
            Assert.Equal(1, client.DisposedStreams);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetResponseAsync(Prompt, contract,
                cancellationToken: cancellation.Token));
        }
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task AFunctionKeepsItsBindingAndRejectsInvalidWireArgumentsBeforeInvocation()
    {
        // MEAI infers the factory's parameters and omits the cancellation parameter.
        // A wire null for the optional integer restores the method's default.
        // https://learn.microsoft.com/dotnet/api/microsoft.extensions.ai.aifunctionfactory.create
        int invoked = 0;
        AIFunction original = AIFunctionFactory.Create((string sku, CancellationToken cancellation, int bins = 8) =>
        {
            invoked++;
            cancellation.ThrowIfCancellationRequested();
            return $"{sku}-{bins}";
        }, "count_stock", "Counts stock.");
        var function = original.WithMoldeSchema(SchemaDialect.OpenAIStrict);
        Assert.Equal(original.Name, function.Name);
        Assert.Equal(original.Description, function.Description);
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse("""
            {"type":"object","properties":{"sku":{"type":"string"},"bins":{"type":["integer","null"]}},
             "required":["sku","bins"],"additionalProperties":false}
            """), function.JsonSchema));

        var arguments = new AIFunctionArguments { ["sku"] = "A7", ["bins"] = null };
        object? result = await function.InvokeAsync(arguments, TestContext.Current.CancellationToken);
        Assert.Equal("A7-8", Assert.IsType<JsonElement>(result).GetString());
        arguments["unexpected"] = true;
        await Assert.ThrowsAsync<ArgumentException>(async () => await function.InvokeAsync(arguments, TestContext.Current.CancellationToken));
        Assert.Equal(1, invoked);

        var anthropic = original.CompileParameterSchema(SchemaDialect.Anthropic);
        Assert.Equal(SchemaDialect.AnthropicTool, anthropic.Dialect);
        Assert.Equal("object", anthropic.Schema.GetProperty("type").GetString());
        Assert.Equal("sku", Assert.Single(anthropic.Schema.GetProperty("required").EnumerateArray()).GetString());

        var adaptedAgain = function.WithMoldeSchema(SchemaDialect.Anthropic);
        result = await adaptedAgain.InvokeAsync(new AIFunctionArguments { ["sku"] = "B8" }, TestContext.Current.CancellationToken);
        Assert.Equal("B8-8", Assert.IsType<JsonElement>(result).GetString());
    }

    [Fact]
    public async Task AFunctionReceivesOriginalBindingsForArgumentsThatDoNotNeedDecoding()
    {
        AIFunction original = AIFunctionFactory.Create((AIFunctionArguments args, int units) => $"{args.Context!["prefix"]}{units}", "read");
        AIFunction function = original.WithMoldeSchema(SchemaDialect.Generic);
        var argument = JsonElement.Parse("7");
        var arguments = new AIFunctionArguments { Context = new Dictionary<object, object?> { ["prefix"] = "A" }, ["units"] = argument };

        Assert.Same(original.UnderlyingMethod, function.UnderlyingMethod);
        Assert.True(JsonElement.DeepEquals(original.ReturnJsonSchema!.Value, function.ReturnJsonSchema!.Value));
        var result = await function.InvokeAsync(arguments, TestContext.Current.CancellationToken);
        Assert.Equal("A7", Assert.IsType<JsonElement>(result).GetString());
    }

    [Fact]
    public async Task AFunctionRejectsDuplicateNestedKeysPreservedByTheAdapter()
    {
        int calls = 0;
        var function = AIFunctionFactory.Create((Slot slot) => { calls++; return slot.Label; }, "read_slot")
            .WithMoldeSchema(SchemaDialect.Generic);
        var arguments = new AIFunctionArguments { ["slot"] = JsonElement.Parse("""{"label":"A7","label":"B8"}""") };
        await Assert.ThrowsAsync<JsonException>(async () => await function.InvokeAsync(arguments, TestContext.Current.CancellationToken));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("escaped value")]
    [InlineData("escaped name")]
    [InlineData("UTF-8 value")]
    [InlineData("CLR string")]
    [InlineData("CLR char")]
    [InlineData("CLR name")]
    public async Task AFunctionRejectsMalformedUnicodeBeforeInvocation(string encoding)
    {
        // RFC 8259 section 8.2 identifies unpaired surrogates as incompatible
        // with interoperable JSON. A Unicode scalar such as U+1F680 is valid.
        // https://www.rfc-editor.org/rfc/rfc8259#section-8.2
        int calls = 0;
        AIFunction function = AIFunctionFactory.Create((JsonElement item) => { calls++; return item.ValueKind.ToString(); }, "inspect")
            .WithMoldeSchema(SchemaDialect.Generic);
        var valid = new AIFunctionArguments { ["item"] = JsonElement.Parse("""{"note":"\uD83D\uDE80"}""") };
        object? result = await function.InvokeAsync(valid, TestContext.Current.CancellationToken);
        Assert.Equal("Object", Assert.IsType<JsonElement>(result).GetString());

        string loneSurrogate = new((char)0xD800, 1);
        AIFunctionArguments invalid = encoding switch
        {
            "escaped value" => new() { ["item"] = JsonElement.Parse("""{"unused":["\uD800"]}""") },
            "escaped name" => new() { ["item"] = JsonElement.Parse("""{"unused":{"\uD800":0}}""") },
            "UTF-8 value" => new() { ["item"] = JsonElement.Parse((ReadOnlySpan<byte>)[(byte)'"', 0xFF, (byte)'"']) },
            "CLR string" => new() { ["item"] = loneSurrogate },
            "CLR char" => new() { ["item"] = loneSurrogate[0] },
            _ => new() { ["item"] = 0, [loneSurrogate] = 0 },
        };
        await Assert.ThrowsAsync<JsonException>(async () => await function.InvokeAsync(invalid, TestContext.Current.CancellationToken));
        Assert.Equal(1, calls);
    }

    // Nullable<T> keeps an explicit null alternative at the root; reference-type roots are non-null.
    private static async Task<MoldeChatResult<int?>> CollectResult(ScriptedChatClient client, MoldeChatOptions? options = null)
    {
        MoldeChatResult<int?>? result = null;
        await foreach (var update in client.GetStreamingResponseAsync(Prompt, Contract<int?>(),
            options: options, cancellationToken: TestContext.Current.CancellationToken))
        {
            result = update.Result;
        }
        return Assert.IsType<MoldeChatResult<int?>>(result);
    }

    private static ChatResponse Response(string text, int? input = null, int? output = null) =>
        new(new ChatMessage(ChatRole.Assistant, text))
        {
            FinishReason = ChatFinishReason.Stop,
            Usage = input.HasValue ? new UsageDetails
            {
                InputTokenCount = input,
                OutputTokenCount = output,
                TotalTokenCount = input + output,
                CachedInputTokenCount = input == 7 ? 1 : null,
                AdditionalCounts = new() { ["synthetic"] = 2 },
            } : null,
        };

    private static ChatResponseUpdate Update(string text) => new(ChatRole.Assistant, text);

    private static ChatResponseUpdate Usage(int input, int output) => new()
    {
        Contents = [new UsageContent(new() { InputTokenCount = input, OutputTokenCount = output, TotalTokenCount = input + output })],
        FinishReason = ChatFinishReason.Stop,
    };

    public sealed record Slot([property: StringLength(3)] string Label);
    public sealed record Batch(Contact[] Items);
    public sealed record Contact([property: JsonPropertyName("contact/address"), EmailAddress] string Address);
    public sealed record ParameterContact([EmailAddress] string Address);
    [JsonPolymorphic]
    [JsonDerivedType(typeof(ContactItem), "contact")]
    [JsonDerivedType(typeof(CodeItem), 7)]
    public abstract record Item;
    public sealed record ContactItem([property: EmailAddress] string Address) : Item;
    public sealed record CodeItem([property: Required] string Code) : Item;
    [JsonConverter(typeof(JsonStringEnumConverter<ShelfState>))]
    public enum ShelfState { Stored, Empty }
    public sealed class Inventory
    {
        public int Bins { get; init; } = 8;
    }
}

internal sealed class ScriptedChatClient(string? provider, ChatResponse[]? responses = null, ChatResponseUpdate[][]? streams = null) : IChatClient
{
    internal List<(ChatMessage[] Messages, ChatOptions Options)> Requests { get; } = [];
    internal int DisposedStreams { get; private set; }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Add((messages.ToArray(), options!));
        return Task.FromResult(responses![Requests.Count - 1]);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Requests.Add((messages.ToArray(), options!));
        try
        {
            foreach (var update in streams![Requests.Count - 1])
            {
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                yield return update;
            }
        }
        finally
        {
            DisposedStreams++;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata) && serviceKey is null && provider is not null ? new ChatClientMetadata(provider) : null;

    public void Dispose() { }
}
