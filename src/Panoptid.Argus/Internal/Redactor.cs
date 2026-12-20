using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Panoptid.Argus;

/// <summary>
/// Makes third-party text, such as transport errors and problem titles, safe to log: secrets, bearer
/// tokens and anything that could be a phone number are masked, control characters removed and the
/// length bounded.
/// </summary>
internal sealed class Redactor
{
    internal const int MaxLength = 256;

    private static readonly Regex Bearer = new(@"bearer\s+\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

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

    /// <summary>Creates a redactor.</summary>
    /// <param name="secrets">The secrets to mask. Empty ones are ignored.</param>
    public Redactor(params string?[] secrets) =>
        // Longest first, in case one secret contains another.
        _secrets = secrets.Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).OrderByDescending(s => s.Length).ToArray();

    public string Redact(string text)
    {
        text = MaskSecrets(text);
        // First, so that a number broken by a tab or a line feed is still found.
        if (text.Any(char.IsControl))
        {
            text = new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        }
        text = PhoneLike.Replace(text, ArgusSdk.Redacted);
        if (text.Length > MaxLength)
        {
            var end = char.IsHighSurrogate(text[MaxLength - 1]) ? MaxLength - 1 : MaxLength;
            text = text.Substring(0, end) + "...";
        }
        return text;
    }

    /// <summary>
    /// Returns <paramref name="exception"/> when everything it would print is harmless, otherwise
    /// <see langword="null"/>. Loggers print inner exceptions, and custom HTTP handlers are free to
    /// quote the request in theirs.
    /// </summary>
    public Exception? Vet(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (PhoneLike.IsMatch(e.Message.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ')))
            {
                return null;
            }
        }
        var printed = exception.ToString();
        return string.Equals(MaskSecrets(printed), printed, StringComparison.Ordinal) ? exception : null;
    }

    private string MaskSecrets(string text)
    {
        foreach (var secret in _secrets)
        {
            text = text.Replace(secret, ArgusSdk.Redacted);
        }
        return Bearer.Replace(text, "Bearer " + ArgusSdk.Redacted);
    }
}
