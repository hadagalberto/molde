# Molde

O Molde gera esquemas JSON no draft 2020-12 a partir de contratos de serialização do .NET 10 e valida JSON antes da desserialização. Ele usa as configurações de nomes, membros obrigatórios e conversores do System.Text.Json. Para saídas estruturadas, o Molde adapta o esquema ao OpenAI, Anthropic, Gemini ou Ollama e valida as restrições que o provedor não consegue expressar. [Dialetos dos provedores](docs/dialects.md)

## Gerar um esquema e validar JSON

O exemplo aceita um objeto com `code` do tipo texto e `units` do tipo inteiro. Um resultado vazio indica que o documento atende ao esquema. Cada erro identifica o valor da instância e a regra do esquema por meio de JSON Pointers.

```csharp
using System.Collections.Generic;
using System.Text.Json;
using Molde;

namespace Molde.Examples;

public static class StockExample
{
    public static IReadOnlyList<ValidationError> Validate(string json)
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var schema = SchemaExporter.Export(typeof(Stock), options);
        var validator = SchemaValidator.Parse(schema.ToJsonString());
        return validator.Validate(json);
    }

    private sealed record Stock(string Code, int Units);
}
```

Consulte a [documentação de validação](docs/validation.md) para conhecer as palavras-chave aceitas, o mapeamento de DataAnnotations e as limitações.

Use [`MoldeStream<T>`](docs/streaming.md) para ler valores parciais tipados, acompanhar os caminhos JSON concluídos e detectar quando a resposta já não pode atender ao esquema.

Use [Molde.Extensions.AI](docs/chat.md) para obter respostas tipadas, acompanhar valores parciais, limitar tentativas de correção e adaptar esquemas de parâmetros de funções. A [CLI `molde`](docs/cli.md) exporta esquemas, explica as transformações e verifica arquivos JSON Schema.
