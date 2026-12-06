using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Molde.Cli;

internal static class CliApplication
{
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

        try
        {
            switch (args)
            {
                case ["schema", var assembly, var type, "--dialect", var name, ..] when
                    (args.Length == 5 || args is [.., "--explain"] && args.Length == 6) && ParseDialect(name) is { } dialect:
                    return PrintSchema(assembly, type, dialect, args.Length == 6, output, error);
                case ["lint", var input, "--dialect", var name] when ParseDialect(name) is { } dialect:
                    return Lint(input, dialect, error);
                default:
                    error.WriteLine(Usage);
                    return 2;
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or BadImageFormatException or TypeLoadException
            or ReflectionTypeLoadException)
        {
            error.WriteLine($"Unable to read the input. {failure.Message}");
            return 3;
        }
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
        catch (Exception failure) when (failure is ArgumentException or InvalidOperationException)
        {
            error.WriteLine($"Unable to load the assembly. {failure.Message}");
            return 3;
        }
        try
        {
            Type? contract;
            try
            {
                contract = context.LoadFromAssemblyPath(path).GetType(type);
            }
            catch (ArgumentException failure)
            {
                error.WriteLine($"Unable to resolve the type. {failure.Message}");
                return 3;
            }
            if (contract is null)
            {
                error.WriteLine($"Type '{type}' was not found in '{assembly}'.");
                return 3;
            }

            try
            {
                var schema = SchemaExporter.ExportForDialect(contract, dialect);
                output.WriteLine(JsonSerializer.Serialize(schema.Schema, Indented));
                if (explain)
                {
                    error.WriteLine(Explain(schema.Transforms).ToJsonString(Indented));
                }
                return 0;
            }
            catch (Exception failure) when (failure is ArgumentException or NotSupportedException or JsonException or InvalidOperationException)
            {
                WriteSchemaError(error, failure);
                return 1;
            }
        }
        finally
        {
            context.Unload();
        }
    }

    private static int Lint(string input, SchemaDialect dialect, TextWriter error)
    {
        string json;
        try
        {
            json = ReadSchema(input);
        }
        catch (DecoderFallbackException)
        {
            error.WriteLine("Invalid JSON. The schema file contains an invalid Unicode sequence.");
            return 1;
        }
        catch (ArgumentException failure)
        {
            error.WriteLine($"Unable to read the schema. {failure.Message}");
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
            WriteSchemaError(error, failure);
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
        return reader.ReadToEnd();
    }

    private static void WriteSchemaError(TextWriter error, Exception failure) =>
        error.WriteLine(failure is JsonException ? $"Invalid JSON. {failure.Message}" : failure.Message);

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
