using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Molde.Extensions.AI;

namespace Molde.Examples;

public static class ChatExample
{
    private static readonly JsonSerializerOptions Serializer = new(JsonSerializerOptions.Default)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
    };

    public static Task<MoldeChatResult<StockCount>> ReadAsync(IChatClient client, CancellationToken cancellationToken)
    {
        var contract = (JsonTypeInfo<StockCount>)Serializer.GetTypeInfo(typeof(StockCount));
        ChatMessage[] messages = [new(ChatRole.User, "Return the stock count for shelf A7.")];
        return client.GetResponseAsync(messages, contract,
            options: new MoldeChatOptions { MaxRepairAttempts = 1 }, cancellationToken: cancellationToken);
    }
}

public readonly record struct StockCount(int Units);
