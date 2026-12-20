namespace Panoptid.Argus;

/// <summary>Operations on the ASCII range only, independent of culture and Unicode tables.</summary>
internal static class Ascii
{
    /// <summary>
    /// The characters trimmed from identifiers. The set is part of the hashing specification shared
    /// by all PanoptID SDKs: <see cref="string.Trim()"/> also removes form feeds and Unicode spaces,
    /// which would change hashes.
    /// </summary>
    private static readonly char[] Whitespace = { ' ', '\t', '\n', '\r', '\0', '\v' };

    public static string Trim(string value) => value.Trim(Whitespace);

    /// <summary>Lower-cases A-Z and leaves every other character alone.</summary>
    public static string ToLower(string value) => Shift(value, 'A', 'Z', 'a' - 'A');

    /// <summary>Upper-cases a-z and leaves every other character alone.</summary>
    public static string ToUpper(string value) => Shift(value, 'a', 'z', 'A' - 'a');

    public static bool IsDigit(char c) => c is >= '0' and <= '9';

    public static bool IsLowerHex(char c) => c is (>= '0' and <= '9') or (>= 'a' and <= 'f');

    private static string Shift(string value, char first, char last, int offset)
    {
        char[]? shifted = null;
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] >= first && value[i] <= last)
            {
                shifted ??= value.ToCharArray();
                shifted[i] = (char)(value[i] + offset);
            }
        }
        return shifted is null ? value : new string(shifted);
    }
}
