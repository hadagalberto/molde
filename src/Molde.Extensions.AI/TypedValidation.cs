using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Molde.Extensions.AI;

internal static class TypedValidation
{
    public static (string? MemberPath, bool Declared) MapPath(JsonTypeInfo contract, JsonElement instance, string pointer)
    {
        string member = "";
        bool declared = true;
        foreach (string name in PointerTokens(pointer))
        {
            contract = DerivedContract(contract, instance);
            if (contract.Kind == JsonTypeInfoKind.Enumerable && int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
            {
                member += $"[{name}]";
                contract = contract.Options.GetTypeInfo(contract.ElementType!);
                instance = instance.ValueKind == JsonValueKind.Array && index < instance.GetArrayLength() ? instance[index] : default;
            }
            else if (contract.Kind == JsonTypeInfoKind.Dictionary)
            {
                declared = false;
                member += $"[\"{JsonEncodedText.Encode(name)}\"]";
                contract = contract.Options.GetTypeInfo(contract.ElementType!);
                instance = GetProperty(instance, name);
            }
            else if (contract.Properties.FirstOrDefault(property => property.Name == name) is { } property)
            {
                var clrName = MemberName(property);
                member = AppendMember(member, clrName ?? name);
                contract = contract.Options.GetTypeInfo(property.PropertyType);
                instance = GetProperty(instance, name);
            }
            else
            {
                return (null, false);
            }
        }
        return (member, declared);
    }

    public static JsonElement ResolvePointer(JsonElement instance, string pointer)
    {
        foreach (string name in PointerTokens(pointer))
        {
            instance = instance.ValueKind == JsonValueKind.Array &&
                int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index < instance.GetArrayLength()
                ? instance[index] : GetProperty(instance, name);
        }
        return instance;
    }

    private static IEnumerable<string> PointerTokens(string pointer) => pointer.Split('/').Skip(1)
        .Select(token => token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal));

    [RequiresUnreferencedCode("DataAnnotations validation uses reflection on response members.")]
    public static IReadOnlyList<MoldeChatError> Validate(object? value, JsonTypeInfo contract, JsonElement instance)
    {
        var errors = new List<MoldeChatError>();
        Visit(value, contract, instance, "", "", declared: true, 0, new(ReferenceEqualityComparer.Instance), errors);
        return errors.AsReadOnly();
    }

    [RequiresUnreferencedCode("DataAnnotations validation uses reflection on response members.")]
    private static void Visit(object? value, JsonTypeInfo contract, JsonElement instance, string pointer, string member,
        bool declared, int depth, HashSet<object> ancestors, List<MoldeChatError> errors)
    {
        if (value is null || !ancestors.Add(value))
        {
            return;
        }
        if (depth > 64)
        {
            errors.Add(new(pointer, "", "The deserialized object exceeded the validation depth limit.", member, null));
            ancestors.Remove(value);
            return;
        }
        contract = DerivedContract(contract, instance);
        switch (contract.Kind)
        {
            case JsonTypeInfoKind.None when value is IValidatableObject ||
                contract.Converter.GetType().Assembly != typeof(JsonSerializer).Assembly:
                // The converter owns the wire shape, but the resulting CLR
                // object still participates in DataAnnotations validation.
                ValidateObject(value, contract, pointer, member, declared, errors);
                break;
            case JsonTypeInfoKind.Object:
                ValidateObject(value, contract, pointer, member, declared, errors);
                foreach (var property in contract.Properties)
                {
                    if (property.Get is not { } get || property.IsExtensionData)
                    {
                        continue;
                    }
                    Visit(get(value), contract.Options.GetTypeInfo(property.PropertyType), GetProperty(instance, property.Name),
                        JsonPointer.Append(pointer, property.Name), AppendMember(member, MemberName(property) ?? property.Name),
                        declared, depth + 1, ancestors, errors);
                }
                break;
            case JsonTypeInfoKind.Enumerable when value is IEnumerable values:
                var element = contract.Options.GetTypeInfo(contract.ElementType!);
                int index = 0;
                foreach (object? item in values)
                {
                    JsonElement child = instance.ValueKind == JsonValueKind.Array && index < instance.GetArrayLength()
                        ? instance[index] : default;
                    Visit(item, element, child, JsonPointer.Append(pointer, index),
                        $"{member}[{index.ToString(CultureInfo.InvariantCulture)}]", declared, depth + 1, ancestors, errors);
                    index++;
                }
                break;
            case JsonTypeInfoKind.Dictionary when value is IEnumerable entries:
                var entryValue = contract.Options.GetTypeInfo(contract.ElementType!);
                foreach ((object key, object? item) in DictionaryEntries(entries))
                {
                    string name = Convert.ToString(key, CultureInfo.InvariantCulture) ?? "";
                    Visit(item, entryValue, GetProperty(instance, name), JsonPointer.Append(pointer, name),
                        $"{member}[\"{JsonEncodedText.Encode(name)}\"]", declared: false, depth + 1, ancestors, errors);
                }
                break;
        }
        ancestors.Remove(value);
    }

