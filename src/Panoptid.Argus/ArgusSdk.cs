namespace Panoptid.Argus;

/// <summary>Facts about this SDK.</summary>
public static class ArgusSdk
{
    /// <summary>The semantic version of this SDK, sent in the <c>User-Agent</c> header.</summary>
    public const string Version = "1.0.0";

    /// <summary>Replaces every secret in log records, messages and printed values.</summary>
    public const string Redacted = "***REDACTED***";

    internal const string UserAgent = "argus-dotnet/" + Version;

    internal static string Mask(string? secret) => string.IsNullOrEmpty(secret) ? string.Empty : Redacted;
}
