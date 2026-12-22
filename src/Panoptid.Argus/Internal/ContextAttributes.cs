using System;
using System.Collections.Generic;
using System.Linq;

namespace Panoptid.Argus;

/// <summary>
/// Canonical cross-SDK normalization and soft PII/secret scrubber for <c>attributes.context</c>.
/// </summary>
internal static class ContextAttributes
{
    internal const int MaxEntries = 16;
    private const int MinKeyBytes = 2;
    private const int MaxKeyBytes = 32;
    private const int MinValueBytes = 1;
    private const int MaxValueBytes = 64;

    private static readonly HashSet<string> ExactSensitiveKeys = new(StringComparer.Ordinal)
    {
        "ip", "ip_address", "ipaddress", "client_ip", "clientip",
        "remote_ip", "remoteip", "user_ip", "userip", "sid",
        "card_number", "cardnumber", "session", "session_id", "sessionid",
        "phone_hash", "phonehash", "phonenumber", "account_hash", "accounthash",
        "device_hash", "devicehash", "emailaddress", "auth_code", "authcode",
        "smscode", "otpcode", "first_name", "firstname", "last_name", "lastname",
        "full_name", "fullname", "middle_name", "middlename",
        "user_id", "userid", "account_id", "accountid", "device_id", "deviceid",
        "customer_id", "customerid", "client_id", "clientid", "member_id", "memberid",
        "api_key", "apikey", "access_token", "accesstoken",
        "refresh_token", "refreshtoken", "id_token", "idtoken",
        "auth_token", "authtoken", "bearer_token", "bearertoken",
        "csrf_token", "csrftoken",
    };

    private static readonly HashSet<string> StrongSensitiveStems = new(StringComparer.Ordinal)
    {
        "phone", "msisdn", "email", "mail", "password", "passwd", "pwd",
        "secret", "token", "jwt", "authorization", "cookie", "otp", "code",
        "pin", "pan", "inn", "card", "cvv", "cvc", "ssn", "passport",
        "username", "login", "address", "dob", "iban", "iin", "nik", "snils",
        "imei", "imsi", "iccid",
    };

    private static readonly HashSet<string> MetadataSuffixes = new(StringComparer.Ordinal)
    {
        "type", "status", "verified", "kind", "mode", "method", "channel",
        "count", "tier", "level", "enabled", "present", "required", "policy",
        "provider", "source", "format", "version",
    };

    private static readonly string[] ExactSecretPrefixes =
    {
        "sk_live_", "sk_test_", "sk_proj_", "pk_live_", "pk_test_", "rk_live_", "rk_test_",
        "ghp_", "gho_", "ghu_", "ghs_", "ghr_", "github_pat_", "glpat-",
        "xoxb-", "xoxp-", "xoxa-", "xoxr-", "xoxs-", "xoxe-",
    };

    private static readonly string[] DoubleColon = { "::" };