    [RequiresUnreferencedCode("DataAnnotations validation uses reflection on response members.")]
    private static void ValidateObject(object value, JsonTypeInfo contract, string pointer, string member, bool declared,
        List<MoldeChatError> errors)
    {
        var results = new List<ValidationResult>();
        var context = new ValidationContext(value) { DisplayName = contract.Type.Name };
        Validator.TryValidateObject(value, context, results, validateAllProperties: true);
        foreach (var result in results)
        {
            foreach (string? name in result.MemberNames.DefaultIfEmpty())
            {
                var property = contract.Properties.FirstOrDefault(property => MemberName(property) == name && name is not null);
                Add(result, name, property);
            }
        }

        // Validator covers public properties and the object itself. Fields and
        // constructor parameters can also participate in the serialization contract.
        foreach (var property in contract.Properties)
        {
            if (property.Get is not { } get)
            {
                continue;
            }
            string? name = MemberName(property);
            if (property.AttributeProvider is FieldInfo field)
            {
                ValidateAttributes(field, name, property, get);
            }
            if (property.AssociatedParameter?.AttributeProvider is { } parameter)
            {
                ValidateAttributes(parameter, name, property, get);
            }
        }

        void ValidateAttributes(ICustomAttributeProvider provider, string? name, JsonPropertyInfo property, Func<object, object?> get)
        {
            foreach (var attribute in provider.GetCustomAttributes(typeof(ValidationAttribute), inherit: true).Cast<ValidationAttribute>())
            {
                var fieldContext = new ValidationContext(value) { MemberName = name, DisplayName = name ?? property.Name };
                if (attribute.GetValidationResult(get(value), fieldContext) is { } result)
                {
                    Add(result, name, property);
                }
            }
        }

        void Add(ValidationResult result, string? name, JsonPropertyInfo? property)
        {
            string location = property is null ? pointer : JsonPointer.Append(pointer, property.Name);
            errors.Add(new(location, "", result.ErrorMessage ?? "DataAnnotations validation failed.",
                name is null ? member : AppendMember(member, name), declared ? location : null, "DataAnnotations"));
        }
    }

    [RequiresUnreferencedCode("Generic dictionary entries expose Key and Value through reflection.")]
    private static IEnumerable<(object Key, object? Value)> DictionaryEntries(IEnumerable entries)
    {
        PropertyInfo? keyProperty = null;
        PropertyInfo? valueProperty = null;
        foreach (object entry in entries)
        {
            if (entry is DictionaryEntry pair)
            {
                yield return (pair.Key, pair.Value);
            }
            else
            {
                keyProperty ??= entry.GetType().GetProperty("Key")!;
                valueProperty ??= entry.GetType().GetProperty("Value")!;
                yield return (keyProperty.GetValue(entry)!, valueProperty.GetValue(entry));
            }
        }
    }

    private static JsonTypeInfo DerivedContract(JsonTypeInfo contract, JsonElement instance)
    {
        if (Nullable.GetUnderlyingType(contract.Type) is { } underlying)
        {
            contract = contract.Options.GetTypeInfo(underlying);
        }
        if (contract.PolymorphismOptions is { } polymorphism &&
            GetProperty(instance, polymorphism.TypeDiscriminatorPropertyName) is { ValueKind: not JsonValueKind.Undefined } discriminator)
        {
            foreach (JsonDerivedType derived in polymorphism.DerivedTypes)
            {
                if (derived.TypeDiscriminator is string text && discriminator.ValueKind == JsonValueKind.String && discriminator.ValueEquals(text) ||
                    derived.TypeDiscriminator is int number && discriminator.ValueKind == JsonValueKind.Number &&
                    discriminator.TryGetInt32(out int actual) && actual == number)
                {
                    return contract.Options.GetTypeInfo(derived.DerivedType);
                }
            }
        }
        return contract;
    }

    private static JsonElement GetProperty(JsonElement instance, string name) =>
        instance.ValueKind == JsonValueKind.Object && instance.TryGetProperty(name, out var value) ? value : default;

    private static string? MemberName(JsonPropertyInfo property) =>
        (property.AttributeProvider as MemberInfo)?.Name ?? property.AssociatedParameter?.Name;

    private static string AppendMember(string member, string name) => member.Length == 0 ? name : $"{member}.{name}";
}
