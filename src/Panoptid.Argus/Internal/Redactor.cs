using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Panoptid.Argus;

/// <summary>
/// Makes third-party text, such as transport errors and problem titles, safe to log: secrets, bearer
/// tokens and long digit runs are masked, control characters removed and the length bounded.
/// </summary>
internal sealed class Redactor
{
    internal const int MaxLength = 256;

    private static readonly Regex Bearer = new(@"bearer\s+\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Anything that could be a phone number.</summary>
    private static readonly Regex LongDigits = new(@"\+?[0-9]{8,}", RegexOptions.CultureInvariant);

    private readonly string[] _secrets;

    /// <summary>Creates a redactor.</summary>
    /// <param name="secrets">The secrets to mask. Empty ones are ignored.</param>
    public Redactor(params string?[] secrets) =>
        // Longest first, in case one secret contains another.
        _secrets = secrets.Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).OrderByDescending(s => s.Length).ToArray();

    public string Redact(string text)
    {
        text = MaskSecrets(text);
        text = LongDigits.Replace(text, ArgusSdk.Redacted);
        if (text.Any(char.IsControl))
        {
            text = new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        }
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
            if (LongDigits.IsMatch(e.Message))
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