    public static Dictionary<string, string>? Sanitize(IDictionary<string, string?>? raw, out int dropped)
    {
        dropped = 0;
        if (raw is null || raw.Count == 0)
        {
            return null;
        }

        var entries = new List<KeyValuePair<string, string?>>(raw);
        entries.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));

        Dictionary<string, string>? clean = null;
        foreach (var entry in entries)
        {
            if (entry.Key is null || entry.Value is null)
            {
                dropped++;
                continue;
            }
            var key = Ascii.ToLower(AsciiTrim(entry.Key));
            var val = Ascii.ToLower(AsciiTrim(entry.Value));
            if (!IsValidKey(key) || !IsValidValue(val))
            {
                dropped++;
                continue;
            }
            if (clean is not null && clean.ContainsKey(key))
            {
                dropped++;
                continue;
            }
            if (clean is not null && clean.Count >= MaxEntries)
            {
                dropped++;
                continue;
            }
            clean ??= new Dictionary<string, string>(Math.Min(entries.Count, MaxEntries), StringComparer.Ordinal);
            clean[key] = val;
        }
        return clean;
    }

    public static bool IsValidKey(string key) => IsValidKeySyntax(key) && !IsSensitiveKey(key);

    public static bool IsValidValue(string value) =>
        IsValidValueSyntax(value) && !IsUnambiguousRawPii(value) && !IsPiiOrSecretValue(value);

    public static bool IsValidKeySyntax(string key)
    {
        if (key.Length < MinKeyBytes || key.Length > MaxKeyBytes)
        {
            return false;
        }
        if (key[0] < 'a' || key[0] > 'z')
        {
            return false;
        }
        for (var i = 1; i < key.Length; i++)
        {
            var c = key[i];
            var isLower = c is >= 'a' and <= 'z';
            var isDigit = c is >= '0' and <= '9';
            if (!isLower && !isDigit && c != '_')
            {
                return false;
            }
        }
        return true;
    }

    public static bool IsValidValueSyntax(string value)
    {
        if (value.Length < MinValueBytes || value.Length > MaxValueBytes)
        {
            return false;
        }
        if (!IsAsciiAlnumLower(value[0]))
        {
            return false;
        }
        for (var i = 1; i < value.Length; i++)
        {
            var c = value[i];
            if (!IsAsciiAlnumLower(c) && c != '_' && c != '.' && c != ':' && c != '/' && c != '-')
            {
                return false;
            }
        }
        return true;
    }

    public static bool IsSensitiveKey(string key)
    {
        var lower = Ascii.ToLower(key);
        if (ExactSensitiveKeys.Contains(lower))
        {
            return true;
        }
        var segs = lower.Split('_');
        if (segs.Length >= 2 && MetadataSuffixes.Contains(segs[segs.Length - 1]))
        {
            return false;
        }
        foreach (var seg in segs)
        {
            if (StrongSensitiveStems.Contains(seg))
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsPiiOrSecretValue(string value)
    {
        var lower = Ascii.ToLower(value);
        if (lower.Length == 0)
        {
            return false;
        }
        if (HasSecretTokenPrefix(lower))
        {
            return true;
        }
        if (IsUuid(lower) || IsVersionedHashPrefix(lower) || HasConsecutiveHex(lower, 32))
        {
            return true;
        }
        if (IsIpv4Like(lower) || IsMacAddress(lower) || IsIpv6Like(lower))
        {
            return true;
        }
        return IsDigitHeavyIdentifier(lower);
    }

    private static bool HasSecretTokenPrefix(string lower)
    {
        if (lower.StartsWith("arg_", StringComparison.Ordinal) && lower.Length >= 12)
        {
            var underscores = 0;
            for (var i = 0; i < lower.Length; i++)
            {
                if (lower[i] == '_')
                {
                    underscores++;
                }
            }
            if (underscores >= 2)
            {
                return true;
            }
        }
        if (lower.StartsWith("eyj", StringComparison.Ordinal) && lower.Length >= 16)
        {
            return true;
        }
        if ((lower.StartsWith("akia", StringComparison.Ordinal) || lower.StartsWith("asia", StringComparison.Ordinal))
            && lower.Length == 20
            && IsAllAsciiAlnumLower(lower))
        {
            return true;
        }
        foreach (var prefix in ExactSecretPrefixes)
        {
            if (lower.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsUnambiguousRawPii(string value)
    {
        if (value.IndexOf('@') >= 0)
        {
            return true;
        }
        if (value.Length < 9 || value[0] != '+')
        {
            return false;
        }
        var digits = 0;
        for (var i = 1; i < value.Length; i++)
        {
            var c = value[i];
            if (Ascii.IsDigit(c))
            {
                digits++;
            }
            else if (c != '-' && c != '.' && c != ' ' && c != '(' && c != ')')
            {
                return false;
            }
        }
        return digits >= 8;
    }

    private static bool IsUuid(string s)
    {
        if (s.Length != 36)
        {
            return false;
        }
        for (var i = 0; i < 36; i++)
        {
            if (i is 8 or 13 or 18 or 23)
            {
                if (s[i] != '-')
                {
                    return false;
                }
            }
            else if (!Ascii.IsLowerHex(s[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsVersionedHashPrefix(string s)
    {
        var colon = s.IndexOf(':');
        if (colon < 2 || s.Length - colon - 1 < 32)
        {
            return false;
        }
        if (s[0] != 'v' || s[1] < '1' || s[1] > '9')
        {
            return false;
        }
        for (var i = 2; i < colon; i++)
        {
            if (!Ascii.IsDigit(s[i]))
            {
                return false;
            }
        }
        for (var i = colon + 1; i < s.Length; i++)
        {
            if (!Ascii.IsLowerHex(s[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static bool HasConsecutiveHex(string s, int minRun)
    {
        var run = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (Ascii.IsLowerHex(s[i]))
            {
                run++;
                if (run >= minRun)
                {
                    return true;
                }
            }
            else
            {
                run = 0;
            }
        }
        return false;
    }

    private static bool IsCanonicalIpv4Octets(string[] parts, int offset)
    {
        if (parts.Length - offset != 4)
        {
            return false;
        }
        for (var idx = offset; idx < parts.Length; idx++)
        {
            var p = parts[idx];
            if (p.Length == 0 || p.Length > 3)
            {
                return false;
            }
            if (p.Length > 1 && p[0] == '0')
            {
                return false;
            }
            var val = 0;
            for (var i = 0; i < p.Length; i++)
            {
                var c = p[i];
                if (!Ascii.IsDigit(c))
                {
                    return false;
                }
                val = val * 10 + (c - '0');
            }
            if (val > 255)
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsCanonicalIpv4(string s) => IsCanonicalIpv4Octets(s.Split('.'), 0);

    private static bool IsIpv4Like(string s)
    {
        if (IsCanonicalIpv4(s))
        {
            return true;
        }
        var slash = s.IndexOf('/');
        if (slash > 0 && IsCanonicalIpv4(s.Substring(0, slash)))
        {
            return true;
        }
        var colon = s.IndexOf(':');
        if (colon > 0 && IsCanonicalIpv4(s.Substring(0, colon)) && IsAllAsciiDigitsNonEmpty(s.Substring(colon + 1)))
        {
            return true;
        }
        var parts = s.Split('-');
        if (parts.Length == 4)
        {
            return IsCanonicalIpv4Octets(parts, 0);
        }
        if (parts.Length == 5 && (parts[0] == "ip" || parts[0].EndsWith("_ip", StringComparison.Ordinal)))
        {
            return IsCanonicalIpv4Octets(parts, 1);
        }
        return false;
    }

    private static bool IsMacAddress(string s)
    {
        if (s.Length != 17)
        {
            return false;
        }
        var sep = s[2];
        if (sep != ':' && sep != '-')
        {
            return false;
        }
        for (var i = 0; i < 17; i++)
        {
            if ((i + 1) % 3 == 0)
            {
                if (s[i] != sep)
                {
                    return false;
                }
            }
            else if (!Ascii.IsLowerHex(s[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsIpv6Like(string s)
    {
        var slash = s.IndexOf('/');
        if (slash >= 0)
        {
            var prefixLen = s.Substring(slash + 1);
            if (prefixLen.Length < 1 || prefixLen.Length > 3 || !IsAllAsciiDigitsNonEmpty(prefixLen))
            {
                return false;
            }
            s = s.Substring(0, slash);
        }
        if (s.Count(static c => c == ':') < 2 || s.IndexOf(":::", StringComparison.Ordinal) >= 0)
        {
            return false;
        }
        var compressed = s.Split(DoubleColon, StringSplitOptions.None);
        if (compressed.Length > 2)
        {
            return false;
        }
        if (compressed.Length == 1)
        {
            return ValidateIpv6Side(compressed[0], true) == 8;
        }
        var left = ValidateIpv6Side(compressed[0], false);
        var right = ValidateIpv6Side(compressed[1], true);
        return left >= 0 && right >= 0 && left + right < 8;
    }

    private static int ValidateIpv6Side(string side, bool allowTrailingIpv4)
    {
        if (side.Length == 0)
        {
            return 0;
        }
        var parts = side.Split(':');
        var count = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            if (i == parts.Length - 1 && allowTrailingIpv4 && p.IndexOf('.') >= 0)
            {
                if (!IsCanonicalIpv4(p))
                {
                    return -1;
                }
                count += 2;
                continue;
            }
            if (p.Length < 1 || p.Length > 4 || !p.All(Ascii.IsLowerHex))
            {
                return -1;
            }
            count++;
        }
        return count;
    }

    private static bool IsDigitHeavyIdentifier(string s)
    {
        var digitRun = 0;
        var totalDigits = 0;
        var onlyDigitsAndSep = true;
        var onlyDigitsAndDot = true;
        var hasDot = false;

        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (Ascii.IsDigit(c))
            {
                digitRun++;
                totalDigits++;
                if (digitRun >= 10)
                {
                    return true;
                }
                continue;
            }
            digitRun = 0;
            if (c is '-' or '_' or '/' or ':')
            {
                onlyDigitsAndDot = false;
            }
            else if (c == '.')
            {
                hasDot = true;
            }
            else
            {
                onlyDigitsAndSep = false;
                onlyDigitsAndDot = false;
            }
        }

        if (onlyDigitsAndSep && totalDigits >= 10)
        {
            if (onlyDigitsAndDot && hasDot && IsAllowedFourPartVersion(s, totalDigits))
            {
                return false;
            }
            return true;
        }
        return false;
    }

    private static bool IsAllowedFourPartVersion(string s, int totalDigits)
    {
        if (totalDigits > 12)
        {
            return false;
        }
        var groups = s.Split('.');
        if (groups.Length != 4)
        {
            return false;
        }
        foreach (var g in groups)
        {
            if (g.Length == 0)
            {
                return false;
            }
        }
        return groups[0].Length <= 3 && groups[1].Length <= 3;
    }

    private static string AsciiTrim(string s)
    {
        var start = 0;
        while (start < s.Length && IsAsciiWhitespace(s[start]))
        {
            start++;
        }
        var end = s.Length;
        while (end > start && IsAsciiWhitespace(s[end - 1]))
        {
            end--;
        }
        return start == 0 && end == s.Length ? s : s.Substring(start, end - start);
    }

    private static bool IsAsciiWhitespace(char c) => c == ' ' || c is >= '\t' and <= '\r';

    private static bool IsAsciiAlnumLower(char c) => c is (>= 'a' and <= 'z') or (>= '0' and <= '9');

    private static bool IsAllAsciiDigitsNonEmpty(string s)
    {
        if (s.Length == 0)
        {
            return false;
        }
        for (var i = 0; i < s.Length; i++)
        {
            if (!Ascii.IsDigit(s[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsAllAsciiAlnumLower(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (!IsAsciiAlnumLower(s[i]))
            {
                return false;
            }
        }
        return true;
    }
}
