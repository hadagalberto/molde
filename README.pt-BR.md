# Molde

[![NuGet Molde](https://img.shields.io/nuget/v/Molde.svg?label=Molde)](https://www.nuget.org/packages/Molde)
[![NuGet Molde.Extensions.AI](https://img.shields.io/nuget/v/Molde.Extensions.AI.svg?label=Molde.Extensions.AI)](https://www.nuget.org/packages/Molde.Extensions.AI)
[![NuGet Molde.Generator](https://img.shields.io/nuget/v/Molde.Generator.svg?label=Molde.Generator)](https://www.nuget.org/packages/Molde.Generator)
[![NuGet Molde.Cli](https://img.shields.io/nuget/v/Molde.Cli.svg?label=Molde.Cli)](https://www.nuget.org/packages/Molde.Cli)

O Molde gera esquemas JSON no draft 2020-12 a partir de contratos de serialização do .NET 10 e valida JSON antes da desserialização. Ele usa os metadados de esquema que o System.Text.Json disponibiliza para nomes, membros obrigatórios e conversores. Para saídas estruturadas, o Molde adapta o esquema ao OpenAI, Anthropic, Gemini ou Ollama e valida as restrições que o provedor não consegue expressar. [Dialetos dos provedores](docs/dialects.md)

## Instalação

Os pacotes estão no NuGet e têm como alvo o .NET 10:

- [`Molde`](https://www.nuget.org/packages/Molde): exportação de esquemas, validação, dialetos dos provedores e leitura incremental. Execute `dotnet add package Molde`.
- [`Molde.Extensions.AI`](https://www.nuget.org/packages/Molde.Extensions.AI): respostas tipadas e esquemas de ferramentas para Microsoft.Extensions.AI. Execute `dotnet add package Molde.Extensions.AI`.
- [`Molde.Generator`](https://www.nuget.org/packages/Molde.Generator): esquemas em tempo de compilação e leitores para Native AOT, usado junto com `Molde`. Execute `dotnet add package Molde.Generator`.
- [`Molde.Cli`](https://www.nuget.org/packages/Molde.Cli): o comando `molde` como ferramenta .NET. Execute `dotnet tool install --global Molde.Cli`.

### Compilar a partir do código

Para testar mudanças ainda não publicadas, clone o repositório e execute `dotnet pack -c Release -o artifacts/packages`. Depois use a pasta local como origem de pacotes, por exemplo `dotnet add package Molde --version 0.1.0 --source artifacts/packages`. O [guia de contribuição](CONTRIBUTING.md) lista os comandos de compilação e de teste.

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
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            RespectRequiredConstructorParameters = true,
        };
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

## Gerar um esquema e um leitor para Native AOT

Adicione `Molde.Generator` ao projeto junto com `Molde` e forneça um contexto gerado pelo System.Text.Json. O `MoldeContract` gerado expõe o esquema e o leitor de valores parciais. [Referência do gerador](docs/generator.md)

```csharp
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using System.Threading;
using Molde;

namespace Molde.Examples;

[MoldeSchema(typeof(ShelfJsonContext))]
public partial record ShelfCount([property: StringLength(3)] string Code, int Units);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ShelfCount))]
internal sealed partial class ShelfJsonContext : JsonSerializerContext;

public static class GeneratorExample
{
    public static IAsyncEnumerable<Partial<ShelfCount>> ReadAsync(IAsyncEnumerable<string> deltas,
        CancellationToken cancellationToken = default) =>
        ShelfCount.MoldeContract.CreateStream().ReadAsync(deltas, cancellationToken);
}
```

Consulte as [limitações conhecidas](docs/limitations.md), as [medições de desempenho](docs/benchmarks.md), o [histórico de mudanças](CHANGELOG.md) e o [guia de contribuição](CONTRIBUTING.md).

## Licença

MIT. Consulte o arquivo [LICENSE](LICENSE). O workflow de release (`.github/workflows/release.yml`) publica os quatro pacotes no NuGet quando uma tag `v*` é enviada.
