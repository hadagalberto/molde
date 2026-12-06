using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Molde.Cli;

internal static class CliApplication
{
    private const int MaxSchemaFileLength = 16 * 1024 * 1024;
    private const string Usage = """
        Usage
          molde schema <assembly> <type> --dialect <dialect> [--explain]
          molde lint <schema.json> --dialect <dialect>
        Dialects
          generic, openai-strict, anthropic, anthropic-tool, gemini, gemini-response-schema, ollama
        """;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private static readonly Encoding[] SchemaEncodings =
    [
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true),
        new UTF32Encoding(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true),
        new UTF32Encoding(bigEndian: true, byteOrderMark: true, throwOnInvalidCharacters: true),
        new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true),
        new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true),
    ];

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args is ["--help"] or ["schema" or "lint", "--help"])
        {
            output.WriteLine(Usage);
            return 0;
        }

        switch (args)
        {
            case ["schema", var assembly, var type, "--dialect", var name, ..] when
                args.Length == 5 || args is [.., "--explain"] && args.Length == 6:
                return ParseDialect(name) is { } schemaDialect
                    ? PrintSchema(assembly, type, schemaDialect, args.Length == 6, output, error)
                    : UsageError(error, $"Unknown dialect '{name}'.");
            case ["lint", var input, "--dialect", var name]:
                return ParseDialect(name) is { } lintDialect
                    ? Lint(input, lintDialect, error)
                    : UsageError(error, $"Unknown dialect '{name}'.");
            case ["schema" or "lint", ..]:
                return UsageError(error, $"Invalid arguments for '{args[0]}'.");
            case []:
                return UsageError(error, "Specify a command.");
            default:
                return UsageError(error, $"Unknown command '{args[0]}'.");
        }
    }

    private static int UsageError(TextWriter error, string message)
    {
        WriteDiagnostic(error, message);
        error.WriteLine(Usage);
        return 2;
    }

    private static int PrintSchema(string assembly, string type, SchemaDialect dialect, bool explain, TextWriter output, TextWriter error)
    {
        string path;
        ContractLoadContext context;
        try
        {
            path = Path.GetFullPath(assembly);
            context = new ContractLoadContext(path);
        }
        catch (Exception failure) when (failure is ArgumentException or InvalidOperationException || IsAssemblyLoadFailure(failure))
        {
            WriteDiagnostic(error, $"Unable to load assembly '{assembly}'. {failure.Message}");
            return 3;
        }
        try
        {
            Type? contract;
            try
            {
                contract = context.LoadFromAssemblyPath(path).GetType(type);
            }
            catch (Exception failure) when (failure is ArgumentException or TypeLoadException or ReflectionTypeLoadException)
            {
                WriteDiagnostic(error, $"Unable to resolve type '{type}' in '{assembly}'. {failure.Message}");
                return 3;
            }
            if (contract is null)
            {
                WriteDiagnostic(error, $"Type '{type}' was not found in '{assembly}'.");
                return 3;
            }

            CompiledSchema schema;
            try
            {
                schema = SchemaExporter.ExportForDialect(contract, dialect);
            }
            catch (Exception failure) when (ContractFailure(failure) is ArgumentException or NotSupportedException or JsonException or InvalidOperationException)
            {
                WriteDiagnostic(error, $"Unable to export schema for type '{type}'. {DescribeSchemaError(ContractFailure(failure))}");
                return 1;
            }
            output.WriteLine(JsonSerializer.Serialize(schema.Schema, Indented));
            if (explain)
            {
                error.WriteLine(Explain(schema.Transforms).ToJsonString(Indented));
            }
            return 0;
        }
        catch (Exception failure) when (IsAssemblyLoadFailure(failure))
        {
            WriteDiagnostic(error, $"Unable to load assembly '{assembly}' or one of its dependencies. {failure.Message}");
            return 3;
        }
        finally
        {
            context.Unload();
        }
    }

    private static bool IsAssemblyLoadFailure(Exception failure) =>
        failure is IOException or UnauthorizedAccessException or BadImageFormatException or TypeLoadException or ReflectionTypeLoadException;

    // The serializer constructs attributed converters through reflection.
    private static Exception ContractFailure(Exception failure) =>
        failure is TargetInvocationException { InnerException: { } cause } ? cause : failure;

    private static int Lint(string input, SchemaDialect dialect, TextWriter error)
    {
        string json;
        try
        {
            json = ReadSchema(input);
        }
        catch (DecoderFallbackException)
        {
            WriteDiagnostic(error, $"Invalid JSON in schema file '{input}'. The file contains an invalid Unicode sequence.");
            return 1;
        }
        catch (JsonException failure)
        {
            WriteDiagnostic(error, $"Unable to lint schema file '{input}'. {failure.Message}");
            return 1;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException)
        {
            WriteDiagnostic(error, $"Unable to read schema file '{input}'. {failure.Message}");
            return 3;
        }
        try
        {
            var schema = SchemaCompiler.Compile(json, dialect);
            foreach (var change in schema.Transforms)
            {
                string path = JsonSerializer.Serialize(change.Path);
                error.WriteLine($"{path} {change.Rule} ({change.SemanticImpact})");
            }
            return schema.Transforms.Count == 0 ? 0 : 1;
        }
        catch (Exception failure) when (failure is ArgumentException or NotSupportedException or JsonException)
        {
            WriteDiagnostic(error, $"Unable to lint schema file '{input}'. {DescribeSchemaError(failure)}");
            return 1;
        }
    }

    private static string ReadSchema(string path)
    {
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[4];
        int count = file.ReadAtLeast(header, header.Length, false);
        Encoding encoding = SchemaEncodings[0];
        int preambleLength = 0;
        foreach (Encoding candidate in SchemaEncodings)
        {
            if (header[..count].StartsWith(candidate.Preamble))
            {
                encoding = candidate;
                preambleLength = candidate.Preamble.Length;
                break;
            }
        }
        file.Position = preambleLength;
        using var reader = new StreamReader(file, encoding, detectEncodingFromByteOrderMarks: false);
        var text = new StringBuilder();
        Span<char> buffer = stackalloc char[1024];
        while ((count = reader.Read(buffer)) != 0)
        {
            if (count > MaxSchemaFileLength - text.Length)
            {
                throw new JsonException($"The schema file exceeds the limit of {MaxSchemaFileLength} UTF-16 code units.");
            }
            text.Append(buffer[..count]);
        }
        return text.ToString();
    }

    private static string DescribeSchemaError(Exception failure) =>
        failure is JsonException ? $"Invalid JSON. {failure.Message}" : failure.Message;

    private static void WriteDiagnostic(TextWriter error, string message)
    {
        int start = 0;
        for (int index = 0; index < message.Length; index++)
        {
            char character = message[index];
            if (char.IsControl(character))
            {
                error.Write(message.AsSpan(start, index - start));
                error.Write(FormattableString.Invariant($"\\u{(int)character:X4}"));
                start = index + 1;
            }
        }
        error.WriteLine(message.AsSpan(start));
    }

    private static JsonArray Explain(IReadOnlyList<SchemaTransform> transforms)
    {
        var changes = new JsonArray();
        foreach (var change in transforms)
        {
            var entry = new JsonObject
            {
                ["path"] = change.Path,
                ["rule"] = change.Rule,
                ["semanticImpact"] = change.SemanticImpact.ToString(),
            };
            if (change.Before is { } before)
            {
                entry["before"] = JsonNode.Parse(before.GetRawText());
            }
            if (change.After is { } after)
            {
                entry["after"] = JsonNode.Parse(after.GetRawText());
            }
            changes.Add(entry);
        }
        return changes;
    }

    private static SchemaDialect? ParseDialect(string name) => name.ToUpperInvariant() switch
    {
        "GENERIC" => SchemaDialect.Generic,
        "OPENAI-STRICT" => SchemaDialect.OpenAIStrict,
        "ANTHROPIC" => SchemaDialect.Anthropic,
        "ANTHROPIC-TOOL" => SchemaDialect.AnthropicTool,
        "GEMINI" => SchemaDialect.Gemini,
        "GEMINI-RESPONSE-SCHEMA" => SchemaDialect.GeminiResponseSchema,
        "OLLAMA" => SchemaDialect.Ollama,
        _ => null,
    };

    private sealed class ContractLoadContext(string assemblyPath) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver _resolver = new(assemblyPath);

        protected override Assembly? Load(AssemblyName assemblyName) =>
            _resolver.ResolveAssemblyToPath(assemblyName) is { } path ? LoadFromAssemblyPath(path) : null;
    }
}
