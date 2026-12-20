using System;

namespace Panoptid.Argus;

/// <summary>Helpers for phone numbers in strict E.164 form.</summary>
public static class PhoneNumbers
{
    private const int MinPrefixDigits = 2;

    /// <summary>
    /// A hard privacy limit: Argus rejects a <c>phone_prefix</c> of eight or more digits as personal
    /// data (422 <c>pii_rejected</c>).
    /// </summary>
    private const int MaxPrefixDigits = 7;

    /// <summary>
    /// The trailing digits that are never sent, however short the number: a seven-digit number gives a
    /// prefix of three digits at most.
    /// </summary>
    private const int MinHiddenDigits = 4;

    /// <summary>
    /// Tells whether a text is a strict E.164 number: <c>+</c>, a digit from 1 to 9 and 6 to 14 more
    /// digits.
    /// </summary>
    /// <param name="value">The text.</param>
    /// <returns><see langword="true"/> for a strict E.164 number.</returns>
    public static bool IsE164(string? value)
    {
        if (value is null || value.Length is < 8 or > 16 || value[0] != '+' || value[1] == '0')
        {
            return false;
        }
        for (var i = 1; i < value.Length; i++)
        {
            if (!Ascii.IsDigit(value[i]))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Returns <c>+</c> and the first digits of a phone number, the only part of it that is ever sent
    /// to Argus in clear. At least the last four digits are always left out, so a short number gives a
    /// shorter prefix than <paramref name="digits"/> asks for.
    /// </summary>
    /// <param name="e164">The phone number in strict E.164 form.</param>
    /// <param name="digits">
    /// How many digits, clamped to 2 to 7, the range Argus accepts, and to the length of the number less
    /// four.
    /// </param>
    /// <returns>
    /// The prefix, or <see langword="null"/> when the number is not strict E.164 or fewer than two digits
    /// would remain.
    /// </returns>
    public static string? GetSafePrefix(string? e164, int digits)
    {
        if (!IsE164(e164))
        {
            return null;
        }
        var count = Math.Min(ClampPrefixDigits(digits), e164!.Length - 1 - MinHiddenDigits);
        return count < MinPrefixDigits ? null : e164.Substring(0, 1 + count);
    }

    /// <summary>
    /// Derives the country from a phone prefix or a whole number, the same way as the Argus server:
    /// <c>+62812</c> gives <c>ID</c>, <c>+77086</c> gives <c>KZ</c> and <c>+18095</c> gives <c>DO</c>.
    /// </summary>
    /// <param name="phonePrefix"><c>+</c> and digits.</param>
    /// <returns>
    /// The ISO 3166-1 alpha-2 code, or <see langword="null"/> when the prefix is not valid, not known
    /// or too short to tell the countries of a shared zone such as +1 apart.
    /// </returns>
    public static string? GetCountryIso(string? phonePrefix)
    {
        var s = phonePrefix?.Trim();
        if (s is null || s.Length < 3 || s[0] != '+')
        {
            return null;
        }
        for (var i = 1; i < s.Length; i++)
        {
            if (!Ascii.IsDigit(s[i]))
            {
                return null;
            }
        }

        string? iso;
        if (s[1] == '1')
        {
            if (s.Length < 5)
            {
                return null;
            }
            if (PhoneCountryTables.NanpOutsideUs.TryGetValue(s.Substring(1, 4), out iso))
            {
                return iso;
            }
            return s[2] >= '2' ? "US" : null;
        }
        if (s.Length >= 7 && PhoneCountryTables.CrownDependency.TryGetValue(s.Substring(1, 6), out iso))
        {
            return iso;
        }
        if (PhoneCountryTables.TwoDigit.TryGetValue(s.Substring(1, 2), out iso))
        {
            return iso;
        }
        return s.Length >= 4 && PhoneCountryTables.ThreeDigit.TryGetValue(s.Substring(1, 3), out iso) ? iso : null;
    }

    internal static int ClampPrefixDigits(int digits) => Math.Min(Math.Max(digits, MinPrefixDigits), MaxPrefixDigits);

    /// <summary>Returns an ISO 3166-1 alpha-2 code in upper case, or null when it is not one.</summary>
    internal static string? ParseCountryIso(string? raw)
    {
        if (raw is null)
        {
            return null;
        }
        var iso = Ascii.ToUpper(raw.Trim());
        return iso.Length == 2 && iso[0] is >= 'A' and <= 'Z' && iso[1] is >= 'A' and <= 'Z' ? iso : null;
    }
}
