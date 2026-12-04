using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Molde.Generator;

internal static class ContractAnnotations
{
    private const string Data = "System.ComponentModel.DataAnnotations.";

    public static void Apply(JsonObject schema, ITypeSymbol type, ISymbol member, ISymbol? parameter, CancellationToken cancellation)
    {
        ApplyDescription(schema, member, parameter, cancellation);
        ApplyLength(schema, type, member, Find("StringLength"), Find("MinLength"), Find("MaxLength"));
        if (Find("Range") is { } range)
        {
            ApplyRange(schema, member, range);
        }
        if (Find("RegularExpression")?.ConstructorArguments is [{ Value: string pattern }])
        {
            try
            {
                schema["pattern"] = SchemaPattern.FromRegularExpression(pattern);
            }
            catch (ArgumentException)
            {
                throw ContractSymbols.Unsupported(member, "The regular expression cannot be translated into the supported schema pattern syntax.");
            }
        }
        if (Find("EmailAddress") is not null || Find("Url") is not null)
        {
            schema["format"] = Find("EmailAddress") is not null ? "email" : "uri";
        }

        AttributeData? Find(string name) => Attribute(member, parameter, Data + name + "Attribute");
    }

    public static void ApplyDescription(JsonObject schema, ISymbol symbol, ISymbol? parameter, CancellationToken cancellation)
    {
        string? description = Attribute(symbol, parameter, "System.ComponentModel.DescriptionAttribute")
            ?.ConstructorArguments[0].Value as string;
        description ??= Summary(symbol, cancellation);
        if (!string.IsNullOrWhiteSpace(description))
        {
            schema["description"] = description;
        }
    }

    private static AttributeData? Attribute(ISymbol member, ISymbol? parameter, string name) =>
        ContractSymbols.Attribute(member, name) ?? ContractSymbols.Attribute(parameter, name);

    private static string? Summary(ISymbol symbol, CancellationToken cancellation)
    {
        string? xml = symbol.GetDocumentationCommentXml(CultureInfo.InvariantCulture, expandIncludes: false, cancellation);
        if (string.IsNullOrWhiteSpace(xml))
        {
            // Command-line builds can suppress documentation trivia when /doc is absent.
            // Parse only the declaration's leading comments in that case.
            foreach (var reference in symbol.DeclaringSyntaxReferences)
            {
                SyntaxTriviaList leading = reference.GetSyntax(cancellation).GetLeadingTrivia();
                foreach (var trivia in SyntaxFactory.ParseLeadingTrivia(leading.ToFullString()))
                {
                    if (trivia.GetStructure() is DocumentationCommentTriviaSyntax comment &&
                        comment.Content.OfType<XmlElementSyntax>().FirstOrDefault(element =>
                            element.StartTag.Name.LocalName.ValueText == "summary") is { } summary)
                    {
                        return Normalize(string.Concat(summary.DescendantTokens().Where(token =>
                            token.IsKind(SyntaxKind.XmlTextLiteralToken) ||
                            token.IsKind(SyntaxKind.XmlTextLiteralNewLineToken) ||
                            token.IsKind(SyntaxKind.XmlEntityLiteralToken)).Select(token => token.ValueText)));
                    }
                }
            }
            return null;
        }
        try
        {
            XElement? summary = XElement.Parse(xml).Element("summary");
            return summary is null ? null : Normalize(summary.Value);
        }
        catch (XmlException)
        {
            // Malformed comments are diagnosed by the C# compiler when documentation is enabled.
            return null;
        }
    }

    private static string Normalize(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static void ApplyLength(JsonObject schema, ITypeSymbol type, ISymbol member, AttributeData? length,
        AttributeData? minimum, AttributeData? maximum)
    {
        if (length is null && minimum is null && maximum is null)
        {
            return;
        }
        string? unit = (schema["type"] is JsonArray types ? types[0] : schema["type"])?.GetValue<string>() switch
        {
            "string" when type.SpecialType == SpecialType.System_String => "Length",
            "array" => "Items",
            "object" => "Properties",
            _ => null,
        };
        if (unit is null || length is not null && unit != "Length")
        {
            throw ContractSymbols.Unsupported(member, "Length annotations require a supported string, collection or dictionary.");
        }

        int lengthMin = ContractSymbols.Option(length, "MinimumLength", 0);
        int lengthMax = Length(length, int.MaxValue);
        int min = Length(minimum, 0);
        int max = Length(maximum, -1);
        if (lengthMin < 0 || lengthMax < 0 || min < 0 || max is < -1 or 0)
        {
            throw ContractSymbols.Unsupported(member, "Invalid length bounds.");
        }
        int lower = Math.Max(lengthMin, min);
        int upper = Math.Min(lengthMax, max == -1 ? int.MaxValue : max);
        if (lower > 0)
        {
            schema["min" + unit] = lower;
        }
        if (length is not null || max >= 0)
        {
            schema["max" + unit] = upper;
        }
    }

    private static int Length(AttributeData? attribute, int fallback) =>
        attribute?.ConstructorArguments is [{ Value: int count }] ? count : fallback;

    private static void ApplyRange(JsonObject schema, ISymbol member, AttributeData range)
    {
        var arguments = range.ConstructorArguments;
        SpecialType operand = arguments[0].Value is ITypeSymbol type ? type.SpecialType : arguments[0].Type!.SpecialType;
        int boundIndex = arguments.Length - 2;
        schema[ContractSymbols.Option(range, "MinimumIsExclusive", false) ? "exclusiveMinimum" : "minimum"] = Bound(boundIndex);
        schema[ContractSymbols.Option(range, "MaximumIsExclusive", false) ? "exclusiveMaximum" : "maximum"] = Bound(boundIndex + 1);

        JsonNode Bound(int index)
        {
            var culture = CultureInfo.InvariantCulture;
            object? raw = arguments[index].Value;
            try
            {
                JsonNode? parsed = operand switch
                {
                    SpecialType.System_SByte => JsonValue.Create(Convert.ToSByte(raw, culture)),
                    SpecialType.System_Byte => JsonValue.Create(Convert.ToByte(raw, culture)),
                    SpecialType.System_Int16 => JsonValue.Create(Convert.ToInt16(raw, culture)),
                    SpecialType.System_UInt16 => JsonValue.Create(Convert.ToUInt16(raw, culture)),
                    SpecialType.System_Int32 => JsonValue.Create(Convert.ToInt32(raw, culture)),
                    SpecialType.System_UInt32 => JsonValue.Create(Convert.ToUInt32(raw, culture)),
                    SpecialType.System_Int64 => JsonValue.Create(Convert.ToInt64(raw, culture)),
                    SpecialType.System_UInt64 => JsonValue.Create(Convert.ToUInt64(raw, culture)),
                    SpecialType.System_Decimal => JsonValue.Create(Convert.ToDecimal(raw, culture)),
                    SpecialType.System_Single => JsonValue.Create(Convert.ToSingle(raw, culture)),
                    SpecialType.System_Double => JsonValue.Create(Convert.ToDouble(raw, culture)),
                    _ => null,
                };
                if (parsed is not null && raw is not null)
                {
                    // Serializing now rejects non-finite floating-point values at this member.
                    return JsonNode.Parse(parsed.ToJsonString())!;
                }
            }
            catch (Exception error) when (error is FormatException or OverflowException or ArgumentException or JsonException)
            {
                throw ContractSymbols.Unsupported(member, "Range bounds must be finite numbers written using the invariant culture.");
            }
            throw ContractSymbols.Unsupported(member, "Unsupported range operand type.");
        }
    }
}
