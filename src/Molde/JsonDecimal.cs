using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace Molde;

// A finite JSON decimal is sign × coefficient × 10^exponent. Keeping the exponent
// separate preserves exact values without expanding scientific notation.
internal readonly record struct JsonDecimal(int Sign, string Digits, BigInteger Exponent) : IComparable<JsonDecimal>
{
    public bool IsInteger => Sign == 0 || Exponent.Sign >= 0;

    public static JsonDecimal Parse(JsonElement value) => Parse(value.GetRawText());

    public static JsonDecimal FromCount(int count) => Parse(count.ToString(CultureInfo.InvariantCulture));

    private static JsonDecimal Parse(ReadOnlySpan<char> text)
    {
        bool negative = text[0] == '-';
        if (negative)
        {
            text = text[1..];
        }

        int exponentIndex = text.IndexOfAny('e', 'E');
        BigInteger exponent = exponentIndex < 0 ? BigInteger.Zero :
            BigInteger.Parse(text[(exponentIndex + 1)..], CultureInfo.InvariantCulture);
        ReadOnlySpan<char> mantissa = exponentIndex < 0 ? text : text[..exponentIndex];
        int point = mantissa.IndexOf('.');
        string coefficient = point < 0 ? mantissa.ToString() : string.Concat(mantissa[..point], mantissa[(point + 1)..]);
        if (point >= 0)
        {
            exponent -= mantissa.Length - point - 1;
        }

        ReadOnlySpan<char> significant = coefficient.AsSpan().TrimStart('0');
        if (significant.IsEmpty)
        {
            return new(0, "0", BigInteger.Zero);
        }

        ReadOnlySpan<char> digits = significant.TrimEnd('0');
        return new(negative ? -1 : 1, digits.ToString(), exponent + (significant.Length - digits.Length));
    }

    public int CompareTo(JsonDecimal other)
    {
        if (Sign != other.Sign || Sign == 0)
        {
            return Sign.CompareTo(other.Sign);
        }

        int magnitude = (Exponent + Digits.Length).CompareTo(other.Exponent + other.Digits.Length);
        // With equal magnitudes, compare the coefficients as if right-padded with zeros.
        // Their canonical form has no trailing zero, so an ordinal comparison suffices.
        return Sign * (magnitude != 0 ? magnitude : string.CompareOrdinal(Digits, other.Digits));
    }

    public bool IsMultipleOf(JsonDecimal divisor)
    {
        if (Sign == 0)
        {
            return true;
        }

        BigInteger shift = Exponent - divisor.Exponent;
        if (shift.Sign < 0)
        {
            // The normalized numerator lacks a trailing zero. It cannot be
            // divisible by a denominator containing an additional factor of ten.
            return false;
        }

        BigInteger denominator = BigInteger.Parse(divisor.Digits, CultureInfo.InvariantCulture);
        BigInteger numerator = BigInteger.Parse(Digits, CultureInfo.InvariantCulture);
        return (numerator % denominator * BigInteger.ModPow(10, shift, denominator) % denominator).IsZero;
    }
}
