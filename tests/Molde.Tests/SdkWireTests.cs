using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text.Json;
using Anthropic;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Molde.Extensions.AI;
using OpenAI;

namespace Molde.Tests;

public sealed class SdkWireTests
{
    private const string SkuSchema = """
        {"type":"object","properties":{"sku":{"type":"string"}},"required":["sku"],"additionalProperties":false}
        """;
    // System.Text.Json's exporter allows a reference-type root to be null.
    // OpenAI needs an object root, so the nullable contract is inside value.
    // https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/extract-schema
    private const string OpenAiSkuSchema = """
        {"type":"object","properties":{"value":{"type":["object","null"],"properties":{"sku":{"type":"string"}},
          "required":["sku"],"additionalProperties":false}},"required":["value"],"additionalProperties":false}
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenAiSendsTheExactStrictResponseFormat(bool streaming)
    {
        // The official Chat Completions API specifies response_format.json_schema and strict.
        // https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create
        const string completion = """
            {"id":"chatcmpl-synthetic","object":"chat.completion","created":1,"model":"gpt-4o-mini",
             "choices":[{"index":0,"message":{"role":"assistant","content":"{\"value\":{\"sku\":\"A7\"}}"},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":5,"completion_tokens":3,"total_tokens":8}}
            """;
        const string events = """
            data: {"id":"chatcmpl-synthetic","object":"chat.completion.chunk","created":1,"model":"gpt-4o-mini","choices":[{"index":0,"delta":{"role":"assistant","content":"{\"value\":{\"sku\":\"A"},"finish_reason":null}]}

            data: {"id":"chatcmpl-synthetic","object":"chat.completion.chunk","created":1,"model":"gpt-4o-mini","choices":[{"index":0,"delta":{"content":"7\"}}"},"finish_reason":"stop"}]}

            data: {"id":"chatcmpl-synthetic","object":"chat.completion.chunk","created":1,"model":"gpt-4o-mini","choices":[],"usage":{"prompt_tokens":5,"completion_tokens":3,"total_tokens":8}}

            data: [DONE]


            """;
        using var timeout = Timeout();
        var cancellation = timeout.Token;
        await using var server = new WireServer("/v1/chat/completions", streaming ? events : completion, streaming);
        Uri endpoint = await server.StartAsync(cancellation);
        using var http = DirectHttpClient();
        var sdk = new OpenAIClient(new ApiKeyCredential("local-" + "fixture"), new OpenAIClientOptions
        {
            Endpoint = new Uri(endpoint, "/v1"),
            Transport = new HttpClientPipelineTransport(http),
            RetryPolicy = new ClientRetryPolicy(0),
        });
        using var client = sdk.GetChatClient("gpt-4o-mini").AsIChatClient();

        await AssertSkuResponseAsync(client, SchemaDialect.OpenAIStrict, streaming, cancellation);

        string streamFields = streaming ? ""","stream":true,"stream_options":{"include_usage":true}""" : "";
        await server.AssertRequestAsync($$"""
            {"model":"gpt-4o-mini","messages":[{"role":"user","content":"Name the stock code."}],
             "max_completion_tokens":32,"response_format":{"type":"json_schema","json_schema":{
             "name":"molde_response","strict":true,"schema":{{OpenAiSkuSchema}}} },
             "tools":[{"type":"function","function":{"name":"count_stock","description":"Counts stock.",
             "strict":true,"parameters":{{SkuSchema}}} }],"tool_choice":"auto"{{streamFields}} }
            """, cancellation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnthropicSendsTheExactStructuredOutputConfig(bool streaming)
    {
        // The Messages API carries the schema in output_config.format.schema and
        // returns usage in message_start/message_delta for a stream.
        // https://platform.claude.com/docs/en/build-with-claude/structured-outputs
        // https://platform.claude.com/docs/en/build-with-claude/streaming
        const string message = """
            {"id":"msg_synthetic","type":"message","role":"assistant","model":"claude-haiku-4-5-20251001",
             "content":[{"type":"text","text":"{\"sku\":\"A7\"}"}],"stop_reason":"end_turn","stop_sequence":null,
             "usage":{"input_tokens":5,"output_tokens":3}}
            """;
        const string events = """
            event: message_start
            data: {"type":"message_start","message":{"id":"msg_synthetic","type":"message","role":"assistant","model":"claude-haiku-4-5-20251001","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":5,"output_tokens":0}}}

            event: content_block_start
            data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"{\"sku\":\"A"}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"7\"}"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":0}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":3}}

            event: message_stop
            data: {"type":"message_stop"}


            """;
        using var timeout = Timeout();
        var cancellation = timeout.Token;
        await using var server = new WireServer("/v1/messages", streaming ? events : message, streaming);
        Uri endpoint = await server.StartAsync(cancellation);
        using var http = DirectHttpClient();
        using var sdk = new AnthropicClient(new()
        {
            ApiKey = "local-" + "fixture",
            AuthToken = null,
            BaseUrl = endpoint.ToString(),
            HttpClient = http,
            MaxRetries = 0,
        });
        using var client = sdk.AsIChatClient("claude-haiku-4-5-20251001");

        await AssertSkuResponseAsync(client, SchemaDialect.Anthropic, streaming, cancellation);

        string streamField = streaming ? ""","stream":true""" : "";
        await server.AssertRequestAsync($$"""
            {"model":"claude-haiku-4-5-20251001","max_tokens":32,
             "messages":[{"role":"user","content":[{"type":"text","text":"Name the stock code."}]}],
             "output_config":{"format":{"type":"json_schema","schema":{{SkuSchema}}} },
             "tools":[{"name":"count_stock","description":"Counts stock.","strict":true,"input_schema":{{SkuSchema}} } ],
             "tool_choice":{"type":"auto"}{{streamField}} }
            """, cancellation);
    }

    private static CancellationTokenSource Timeout()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return timeout;
    }

    private static HttpClient DirectHttpClient() =>
        new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };

    private static async Task AssertSkuResponseAsync(IChatClient client, SchemaDialect toolDialect, bool streaming, CancellationToken cancellation)
    {
        ChatMessage[] messages = [new(ChatRole.User, "Name the stock code.")];
        var function = AIFunctionFactory.Create((string sku) => sku.Length, "count_stock", "Counts stock.");
        var options = new ChatOptions { MaxOutputTokens = 32, Tools = [function.WithMoldeSchema(toolDialect)], ToolMode = ChatToolMode.Auto };
        MoldeChatResult<StockCode>? result = null;
        if (streaming)
        {
            var previews = new List<string>();
            await foreach (var update in client.GetStreamingResponseAsync(messages, ChatIntegrationTests.Contract<StockCode>(),
                options, cancellationToken: cancellation))
            {
                result = update.Result;
                if (update.Snapshot?.Value is { Sku: { } sku })
                {
                    previews.Add(sku);
                }
            }
            Assert.Contains("A", previews);
        }
        else
        {
            result = await client.GetResponseAsync(messages, ChatIntegrationTests.Contract<StockCode>(),
                options, cancellationToken: cancellation);
        }

        Assert.NotNull(result);
        Assert.True(result.Success, string.Join("\n", result.Attempts.SelectMany(attempt => attempt.Errors).Select(error => error.Message)));
        Assert.Equal("A7", Assert.IsType<StockCode>(result.Value).Sku);
        Assert.Equal(5, result.Usage?.InputTokenCount);
        Assert.Equal(3, result.Usage?.OutputTokenCount);
    }

    public sealed record StockCode(string Sku);

    private sealed class WireServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly TaskCompletionSource<JsonElement> _request = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WireServer(string path, string response, bool streaming)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(options =>
            {
                options.Listen(IPAddress.Loopback, 0);
                options.Limits.MaxRequestBodySize = 16 * 1024;
            });
            _app = builder.Build();
            _app.MapPost(path, async context =>
            {
                using var body = await JsonDocument.ParseAsync(context.Request.Body,
                    new JsonDocumentOptions { AllowDuplicateProperties = false }, context.RequestAborted);
                if (!_request.TrySetResult(body.RootElement.Clone()))
                {
                    context.Response.StatusCode = StatusCodes.Status409Conflict;
                    return;
                }
                context.Response.ContentType = streaming ? "text/event-stream" : "application/json";
                await context.Response.WriteAsync(response, context.RequestAborted);
            });
        }

        public async Task<Uri> StartAsync(CancellationToken cancellation)
        {
            await _app.StartAsync(cancellation);
            return new Uri(Assert.Single(_app.Urls));
        }

        public async Task AssertRequestAsync(string expected, CancellationToken cancellation)
        {
            var actual = await _request.Task.WaitAsync(cancellation);
            Assert.True(JsonElement.DeepEquals(JsonElement.Parse(expected), actual), $"Expected:\n{expected}\nActual:\n{actual}");
        }

        public async ValueTask DisposeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _app.StopAsync(timeout.Token);
            await _app.DisposeAsync();
        }
    }
}
