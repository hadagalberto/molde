using Microsoft.CodeAnalysis;

namespace Molde.Generator;

internal sealed class ContractException(string message) : Exception(message);

internal static class ContractSymbols
{
    public const string Json = "System.Text.Json.Serialization.Json";

    public static bool IsAttribute(AttributeData attribute, string name) =>
        attribute.AttributeClass?.ToDisplayString() == name;

    public static AttributeData? Attribute(ISymbol? symbol, string name) =>
        symbol?.GetAttributes().FirstOrDefault(attribute => IsAttribute(attribute, name));

    public static T Option<T>(AttributeData? attribute, string name, T fallback) =>
        attribute?.NamedArguments.FirstOrDefault(pair => pair.Key == name).Value.Value is T value ? value : fallback;

    public static string Name(ITypeSymbol type) =>
        type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "", StringComparison.Ordinal);

    public static ContractException Unsupported(ISymbol symbol, string reason) =>
        new($"'{symbol.ToDisplayString()}': {reason}");
}
