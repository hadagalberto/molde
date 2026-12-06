using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;

namespace Molde;

internal static class SchemaAnnotations
{
    public static JsonNode Apply(JsonSchemaExporterContext context, JsonNode node)
    {
        JsonPropertyInfo? property = context.PropertyInfo;
        DescriptionAttribute? description = AttributeFrom<DescriptionAttribute>(property)
            ?? context.TypeInfo.Type.GetCustomAttribute<DescriptionAttribute>(inherit: true);
        RangeAttribute? range = AttributeFrom<RangeAttribute>(property);
        StringLengthAttribute? length = AttributeFrom<StringLengthAttribute>(property);
        MinLengthAttribute? min = AttributeFrom<MinLengthAttribute>(property);
        MaxLengthAttribute? max = AttributeFrom<MaxLengthAttribute>(property);
        RegularExpressionAttribute? pattern = AttributeFrom<RegularExpressionAttribute>(property);
        EmailAddressAttribute? email = AttributeFrom<EmailAddressAttribute>(property);
        UrlAttribute? url = AttributeFrom<UrlAttribute>(property);
        // The built-in char converter exports length bounds. Custom converters
        // can choose a different JSON representation without these bounds.
        bool builtInChar = (context.TypeInfo.Type == typeof(char) || context.TypeInfo.Type == typeof(char?)) &&
            node is JsonObject { } shape && shape["minLength"] is not null && shape["maxLength"] is not null;
        if (description is null && range is null && length is null && min is null &&
            max is null && pattern is null && email is null && url is null && !builtInChar)
        {
            return node;
        }

        JsonObject schema = AsObject(node);
        if (description is not null)
        {
            schema["description"] = description.Description;
        }
        if (range is not null)
        {
            schema[range.MinimumIsExclusive ? "exclusiveMinimum" : "minimum"] = RangeValue(range.Minimum, range, "minimum", property?.Name);
            schema[range.MaximumIsExclusive ? "exclusiveMaximum" : "maximum"] = RangeValue(range.Maximum, range, "maximum", property?.Name);
        }
        if (length is not null || min is not null || max is not null)
        {
            ApplyLength(context.TypeInfo, schema, length, min, max);
        }
        if (builtInChar)
        {
            schema["pattern"] = SchemaPattern.CharPattern;
        }
        if (pattern is not null)
        {
            SchemaPattern.ApplyRegularExpression(schema, pattern.Pattern);
        }
        if (email is not null || url is not null)
        {
            schema["format"] = email is not null ? "email" : "uri";
        }

        return schema;
    }

    public static JsonObject AsObject(JsonNode schema)
    {
        if (schema is JsonObject obj)
        {
            return obj;
        }

        return schema.GetValue<bool>() ? new JsonObject() : new JsonObject { ["not"] = new JsonObject() };
    }

    private static T? AttributeFrom<T>(JsonPropertyInfo? property) where T : Attribute =>
        Find<T>(property?.AttributeProvider) ?? Find<T>(property?.AssociatedParameter?.AttributeProvider);

    private static T? Find<T>(ICustomAttributeProvider? provider) where T : Attribute =>
        (T?)provider?.GetCustomAttributes(typeof(T), inherit: true).FirstOrDefault();

    private static void ApplyLength(JsonTypeInfo type, JsonObject schema, StringLengthAttribute? length,
        MinLengthAttribute? min, MaxLengthAttribute? max)
    {
        string unit = type.Kind switch
        {
            _ when type.Type == typeof(string) => "Length",
            JsonTypeInfoKind.Enumerable => "Items",
            JsonTypeInfoKind.Dictionary => "Properties",
            _ => throw new NotSupportedException($"Length annotations on '{type.Type}' have no equivalent schema keyword."),
        };
        int minValue = Math.Max(length?.MinimumLength ?? 0, min?.Length ?? 0);
        int maxValue = Math.Min(length?.MaximumLength ?? int.MaxValue, max is { Length: >= 0 } ? max.Length : int.MaxValue);
        if (length is { MinimumLength: < 0 } or { MaximumLength: < 0 } || min is { Length: < 0 } || max is { Length: < -1 or 0 })
        {
            throw new ArgumentException($"Invalid length annotation on '{type.Type}'.");
        }
        if (minValue > 0)
        {
            schema["min" + unit] = minValue;
        }
        if (maxValue < int.MaxValue || length is not null || max is { Length: >= 0 })
        {
            schema["max" + unit] = maxValue;
        }
    }

    private static JsonNode RangeValue(object limit, RangeAttribute attribute, string bound, string? member)
    {
        TypeCode type = Type.GetTypeCode(attribute.OperandType);
        if (attribute.OperandType.IsEnum || type is < TypeCode.SByte or > TypeCode.Decimal)
        {
            throw new NotSupportedException($"Range operands of type '{attribute.OperandType}' are not supported.");
        }

        CultureInfo culture = attribute.ParseLimitsInInvariantCulture ? CultureInfo.InvariantCulture : CultureInfo.CurrentCulture;
        IFormattable value;
        try
        {
            value = (IFormattable)Convert.ChangeType(limit, type, culture)!;
        }
        catch (Exception failure) when (failure is FormatException or OverflowException)
        {
            string location = member is null ? "" : $" Property '{member}'.";
            throw new ArgumentException($"Range {bound} must be a valid {attribute.OperandType} value.{location}", failure);
        }
        if (value is double doubleValue && !double.IsFinite(doubleValue) || value is float floatValue && !float.IsFinite(floatValue))
        {
            throw new ArgumentException("Range bounds must be finite JSON numbers.");
        }

        return JsonNode.Parse(value.ToString(null, CultureInfo.InvariantCulture))!;
    }
}
