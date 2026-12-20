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
/// <para>
/// Digits without <c>+</c> or <c>00</c> are read according to the default country, when there is one:
/// with its trunk prefix; with its own calling code; or, where national numbers have a fixed length
/// (the North American Numbering Plan, Russia, Kazakhstan, India, Spain and ~25 others), as a
/// national number without a trunk prefix. Anything else is refused rather than read with the
/// calling code of another country: <c>(202) 555-0100</c> in the United States is
/// <c>+12025550100</c>, never Egypt's <c>+20</c>.
/// </para>
/// <para>
/// Without a default country such digits are read as an international number. For complete
/// numbering-plan validation implement <see cref="IPhoneNormalizer"/> on top of a phone number library,
/// or pass the exact E.164 number that you hand to your SMS gateway.
/// </para>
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

    /// <summary>
    /// The calling codes of every country in the prefix tables. A country may have more than one
    /// (Saint Helena), and countries may share one (+1, +7, +44).
    /// </summary>
    private static readonly Dictionary<string, string[]> CallingCodes = BuildCallingCodes();

    /// <summary>
    /// Exact national significant number length for calling codes whose national numbers, mobile and
    /// fixed alike, all have the same length. Other calling codes accept any length allowed by E.164.
    /// </summary>
    private static readonly Dictionary<string, int> NationalLengths = new(StringComparer.Ordinal)
    {
        ["1"] = 10,
        ["7"] = 10,
        ["27"] = 9,
        ["30"] = 10,
        ["31"] = 9,
        ["33"] = 9,
        ["34"] = 9,
        ["40"] = 9,
        ["41"] = 9,
        ["45"] = 8,
        ["47"] = 8,
        ["48"] = 9,
        ["52"] = 10,
        ["56"] = 9,
        ["57"] = 10,
        ["58"] = 10,
        ["61"] = 9,
        ["65"] = 8,
        ["90"] = 10,
        ["91"] = 10,
        ["98"] = 10,
        ["351"] = 9,
        ["375"] = 9,
        ["380"] = 9,
        ["420"] = 9,
        ["421"] = 9,
        ["852"] = 8,
        ["994"] = 9,
        ["995"] = 9,
    };

    /// <summary>The number of countries with a trunk rule, for a test that guards the table.</summary>
    internal static int TrunkRuleCount => TrunkRules.Count;

    /// <summary>The calling codes of a country, for tests.</summary>
    internal static IReadOnlyList<string> CallingCodesOf(string iso) =>
        CallingCodes.TryGetValue(iso, out var codes) ? codes : Array.Empty<string>();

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
        else if (PhoneNumbers.ParseCountryIso(defaultCountryIso) is { } iso && CallingCodes.TryGetValue(iso, out var codes))
        {
            if (ReadNational(digits, iso, codes) is not { } national)
            {
                return null;
            }
            candidate = national;
        }
        else
        {
            candidate = "+" + digits;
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

    /// <summary>
    /// Reads digits without an international prefix as a number of <paramref name="iso"/>, and never as
    /// one of another country.
    /// </summary>
    /// <returns><c>+</c> and digits, or <see langword="null"/> when the digits do not fit the country.</returns>
    private static string? ReadNational(string digits, string iso, string[] codes)
    {
        if (TrunkRules.TryGetValue(iso, out var rule)
            && digits.StartsWith(rule.Trunk, StringComparison.Ordinal))
        {
            var afterTrunk = digits.Substring(rule.Trunk.Length);
            if (afterTrunk.Length > 0 && (rule.Length == 0 || afterTrunk.Length == rule.Length))
            {
                return "+" + rule.Code + afterTrunk;
            }
        }

        foreach (var code in codes)
        {
            var hasLength = NationalLengths.TryGetValue(code, out var length);
            // Already international, without the "+".
            if (digits.StartsWith(code, StringComparison.Ordinal)
                && (!hasLength || IsNationalNumber(code, digits.Substring(code.Length), length)))
            {
                return "+" + digits;
            }
        }
        // A national number without its trunk prefix, for a country whose numbers all have the same
        // length.
        foreach (var code in codes)
        {
            if (NationalLengths.TryGetValue(code, out var length)
                && IsNationalNumber(code, digits, length))
            {
                return "+" + code + digits;
            }
        }
        return null;
    }

    /// <summary>Checks the length of a national significant number, and the shape of a North American one.</summary>
    private static bool IsNationalNumber(string code, string national, int length) =>
        national.Length == length
        && national[0] != '0'
        && (code != "1" || (national[0] is >= '2' and <= '9' && national[3] is >= '2' and <= '9'));

    private static Dictionary<string, string[]> BuildCallingCodes()
    {
        var codes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        void Add(string iso, string code)
        {
            if (!codes.TryGetValue(iso, out var list))
            {
                codes[iso] = list = new List<string>();
            }
            if (!list.Contains(code))
            {
                list.Add(code);
            }
        }

        foreach (var pair in PhoneCountryTables.TwoDigit)
        {
            // +7 is one calling code, split between two countries.
            Add(pair.Value, pair.Key[0] == '7' ? "7" : pair.Key);
        }
        foreach (var pair in PhoneCountryTables.ThreeDigit)
        {
            Add(pair.Value, pair.Key);
        }
        Add("US", "1");
        foreach (var iso in PhoneCountryTables.NanpOutsideUs.Values)
        {
            Add(iso, "1");
        }
        foreach (var iso in PhoneCountryTables.CrownDependency.Values)
        {
            Add(iso, "44");
        }
        var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var pair in codes)
        {
            pair.Value.Sort(StringComparer.Ordinal);
            result[pair.Key] = pair.Value.ToArray();
        }
        return result;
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
