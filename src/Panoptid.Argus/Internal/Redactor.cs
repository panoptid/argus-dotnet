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

    /// <summary>
    /// Anything that could be a phone number:
    /// <list type="bullet">
    /// <item><description>
    /// <c>+</c> and at least seven digits, separated by spaces, dashes, dots or parentheses, as in
    /// <c>+62 812-0000-0123</c>;
    /// </description></item>
    /// <item><description>
    /// a run of at least eight digits, wherever it is, as in <c>%2B6281200000123</c>;
    /// </description></item>
    /// <item><description>
    /// at least eight digits separated by spaces, dashes or parentheses, as in <c>(202) 555-0100</c>, but
    /// not an ISO 8601 date; dots are left alone, for the sake of IP addresses and versions.
    /// </description></item>
    /// </list>
    /// </summary>
    private static readonly Regex PhoneLike = new(
        @"\+[0-9](?:[ \u00A0\-\u2010-\u2015.()]{0,3}[0-9]){6,}"
        + @"|[0-9]{8,}"
        + @"|(?<![0-9A-Za-z\-\u2010-\u2015])(?![0-9]{4}-[0-9]{2}-[0-9]{2}(?![0-9]))\(?[0-9](?:[ \u00A0\-\u2010-\u2015()]{0,3}[0-9]){7,}",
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
        return PhoneLike.Replace(text, ArgusSdk.Redacted);
    }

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
