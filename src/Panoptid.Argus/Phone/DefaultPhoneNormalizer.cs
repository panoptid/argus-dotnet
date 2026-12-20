using System;
using System.Collections.Generic;
using System.Text;

namespace Panoptid.Argus;

/// <summary>
/// The built-in <see cref="IPhoneNormalizer"/>. It needs no numbering metadata and understands what
/// people actually type:
/// <list type="bullet">
/// <item><description>
/// digits of Arabic, Persian, Devanagari, Bengali, Thai, Lao, Myanmar, Khmer and full-width
/// keyboards;
/// </description></item>
/// <item><description>
/// <c>+</c>, the <c>00</c> international prefix and the <c>(0)</c> trunk marker;
/// </description></item>
/// <item><description>
/// national formats, for a default country with a simple trunk prefix.
/// </description></item>
/// </list>
/// </summary>
/// <remarks>
/// Digits without <c>+</c> that match no national rule are read as an international number. For
/// complete numbering-plan validation implement <see cref="IPhoneNormalizer"/> on top of a phone
/// number library.
/// </remarks>
public sealed class DefaultPhoneNormalizer : IPhoneNormalizer
{
    /// <summary>The zero of each supported block of ten decimal digits.</summary>
    private static readonly char[] DigitBlocks =
    {
        '\u0660', // Arabic-Indic
        '\u06F0', // Extended Arabic-Indic (Persian, Urdu)
        '\u0966', // Devanagari
        '\u09E6', // Bengali
        '\u0E50', // Thai
        '\u0ED0', // Lao
        '\u1040', // Myanmar
        '\u17E0', // Khmer
        '\uFF10', // Full-width
    };

    /// <summary>
    /// Countries whose national format starts with a simple trunk prefix. The <c>8</c> rule is limited
    /// to RU and KZ and to exactly ten digits, because many international numbers written without
    /// <c>+</c> also start with 8 (Vietnam 84, Cambodia 855, China 86).
    /// </summary>
    private static readonly Dictionary<string, TrunkRule> TrunkRules = new(StringComparer.Ordinal)
    {
        ["RU"] = new("8", "7", 10),
        ["KZ"] = new("8", "7", 10),
        ["BY"] = new("80", "375", 9),

        // South-East and East Asia, Oceania.
        ["ID"] = new("0", "62"),
        ["MY"] = new("0", "60"),
        ["PH"] = new("0", "63"),
        ["TH"] = new("0", "66"),
        ["VN"] = new("0", "84"),
        ["KH"] = new("0", "855"),
        ["LA"] = new("0", "856"),
        ["MM"] = new("0", "95"),
        ["JP"] = new("0", "81"),
        ["KR"] = new("0", "82"),
        ["CN"] = new("0", "86"),
        ["TW"] = new("0", "886"),
        ["AU"] = new("0", "61"),
        ["NZ"] = new("0", "64"),

        // South Asia.
        ["BD"] = new("0", "880"),
        ["IN"] = new("0", "91"),
        ["PK"] = new("0", "92"),
        ["LK"] = new("0", "94"),
        ["NP"] = new("0", "977"),
        ["AF"] = new("0", "93"),

        // Middle East, Caucasus and Central Asia.
        ["IR"] = new("0", "98"),
        ["TR"] = new("0", "90"),
        ["IQ"] = new("0", "964"),
        ["SA"] = new("0", "966"),
        ["AE"] = new("0", "971"),
        ["IL"] = new("0", "972"),
        ["JO"] = new("0", "962"),
        ["AZ"] = new("0", "994"),
        ["GE"] = new("0", "995"),
        ["AM"] = new("0", "374"),
        ["KG"] = new("0", "996"),

        // Africa.
        ["EG"] = new("0", "20"),
        ["MA"] = new("0", "212"),
        ["DZ"] = new("0", "213"),
        ["ZA"] = new("0", "27"),
        ["NG"] = new("0", "234"),
        ["KE"] = new("0", "254"),
        ["TZ"] = new("0", "255"),
        ["UG"] = new("0", "256"),
        ["GH"] = new("0", "233"),
        ["ET"] = new("0", "251"),
        ["RW"] = new("0", "250"),

        // Europe.
        ["GB"] = new("0", "44"),
        ["DE"] = new("0", "49"),
        ["FR"] = new("0", "33"),
        ["NL"] = new("0", "31"),
        ["BE"] = new("0", "32"),
        ["AT"] = new("0", "43"),
        ["CH"] = new("0", "41"),
        ["SE"] = new("0", "46"),
        ["FI"] = new("0", "358"),
        ["IE"] = new("0", "353"),
        ["RO"] = new("0", "40"),
        ["BG"] = new("0", "359"),
        ["RS"] = new("0", "381"),
        ["HR"] = new("0", "385"),
        ["SI"] = new("0", "386"),
        ["SK"] = new("0", "421"),
        ["UA"] = new("0", "380"),
        ["MD"] = new("0", "373"),

        // Latin America.
        ["VE"] = new("0", "58"),
        ["PE"] = new("0", "51"),
    };

