using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Panoptid.Argus;

/// <summary>
/// Makes third-party text, such as transport errors and problem titles, safe to log: secrets, bearer
/// tokens and anything that could be a phone number are masked, ANSI escape sequences, control
/// characters and Unicode format characters are stripped, and the length is bounded.
/// </summary>
internal sealed class Redactor
{
    internal const int MaxLength = 256;

    private const int MaxExceptionDepth = 32;

    private static readonly Regex Bearer = new(@"bearer\s+\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Argus API keys (<c>arg_...</c>) even when they differ from the configured key.</summary>
    private static readonly Regex ArgusKey = new(@"arg_[A-Za-z0-9_-]{8,}", RegexOptions.CultureInvariant);

    /// <summary>
    /// ANSI/VT escape sequences: 7-bit/8-bit CSI, OSC, DCS/SOS/PM/APC, and 2-byte Fe escapes.
    /// </summary>
    private static readonly Regex AnsiEscape = new(
        @"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[PX^_][^\x1B]*\x1B\\|[@-Z\\-_])"
        + @"|\x9B[0-?]*[ -/]*[@-~]"
        + @"|\x9D[^\x07\x1B\x9C\x9D]*(?:\x07|\x1B\\|\x9C)",
        RegexOptions.CultureInvariant);

    private readonly string[] _secrets;
    private readonly string[] _ignoreCaseTokens;

    /// <summary>Creates a redactor.</summary>
    /// <param name="secrets">The secrets to mask. Empty ones are ignored.</param>
    public Redactor(params string?[] secrets)
        : this(NormalizeTokens(secrets), Array.Empty<string>())
    {
    }

    private Redactor(string[] secrets, string[] ignoreCaseTokens)
    {
        _secrets = secrets;
        _ignoreCaseTokens = ignoreCaseTokens;
    }

    /// <summary>
    /// Returns a redactor that also masks <paramref name="tokens"/> case-insensitively, for example
    /// an end-user IP address and its percent-encoded form for one call.
    /// </summary>
    public Redactor WithIgnoreCase(params string?[] tokens)
    {
        var extra = NormalizeTokens(tokens);
        if (extra.Length == 0)
        {
            return this;
        }
        var combined = _ignoreCaseTokens.Length == 0
            ? extra
            : _ignoreCaseTokens.Concat(extra).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(s => s.Length).ToArray();
        return new Redactor(_secrets, combined);
    }

    /// <summary>
    /// Strips ANSI/CSI/OSC escape sequences, non-whitespace control characters, and Unicode format
    /// characters (<see cref="UnicodeCategory.Format"/>, including Bidi overrides). Whitespace control
    /// characters such as CR, LF and TAB are replaced with spaces.
    /// </summary>
    public static string Sanitize(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }
        text = AnsiEscape.Replace(text, string.Empty);
        StringBuilder? builder = null;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsSurrogatePair(text, i))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(text, i) == UnicodeCategory.Format)
                {
                    builder ??= StartBuilder(text, i);
                }
                else
                {
                    builder?.Append(text[i]).Append(text[i + 1]);
                }
                i++;
                continue;
            }
            var c = text[i];
            if (IsWhitespaceControl(c))
            {
                builder ??= StartBuilder(text, i);
                builder.Append(' ');
            }
            else if (char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
            {
                builder ??= StartBuilder(text, i);
            }
            else
            {
                builder?.Append(c);
            }
        }
        return builder is null ? text : builder.ToString();
    }

    /// <summary>Sanitizes <paramref name="text"/> and bounds its length.</summary>
    public static string Sanitize(string text, int maxLength) => Truncate(Sanitize(text), maxLength);

    public string Redact(string text) => Redact(text, MaxLength);

    public string Redact(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }
        text = MaskSecrets(text);
        // Strip terminal escapes, control characters, and Unicode format characters so a number or
        // secret broken by a tab, line feed, ANSI escape, or Bidi override is still caught.
        text = Sanitize(text);
        text = MaskSecrets(text);
        return Truncate(text, maxLength);
    }

    /// <summary>
    /// Returns <paramref name="exception"/> when everything it would print is harmless, otherwise
    /// <see langword="null"/>. Loggers print inner exceptions, and custom HTTP handlers are free to
    /// quote the request in theirs.
    /// </summary>
    public Exception? Vet(Exception exception)
    {
        var visited = new HashSet<Exception>(ReferenceComparer.Instance);
        if (!IsSafeExceptionTree(exception, visited, new HashSet<Exception>(ReferenceComparer.Instance)))
        {
            return null;
        }
        var printed = exception.ToString();
        if (HasUnsafeTerminalCharacters(printed))
        {
            return null;
        }
        var sanitized = Sanitize(printed);
        return string.Equals(MaskSecrets(printed), printed, StringComparison.Ordinal)
            && string.Equals(MaskSecrets(sanitized), sanitized, StringComparison.Ordinal)
            ? exception
            : null;
    }

    private bool IsSafeExceptionTree(Exception exception, HashSet<Exception> visited, HashSet<Exception> ancestors)
    {
        // Printing a cycle would overflow the stack, so it is not safe; a shared inner exception is.
        if (ancestors.Count > MaxExceptionDepth || ancestors.Contains(exception))
        {
            return false;
        }
        if (!visited.Add(exception))
        {
            return true;
        }
        var message = exception.Message;
        if (HasUnsafeTerminalCharacters(message))
        {
            return false;
        }
        var sanitized = Sanitize(message);
        if (!string.Equals(MaskSecrets(message), message, StringComparison.Ordinal)
            || !string.Equals(MaskSecrets(sanitized), sanitized, StringComparison.Ordinal))
        {
            return false;
        }
        ancestors.Add(exception);
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                if (inner is not null && !IsSafeExceptionTree(inner, visited, ancestors))
                {
                    return false;
                }
            }
        }
        if (exception.InnerException is { } direct && !IsSafeExceptionTree(direct, visited, ancestors))
        {
            return false;
        }
        ancestors.Remove(exception);
        return true;
    }

    private string MaskSecrets(string text)
    {
        foreach (var secret in _secrets)
        {
            text = text.Replace(secret, ArgusSdk.Redacted);
        }
        foreach (var token in _ignoreCaseTokens)
        {
            text = ReplaceIgnoreCase(text, token, ArgusSdk.Redacted);
        }
        text = Bearer.Replace(text, "Bearer " + ArgusSdk.Redacted);
        text = ArgusKey.Replace(text, ArgusSdk.Redacted);
        return RedactPhoneLike(text);
    }

    /// <summary>
    /// Masks phone-like digit runs in a single linear-time pass while keeping structured tokens intact:
    /// <list type="bullet">
    /// <item><description>
    /// keep-first: UUIDs (<c>8-4-4-4-12</c> hex), versioned entity hashes (<c>v&lt;N&gt;:&lt;64-hex&gt;</c>),
    /// and valid ISO 8601 dates/timestamps (month <c>01</c>–<c>12</c>, day <c>01</c>–<c>31</c>, optional
    /// time with up to 9 fractional digits and timezone);
    /// </description></item>
    /// <item><description>
    /// mask: <c>+</c> (with optional <c>(</c>) and at least seven digits separated by spaces, dashes,
    /// dots or parentheses; any uninterrupted run of at least eight digits; or at least eight digits
    /// separated by spaces, dashes or parentheses (leaving dots alone for IP addresses and versions).
    /// </description></item>
    /// </list>
    /// </summary>
    internal static string RedactPhoneLike(string text)
    {
        StringBuilder? builder = null;
        var lastWrite = 0;

        void EmitRedacted(int start, int end)
        {
            builder ??= new StringBuilder(text.Length);
            builder.Append(text, lastWrite, start - lastWrite);
            builder.Append(ArgusSdk.Redacted);
            lastWrite = end;
        }

        for (var i = 0; i < text.Length;)
        {
            var c = text[i];

            // Keep-first structured tokens when starting on a non-alphanumeric boundary
            // (including '_' so ruleset_2026-12-11.1 and decision_<uuid> stay intact).
            if (i == 0 || !IsAsciiAlnum(text[i - 1]))
            {
                if (c == 'v')
                {
                    var end = MatchEntityHash(text, i);
                    if (end > 0)
                    {
                        i = end;
                        continue;
                    }
                }
                if (IsHex(c))
                {
                    var end = MatchUuid(text, i);
                    if (end > 0)
                    {
                        i = end;
                        continue;
                    }
                }
                if (IsAsciiDigit(c))
                {
                    var end = MatchIsoDateTime(text, i);
                    if (end > 0)
                    {
                        i = end;
                        continue;
                    }
                }
            }

            // Branch 1: '+' (optionally followed by '(') and at least 7 digits (dots allowed).
            if (c == '+')
            {
                var digitIndex = i + 1 < text.Length && text[i + 1] == '(' ? i + 2 : i + 1;
                if (digitIndex < text.Length && IsAsciiDigit(text[digitIndex]))
                {
                    var wrappedKeep = digitIndex == i + 2
                        && (MatchUuid(text, digitIndex) > 0 || MatchIsoDateTime(text, digitIndex) > 0);
                    if (!wrappedKeep)
                    {
                        var (end, digits) = ScanPhoneRun(text, digitIndex + 1, allowDots: true);
                        if (1 + digits >= 7)
                        {
                            EmitRedacted(i, end);
                            i = end;
                            continue;
                        }
                    }
                }
                i++;
                continue;
            }

            // Branch 3 starting with '(': e.g. "(202) 555-0100".
            if (c == '(')
            {
                if (i + 1 < text.Length && IsAsciiDigit(text[i + 1]))
                {
                    // Preserve '(' wrapping a UUID or valid ISO date/timestamp, e.g. "(2026-12-11.1)".
                    if (MatchUuid(text, i + 1) > 0 || MatchIsoDateTime(text, i + 1) > 0)
                    {
                        i++;
                        continue;
                    }
                    if (!HasForbiddenPhoneLeft(text, i))
                    {
                        var (end, digits) = ScanPhoneRun(text, i + 2, allowDots: false);
                        if (1 + digits >= 8)
                        {
                            EmitRedacted(i, end);
                            i = end;
                            continue;
                        }
                    }
                }
                i++;
                continue;
            }

            // Branch 2 ([0-9]{8,}) and Branch 3 (formatted >=8 digits).
            if (IsAsciiDigit(c))
            {
                if (HasForbiddenPhoneLeft(text, i))
                {
                    var j = i + 1;
                    while (j < text.Length && IsAsciiDigit(text[j]))
                    {
                        j++;
                    }
                    if (j - i >= 8)
                    {
                        EmitRedacted(i, j);
                    }
                    i = j;
                    continue;
                }
                var (end, digits) = ScanPhoneRun(text, i + 1, allowDots: false);
                if (1 + digits >= 8)
                {
                    EmitRedacted(i, end);
                    i = end;
                    continue;
                }
                // Fewer than 8 digits in this formatted run; skip contiguous leading digits
                // (each has a digit on its left and cannot start a longer run).
                var next = i + 1;
                while (next < text.Length && IsAsciiDigit(text[next]))
                {
                    next++;
                }
                i = next;
                continue;
            }

            i++;
        }

        if (builder is null)
        {
            return text;
        }
        builder.Append(text, lastWrite, text.Length - lastWrite);
        return builder.ToString();
    }

    private static (int End, int Digits) ScanPhoneRun(string text, int pos, bool allowDots)
    {
        var end = pos;
        var digits = 0;
        while (true)
        {
            var next = end;
            for (var sep = 0; sep < 3 && next < text.Length; sep++)
            {
                if (!IsPhoneSeparator(text[next], allowDots))
                {
                    break;
                }
                next++;
            }
            if (next >= text.Length || !IsAsciiDigit(text[next]))
            {
                return (end, digits);
            }
            end = next + 1;
            digits++;
        }
    }

    private static int MatchUuid(string text, int start)
    {
        const int uuidLength = 36;
        if (start + uuidLength > text.Length)
        {
            return 0;
        }
        if (text[start + 8] != '-'
            || text[start + 13] != '-'
            || text[start + 18] != '-'
            || text[start + 23] != '-')
        {
            return 0;
        }
        for (var k = 0; k < uuidLength; k++)
        {
            if (k is 8 or 13 or 18 or 23)
            {
                continue;
            }
            if (!IsHex(text[start + k]))
            {
                return 0;
            }
        }
        var end = start + uuidLength;
        return end < text.Length && IsAsciiAlnum(text[end]) ? 0 : end;
    }

    private static int MatchEntityHash(string text, int start)
    {
        // v[1-9][0-9]*:[0-9a-f]{64}
        if (start + 67 > text.Length || text[start] != 'v' || text[start + 1] is < '1' or > '9')
        {
            return 0;
        }
        var colon = start + 2;
        while (colon < text.Length && IsAsciiDigit(text[colon]))
        {
            colon++;
        }
        if (colon >= text.Length || text[colon] != ':' || colon + 1 + 64 > text.Length)
        {
            return 0;
        }
        for (var k = colon + 1; k < colon + 1 + 64; k++)
        {
            var c = text[k];
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return 0;
            }
        }
        var end = colon + 1 + 64;
        return end < text.Length && IsAsciiAlnum(text[end]) ? 0 : end;
    }

    private static int MatchIsoDateTime(string text, int start)
    {
        if (start + 10 > text.Length
            || !IsAsciiDigit(text[start]) || !IsAsciiDigit(text[start + 1])
            || !IsAsciiDigit(text[start + 2]) || !IsAsciiDigit(text[start + 3])
            || text[start + 4] != '-'
            || !IsTwoDigitRange(text, start + 5, 1, 12)
            || text[start + 7] != '-'
            || !IsTwoDigitRange(text, start + 8, 1, 31))
        {
            return 0;
        }
        var dateEnd = start + 10;
        if (dateEnd < text.Length && IsAsciiDigit(text[dateEnd]))
        {
            return 0;
        }
        // Optional time component: [Tt ]HH:MM(:SS(.frac{1,9})?)?(Z|z|[+-]HH:?MM)?
        if (dateEnd + 6 <= text.Length
            && text[dateEnd] is 'T' or 't' or ' '
            && IsTwoDigitRange(text, dateEnd + 1, 0, 23)
            && text[dateEnd + 3] == ':'
            && IsTwoDigitRange(text, dateEnd + 4, 0, 59))
        {
            var timeEnd = dateEnd + 6;
            if (timeEnd + 3 <= text.Length
                && text[timeEnd] == ':'
                && IsTwoDigitRange(text, timeEnd + 1, 0, 60))
            {
                timeEnd += 3;
                if (timeEnd + 2 <= text.Length && text[timeEnd] == '.' && IsAsciiDigit(text[timeEnd + 1]))
                {
                    var fracEnd = timeEnd + 2;
                    while (fracEnd < text.Length && fracEnd - (timeEnd + 1) < 9 && IsAsciiDigit(text[fracEnd]))
                    {
                        fracEnd++;
                    }
                    timeEnd = fracEnd;
                }
            }
            var tzEnd = timeEnd;
            if (timeEnd < text.Length && text[timeEnd] is 'Z' or 'z')
            {
                tzEnd = timeEnd + 1;
            }
            else if (timeEnd + 5 <= text.Length
                && text[timeEnd] is '+' or '-'
                && IsTwoDigitRange(text, timeEnd + 1, 0, 23))
            {
                if (timeEnd + 6 <= text.Length
                    && text[timeEnd + 3] == ':'
                    && IsTwoDigitRange(text, timeEnd + 4, 0, 59))
                {
                    tzEnd = timeEnd + 6;
                }
                else if (IsTwoDigitRange(text, timeEnd + 3, 0, 59))
                {
                    tzEnd = timeEnd + 5;
                }
            }
            if (tzEnd > timeEnd && (tzEnd == text.Length || !IsAsciiWord(text[tzEnd])))
            {
                return tzEnd;
            }
            if (timeEnd == text.Length || !IsAsciiWord(text[timeEnd]))
            {
                return timeEnd;
            }
        }
        return dateEnd;
    }

    private static bool IsTwoDigitRange(string text, int start, int min, int max)
    {
        var hi = text[start];
        var lo = text[start + 1];
        if (!IsAsciiDigit(hi) || !IsAsciiDigit(lo))
        {
            return false;
        }
        var value = ((hi - '0') * 10) + (lo - '0');
        return value >= min && value <= max;
    }

    private static bool HasForbiddenPhoneLeft(string text, int index) =>
        index > 0 && text[index - 1] is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '-' or (>= '\u2010' and <= '\u2015');

    private static bool IsAsciiDigit(char c) => c is >= '0' and <= '9';

    private static bool IsAsciiAlnum(char c) => c is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');

    private static bool IsAsciiWord(char c) => IsAsciiAlnum(c) || c == '_';

    private static bool IsHex(char c) => c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');

    private static bool IsPhoneSeparator(char c, bool allowDots) =>
        c is ' ' or '\u00A0' or '-' or '(' or ')' or (>= '\u2010' and <= '\u2015') || (allowDots && c == '.');

    private static string[] NormalizeTokens(string?[] tokens) =>
        // Longest first, in case one secret contains another.
        tokens.Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).OrderByDescending(s => s.Length).ToArray();

    private static string Truncate(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }
        var end = maxLength > 0 && char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength;
        return text.Substring(0, end) + "...";
    }

    private static bool IsWhitespaceControl(char c) => c is '\r' or '\n' or '\t' or '\v' or '\f' or '\u0085';

    private static bool HasUnsafeTerminalCharacters(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsSurrogatePair(text, i))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(text, i) == UnicodeCategory.Format)
                {
                    return true;
                }
                i++;
                continue;
            }
            var c = text[i];
            if (!IsWhitespaceControl(c) && (char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format))
            {
                return true;
            }
        }
        return false;
    }

    private static StringBuilder StartBuilder(string text, int count)
    {
        var builder = new StringBuilder(text.Length);
        builder.Append(text, 0, count);
        return builder;
    }

    private static string ReplaceIgnoreCase(string text, string oldValue, string newValue)
    {
        var index = text.IndexOf(oldValue, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return text;
        }
        var builder = new StringBuilder(text.Length);
        var start = 0;
        while (index >= 0)
        {
            builder.Append(text, start, index - start);
            builder.Append(newValue);
            start = index + oldValue.Length;
            index = text.IndexOf(oldValue, start, StringComparison.OrdinalIgnoreCase);
        }
        builder.Append(text, start, text.Length - start);
        return builder.ToString();
    }

    private sealed class ReferenceComparer : IEqualityComparer<Exception>
    {
        public static ReferenceComparer Instance { get; } = new();

        public bool Equals(Exception? x, Exception? y) => ReferenceEquals(x, y);

        public int GetHashCode(Exception obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
