using System.Globalization;
using System.Text;

namespace Molde;

internal static class JsonPointer
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private const string FragmentCharacters = "-._~!$&'()*+,;=:@/?";

    public static string Append(string path, string token) =>
        path + "/" + token.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    public static string Append(string path, int index) =>
        Append(path, index.ToString(CultureInfo.InvariantCulture));

    public static string FromFragment(string fragment)
    {
        var bytes = new List<byte>(fragment.Length);
        for (int index = 0; index < fragment.Length; index++)
        {
            char character = fragment[index];
            if (character == '%' && index + 2 < fragment.Length &&
                byte.TryParse(fragment.AsSpan(index + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte decoded))
            {
                bytes.Add(decoded);
                index += 2;
            }
            else if (char.IsAsciiLetterOrDigit(character) || FragmentCharacters.Contains(character, StringComparison.Ordinal))
            {
                bytes.Add((byte)character);
            }
            else
            {
                throw new ArgumentException("The reference contains an invalid URI fragment.");
            }
        }

        return StrictUtf8.GetString([.. bytes]);
    }
}