    /// <summary>The number of countries with a trunk rule, for a test that guards the table.</summary>
    internal static int TrunkRuleCount => TrunkRules.Count;

    /// <inheritdoc/>
    public string? Normalize(string phoneNumber, string? defaultCountryIso)
    {
        if (string.IsNullOrEmpty(phoneNumber))
        {
            return null;
        }
        var digits = Digits(phoneNumber);
        string candidate;
        if (digits.Length > 0 && digits[0] == '+')
        {
            candidate = digits;
        }
        else if (digits.StartsWith("00", StringComparison.Ordinal))
        {
            candidate = "+" + digits.Substring(2);
        }
        else
        {
            candidate = ApplyTrunkRule(digits, defaultCountryIso) ?? "+" + digits;
        }
        return PhoneNumbers.IsE164(candidate) ? candidate : null;
    }

    /// <summary>
    /// Returns the digits and plus signs of a number. In an international number the bracketed zero
    /// of "+44 (0) 20 ..." is a national trunk marker and left out.
    /// </summary>
    private static string Digits(string raw)
    {
        var international = IsInternational(raw);
        var digits = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            var c = AsciiDigit(raw[i]);
            if (c == '(' && international && TrunkMarkerLength(raw, i) is > 0 and var length)
            {
                i += length - 1;
            }
            else if (c == '+' || Ascii.IsDigit(c))
            {
                digits.Append(c);
            }
        }
        return digits.ToString();
    }

    /// <summary>Tells whether the first digits are "+" or "00".</summary>
    private static bool IsInternational(string raw)
    {
        for (var i = 0; i < raw.Length; i++)
        {
            var c = AsciiDigit(raw[i]);
            if (c == '+')
            {
                return true;
            }
            if (Ascii.IsDigit(c))
            {
                return c == '0' && i + 1 < raw.Length && AsciiDigit(raw[i + 1]) == '0';
            }
        }
        return false;
    }

    /// <summary>Returns the length of "( 0 )" at <paramref name="start"/>, or 0.</summary>
    private static int TrunkMarkerLength(string raw, int start)
    {
        var i = SkipSpace(raw, start + 1);
        if (i >= raw.Length || AsciiDigit(raw[i]) != '0')
        {
            return 0;
        }
        i = SkipSpace(raw, i + 1);
        return i < raw.Length && raw[i] == ')' ? i + 1 - start : 0;
    }

    private static int SkipSpace(string raw, int i)
    {
        while (i < raw.Length && raw[i] is ' ' or (>= '\t' and <= '\r'))
        {
            i++;
        }
        return i;
    }

    private static string? ApplyTrunkRule(string digits, string? countryIso)
    {
        if (PhoneNumbers.ParseCountryIso(countryIso) is not { } iso
            || !TrunkRules.TryGetValue(iso, out var rule)
            || !digits.StartsWith(rule.Trunk, StringComparison.Ordinal))
        {
            return null;
        }
        var national = digits.Substring(rule.Trunk.Length);
        return national.Length == 0 || (rule.Length > 0 && national.Length != rule.Length) ? null : "+" + rule.Code + national;
    }

    /// <summary>Maps a supported non-ASCII digit, or a full-width plus, to ASCII.</summary>
    private static char AsciiDigit(char c)
    {
        if (c < 0x80)
        {
            return c;
        }
        if (c == '\uFF0B')
        {
            return '+';
        }
        foreach (var zero in DigitBlocks)
        {
            if (c >= zero && c <= zero + 9)
            {
                return (char)('0' + c - zero);
            }
        }
        return c;
    }

    /// <summary>
    /// Rewrites a national number: the trunk prefix is replaced by the country calling code. A
    /// non-zero length is the exact number of digits that must follow the trunk prefix.
    /// </summary>
    private readonly struct TrunkRule
    {
        public TrunkRule(string trunk, string code, int length = 0)
        {
            Trunk = trunk;
            Code = code;
            Length = length;
        }

        public string Trunk { get; }

        public string Code { get; }

        public int Length { get; }
    }
}
