using System.Diagnostics;
using System.Text.Json;
using Molde.Cli;

namespace Molde.Tests;

public sealed class CliTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SchemaWritesJsonAndOptionallyExplainsItsOpenAiRewrites(bool explain)
    {
        // OpenAI requires all object properties and disallows additional properties.
        // A requested class root is non-null, so it is sent without an envelope.
        // https://developers.openai.com/api/docs/guides/structured-outputs?api-mode=chat
        // https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/extract-schema
        string[] arguments = ["schema", typeof(Stock).Assembly.Location, typeof(Stock).FullName!, "--dialect", "openai-strict"];
        var (code, output, error) = Run(explain ? [.. arguments, "--explain"] : arguments);
        Assert.Equal(0, code);
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse("""
            {"type":"object","properties":{"Code":{"type":"string"}},"required":["Code"],"additionalProperties":false}
            """), JsonElement.Parse(output)), output);
        if (explain)
        {
            var closure = Assert.Single(JsonElement.Parse(error).EnumerateArray(),
                change => change.GetProperty("path").ValueEquals("/additionalProperties"));
            Assert.False(closure.GetProperty("after").GetBoolean());
            Assert.Equal("ProviderRestriction", closure.GetProperty("semanticImpact").GetString());
        }
        else
        {
            Assert.Empty(error);
        }
    }

    [Theory]
    [InlineData("""{"type":"string"}""", 0, "")]
    [InlineData("""{"type":"string","pattern":"^X"}""", 1, "/pattern")]
    [InlineData("""{"$ref":"https://example.invalid/schema"}""", 1, "/$ref")]
    [InlineData("""{"type":"typo"}""", 1, "/type")]
    [InlineData("""{"type":"string","type":"integer"}""", 1, "JSON")]
    [InlineData("{", 1, "JSON")]
    public void LintReportsCompatibilityAndInvalidSchemas(string schema, int expected, string diagnostic)
    {
        // Gemini's JSON Schema subset omits pattern. Draft 2020-12 defines
        // the accepted type names. Molde's reference scope is document-local.
        // https://ai.google.dev/api/generate-content#v1beta.GenerationConfig
        // https://json-schema.org/draft/2020-12/json-schema-validation#name-type
        string directory = Path.Combine(AppContext.BaseDirectory, "TestResults");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"{Guid.NewGuid():N}.json");
        File.WriteAllText(path, schema);
        try
        {
            var (code, output, error) = Run("lint", path, "--dialect", "gemini");
            Assert.Equal(expected, code);
            Assert.Empty(output);
            if (diagnostic.Length == 0)
            {
                Assert.Empty(error);
            }
            else
            {
                Assert.Contains(diagnostic, error, StringComparison.Ordinal);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("schema model.dll Stock")]
    [InlineData("schema model.dll Stock --dialect nope")]
    [InlineData("lint schema.json --dialect Gemini --explain")]
    [InlineData("lint schema.json --dialect 1")]
    [InlineData("lint schema.json --dialect ollama extra")]
    public void UsageErrorsReturnTwo(string command)
    {
        var (code, output, error) = Run(command.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(2, code);
        Assert.Empty(output);
        Assert.Contains("Usage", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("schema")]
    [InlineData("lint")]
    public void HelpReturnsZero(string command)
    {
        var (code, output, error) = Run(command == "--help" ? [command] : [command, "--help"]);
        Assert.Equal(0, code);
        Assert.Contains("molde schema", output, StringComparison.Ordinal);
        Assert.Contains("molde lint", output, StringComparison.Ordinal);
        Assert.Empty(error);
    }

    [Fact]
    public void FileAndTypeLoadingFailuresReturnThree()
    {
        string missing = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.dll");
        Assert.Equal(3, Run("schema", missing, "Stock", "--dialect", "generic").Code);
        Assert.Equal(3, Run("schema", typeof(Stock).Assembly.Location, "Unknown.Type", "--dialect", "generic").Code);
        // Assembly.GetType throws for an empty name. The CLI must still report its
        // documented type-loading exit code.
        // https://learn.microsoft.com/dotnet/api/system.reflection.assembly.gettype
        Assert.Equal(3, Run("schema", typeof(Stock).Assembly.Location, "", "--dialect", "generic").Code);
        Assert.Equal(3, Run("lint", missing, "--dialect", "gemini").Code);
        Assert.Equal(3, Run("lint", "", "--dialect", "gemini").Code);
        Assert.Equal(3, Run("schema", "", "Stock", "--dialect", "generic").Code);
        Assert.Equal(3, Run("schema", Path.ChangeExtension(typeof(Stock).Assembly.Location, ".deps.json"),
            "NotAnAssembly", "--dialect", "generic").Code);
    }

    [Fact]
    public void LintRejectsInvalidTextEncodingAndPreservesBomDetection()
    {
        // RFC 8259 section 8.1 requires UTF-8 for interoperable JSON and allows a
        // reader to ignore a BOM. The CLI also accepts UTF-16 and UTF-32 local files.
        // https://www.rfc-editor.org/rfc/rfc8259#section-8.1
        string path = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.json");
        try
        {
            const string schema = """{"description":"🚀","type":"string"}""";
            foreach (var encoding in new System.Text.Encoding[] {
                new System.Text.UTF8Encoding(true), System.Text.Encoding.Unicode, System.Text.Encoding.BigEndianUnicode,
                System.Text.Encoding.UTF32, new System.Text.UTF32Encoding(true, true) })
            {
                File.WriteAllText(path, schema, encoding);
                Assert.Equal(0, Run("lint", path, "--dialect", "generic").Code);
            }
            File.WriteAllBytes(path, [.. "{\"description\":\""u8, 0xFF, .. "\"}"u8]);
            var (code, output, error) = Run("lint", path, "--dialect", "generic");
            Assert.Equal(1, code);
            Assert.Empty(output);
            Assert.Contains("Invalid JSON", error, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void LintEscapesControlsInSchemaDiagnostics()
    {
        // RFC 8259 section 7 permits escaped control characters in names. The
        // CLI must keep them escaped when describing an unknown keyword.
        // https://www.rfc-editor.org/rfc/rfc8259#section-7
        string path = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """{"unknown\u001B\n\u009B":true}""");
            var (code, output, error) = Run("lint", path, "--dialect", "generic");
            Assert.Equal(1, code);
            Assert.Empty(output);
            Assert.Contains(@"unknown\u001B\u000A\u009B", error, StringComparison.Ordinal);
            Assert.DoesNotContain(error.TrimEnd('\r', '\n'), char.IsControl);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void LintEnforcesTheDecodedSchemaFileSizeLimit()
    {
        // RFC 8259 section 2 permits trailing spaces. Both documents are valid
        // JSON, so the extra code unit is the only reason to reject the second.
        // https://www.rfc-editor.org/rfc/rfc8259#section-2
        const int limit = 16 * 1024 * 1024;
        string path = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.json");
        try
        {
            using (var file = File.Create(path))
            {
                file.Write("true"u8);
                byte[] spaces = new byte[4096];
                spaces.AsSpan().Fill((byte)' ');
                for (int remaining = limit - 4; remaining > 0; remaining -= spaces.Length)
                {
                    file.Write(spaces.AsSpan(0, Math.Min(remaining, spaces.Length)));
                }
            }
            Assert.Equal(0, Run("lint", path, "--dialect", "generic").Code);
            File.AppendAllText(path, " ");
            var (code, output, error) = Run("lint", path, "--dialect", "generic");
            Assert.Equal(1, code);
            Assert.Empty(output);
            Assert.Contains("schema file exceeds", error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void UnsupportedClrContractReturnsOne()
    {
        var (code, output, error) = Run("schema", typeof(Stock).Assembly.Location, typeof(DictionaryStock).FullName!,
            "--dialect", "openai-strict");
        Assert.Equal(1, code);
        Assert.Empty(output);
        Assert.Contains("additionalProperties", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DocumentedCommandsRunThroughTheExecutable()
    {
        string[] markdown = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "docs", "cli.md"));
        int start = Array.IndexOf(markdown, "```sh");
        int end = Array.IndexOf(markdown, "```", start + 1);
        Assert.True(start >= 0 && end > start);
        Assert.Equal(2, end - start - 1);

        string directory = Path.Combine(AppContext.BaseDirectory, "TestResults");
        Directory.CreateDirectory(directory);
        string schema = Path.Combine(directory, $"{Guid.NewGuid():N}.json");
        File.WriteAllText(schema, """{"type":"string"}""");
        try
        {
            foreach (string command in markdown[(start + 1)..end])
            {
                string[] tokens = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal("molde", tokens[0]);
                string[] arguments = tokens[1..].Select(token => token switch
                {
                    "\"$assembly\"" => typeof(Stock).Assembly.Location,
                    "\"$type\"" => typeof(Stock).FullName!,
                    "\"$schema\"" => schema,
                    _ => token,
                }).ToArray();
                var result = await RunExecutableAsync(arguments, TestContext.Current.CancellationToken);
                Assert.Equal(0, result.Code);
                if (tokens[1] == "schema")
                {
                    // OpenAI's root is an object, and a requested class root needs no envelope.
                    // https://developers.openai.com/api/docs/guides/structured-outputs?api-mode=chat
                    Assert.Equal("object", JsonElement.Parse(result.Output).GetProperty("type").GetString());
                    Assert.Contains("close-object", result.Error, StringComparison.Ordinal);
                    Assert.DoesNotContain("wrap-root", result.Error, StringComparison.Ordinal);
                }
                else
                {
                    Assert.Empty(result.Output);
                    Assert.Empty(result.Error);
                }
            }
        }
        finally
        {
            File.Delete(schema);
        }
    }

    private static async Task<(int Code, string Output, string Error)> RunExecutableAsync(string[] args, CancellationToken cancellation)
    {
        var start = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Molde.Cli.dll"));
        foreach (string argument in args)
        {
            start.ArgumentList.Add(argument);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var process = Process.Start(start)!;
        try
        {
            Task<string> output = ReadBoundedAsync(process.StandardOutput, timeout.Token);
            Task<string> error = ReadBoundedAsync(process.StandardError, timeout.Token);
            await Task.WhenAll(output, error, process.WaitForExitAsync(timeout.Token));
            return (process.ExitCode, await output, await error);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken cancellation)
    {
        const int maxChars = 16 * 1024;
        var captured = new System.Text.StringBuilder();
        var buffer = new char[1024];
        bool overflow = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellation)) != 0)
        {
            int retained = Math.Min(count, maxChars - captured.Length);
            captured.Append(buffer, 0, retained);
            overflow |= retained != count;
        }
        Assert.False(overflow, "The CLI exceeded the test's output limit.");
        return captured.ToString();
    }

    private static (int Code, string Output, string Error) Run(params string[] args)
    {
        using var output = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        using var error = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        return (CliApplication.Run(args, output, error), output.ToString(), error.ToString());
    }

    public sealed class Stock
    {
        public required string Code { get; init; }
    }

    public sealed class DictionaryStock
    {
        public required Dictionary<string, int> Counts { get; init; }
    }
}
