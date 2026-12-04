namespace Molde;

/// <summary>Selects the schema syntax and constraints of a structured-output API.</summary>
public enum SchemaDialect
{
    /// <summary>Molde's supported subset of JSON Schema draft 2020-12.</summary>
    Generic,
    /// <summary>OpenAI Structured Outputs with strict mode enabled.</summary>
    OpenAIStrict,
    /// <summary>Claude JSON output in output_config.format.schema.</summary>
    Anthropic,
    /// <summary>Claude strict tool input_schema, which requires an object root.</summary>
    AnthropicTool,
    /// <summary>Gemini responseJsonSchema using JSON Schema syntax.</summary>
    Gemini,
    /// <summary>Gemini responseSchema using the OpenAPI Schema object.</summary>
    GeminiResponseSchema,
    /// <summary>Ollama's local structured-output format.</summary>
    Ollama,
}
