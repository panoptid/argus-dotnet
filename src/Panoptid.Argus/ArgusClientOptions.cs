using System;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;

namespace Panoptid.Argus;

/// <summary>
/// The settings of an <see cref="ArgusClient"/>. Only <see cref="ApiKey"/> and
/// <see cref="HmacSecret"/> are required.
/// </summary>
/// <remarks>
/// The client copies the options when it is built, so later changes have no effect. Numbers and
/// time spans that are zero or negative take their default, then every value is clamped to its
/// range. <see cref="ToString"/> and <c>System.Text.Json</c> serialization (including
/// source-generated <see cref="JsonSerializerContext"/>s) mask both secrets.
/// </remarks>
public sealed class ArgusClientOptions
{
    /// <summary>The default of <see cref="BaseUrl"/>.</summary>
    public const string DefaultBaseUrl = "https://api.panoptid.online";

    /// <summary>The default of <see cref="HmacKeyVersion"/>.</summary>
    public const string DefaultHmacKeyVersion = "v1";

    internal const int DefaultPhonePrefixDigits = 5;
    internal const int DefaultBreakerFailureThreshold = 5;
    internal const int DefaultBreakerMisconfigurationThreshold = 2;
    internal const int DefaultMaxBackgroundEvents = 256;

    internal static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromMilliseconds(300);
    internal static readonly TimeSpan DefaultEvaluateTimeout = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan DefaultEventsTimeout = TimeSpan.FromMilliseconds(1000);
    internal static readonly TimeSpan DefaultNetIntelTimeout = TimeSpan.FromMilliseconds(1000);
    internal static readonly TimeSpan DefaultBreakerOpenDuration = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan DefaultBreakerMaxRetryAfter = TimeSpan.FromSeconds(30);

    private const int MaxIdempotencyKeyPrefixLength = 64;

    /// <summary>The shortest timeout, 20 ms. Shorter ones are raised to it.</summary>
    public static TimeSpan MinTimeout { get; } = TimeSpan.FromMilliseconds(20);

    /// <summary>The longest timeout, 10 s. Longer ones are lowered to it.</summary>
    public static TimeSpan MaxTimeout { get; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The Argus endpoint. HTTPS is mandatory; plain <c>http://</c> is accepted only for
    /// <c>localhost</c>, <c>127.0.0.1</c> and <c>[::1]</c>. Default:
    /// <c>https://api.panoptid.online</c>.
    /// </summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;

    /// <summary>The Bearer token issued for your application. Required.</summary>
    [JsonConverter(typeof(SecretJsonConverter))]
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// The key for hashing phone numbers, account ids and device ids. Required. Generate it
    /// yourself (<c>openssl rand -hex 32</c>) and keep it: Argus never needs it. It is used byte
    /// for byte, without trimming.
    /// </summary>
    [JsonConverter(typeof(SecretJsonConverter))]
    public string HmacSecret { get; set; } = string.Empty;

    /// <summary>
    /// The label of <see cref="HmacSecret"/>: <c>v1</c>, <c>v2</c> and so on. Move to the next label
    /// whenever the secret changes. Default: <c>v1</c>.
    /// </summary>
    public string HmacKeyVersion { get; set; } = DefaultHmacKeyVersion;

    /// <summary>
    /// The ISO 3166-1 alpha-2 country for phone numbers typed in national format; <c>ID</c>, for
    /// example, turns <c>0812...</c> into <c>+62812...</c>. Default: none, which accepts
    /// international formats only.
    /// </summary>
    public string? DefaultCountryIso { get; set; }

    /// <summary>
    /// How many leading digits of a phone number are sent in clear as <c>phone_prefix</c>, 2 to 7.
    /// Default: 5.
    /// </summary>
    public int PhonePrefixDigits { get; set; } = DefaultPhonePrefixDigits;

    /// <summary>
    /// Limit for setting up a new connection: DNS, TCP and TLS together. It never exceeds
    /// <see cref="EvaluateTimeout"/>. Default: 300 ms.
    /// </summary>
    /// <remarks>
    /// It takes effect on .NET 8 and newer. The <c>netstandard2.0</c> build has no such setting; there
    /// only the timeout of the whole call applies.
    /// </remarks>
    public TimeSpan ConnectTimeout { get; set; } = DefaultConnectTimeout;

    /// <summary>Limit for one whole evaluation. Default: 500 ms.</summary>
    public TimeSpan EvaluateTimeout { get; set; } = DefaultEvaluateTimeout;

    /// <summary>
    /// Limit for one whole event report. Keep it at least twice <see cref="EvaluateTimeout"/>: a
    /// lost <c>otp.verify</c> looks like a code that nobody entered. Default: 1 s.
    /// </summary>
    public TimeSpan EventsTimeout { get; set; } = DefaultEventsTimeout;

    /// <summary>
    /// Limit for one <see cref="IArgusClient.GetNetIntelAsync"/>,
    /// <see cref="IArgusClient.LookupAsync"/> or <see cref="IArgusClient.HealthCheckAsync"/> call.
    /// Default: 1 s.
    /// </summary>
    public TimeSpan NetIntelTimeout { get; set; } = DefaultNetIntelTimeout;

    /// <summary>
    /// The number of consecutive transport errors or 5xx responses that opens the circuit breaker of a
    /// route. Evaluations, outcome reports and <see cref="IArgusClient.GetNetIntelAsync"/> each have
    /// their own. Default: 5.
    /// </summary>
    public int BreakerFailureThreshold { get; set; } = DefaultBreakerFailureThreshold;

    /// <summary>
    /// How long a route's circuit breaker stays open before it lets a probe through, 1 s to 1 h.
    /// Default: 15 s.
    /// </summary>
    public TimeSpan BreakerOpenDuration { get; set; } = DefaultBreakerOpenDuration;

    /// <summary>
    /// The number of consecutive 401, 403 or 404 responses that opens a route's circuit breaker for
    /// <see cref="BreakerOpenDuration"/>. Each occurrence is logged at the error level. Default: 2.
    /// </summary>
    public int BreakerMisconfigurationThreshold { get; set; } = DefaultBreakerMisconfigurationThreshold;

    /// <summary>
    /// Caps how long a 429 response keeps a route's circuit breaker open, whatever its
    /// <c>Retry-After</c> header asks for, 1 s to 5 min. Default: 30 s.
    /// </summary>
    public TimeSpan BreakerMaxRetryAfter { get; set; } = DefaultBreakerMaxRetryAfter;

    /// <summary>
    /// Prepended to every <c>Idempotency-Key</c>, to keep several applications that share an API
    /// key apart. Up to 64 characters of <c>A-Z a-z 0-9 . _ : -</c>. Default: none.
    /// </summary>
    public string? IdempotencyKeyPrefix { get; set; }

    /// <summary>
    /// How many reports <see cref="IArgusClient.TryQueueEvent"/> may have in flight at once.
    /// Default: 256.
    /// </summary>
    public int MaxBackgroundEvents { get; set; } = DefaultMaxBackgroundEvents;

    /// <summary>
    /// Makes every evaluation allow at once, without network access and without credentials. Meant
    /// for development and tests. Default: <see langword="false"/>.
    /// </summary>
    public bool Disabled { get; set; }

    /// <summary>Checks the options the way the constructor of <see cref="ArgusClient"/> does.</summary>
    /// <exception cref="ArgusConfigurationException">A setting is missing or not valid.</exception>
    public void Validate() => Normalized();

    /// <summary>Describes the options with both secrets masked.</summary>
    /// <returns>The name and value of every option.</returns>
    public override string ToString() => string.Format(
        CultureInfo.InvariantCulture,
        "ArgusClientOptions {{ BaseUrl = {0}, ApiKey = {1}, HmacSecret = {2}, HmacKeyVersion = {3}, DefaultCountryIso = {4}, "
        + "PhonePrefixDigits = {5}, ConnectTimeout = {6}, EvaluateTimeout = {7}, EventsTimeout = {8}, NetIntelTimeout = {9}, "
        + "BreakerFailureThreshold = {10}, BreakerOpenDuration = {11}, BreakerMisconfigurationThreshold = {12}, "
        + "BreakerMaxRetryAfter = {13}, IdempotencyKeyPrefix = {14}, MaxBackgroundEvents = {15}, Disabled = {16} }}",
        // Not valid, but options can be printed before they are validated.
        BaseUrl?.Contains("@") == true ? ArgusSdk.Redacted : BaseUrl,
        ArgusSdk.Mask(ApiKey),
        ArgusSdk.Mask(HmacSecret),
        HmacKeyVersion,
        DefaultCountryIso,
        PhonePrefixDigits,
        ConnectTimeout,
        EvaluateTimeout,
        EventsTimeout,
        NetIntelTimeout,
        BreakerFailureThreshold,
        BreakerOpenDuration,
        BreakerMisconfigurationThreshold,
        BreakerMaxRetryAfter,
        IdempotencyKeyPrefix,
        MaxBackgroundEvents,
        Disabled);

    /// <summary>The shortest <see cref="BreakerOpenDuration"/>, 1 s.</summary>
    internal static TimeSpan MinBreakerOpenDuration { get; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest <see cref="BreakerOpenDuration"/>, 1 h.</summary>
    internal static TimeSpan MaxBreakerOpenDuration { get; } = TimeSpan.FromHours(1);

    /// <summary>The shortest <see cref="BreakerMaxRetryAfter"/>, 1 s.</summary>
    internal static TimeSpan MinBreakerMaxRetryAfter { get; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest <see cref="BreakerMaxRetryAfter"/>, 5 min.</summary>
    internal static TimeSpan MaxBreakerMaxRetryAfter { get; } = TimeSpan.FromMinutes(5);

    /// <summary>Returns a copy with every default applied and every bound enforced.</summary>
    /// <exception cref="ArgusConfigurationException">A setting is missing or not valid.</exception>
    internal ArgusClientOptions Normalized()
    {
        var o = Clamped();
        o.ApiKey = (ApiKey ?? string.Empty).Trim();
        o.HmacSecret = HmacSecret ?? string.Empty;
        o.HmacKeyVersion = string.IsNullOrEmpty(HmacKeyVersion) ? DefaultHmacKeyVersion : HmacKeyVersion;
        o.IdempotencyKeyPrefix = IdempotencyKeyPrefix ?? string.Empty;
        o.BaseUrl = string.IsNullOrEmpty(BaseUrl) ? DefaultBaseUrl : BaseUrl;
        o.DefaultCountryIso = PhoneNumbers.ParseCountryIso(DefaultCountryIso);
        if (Disabled)
        {
            // A disabled client never touches the network, so it must not refuse to start because
            // of a setting it will not use.
            return o;
        }

        o.BaseUrl = NormalizeBaseUrl(o.BaseUrl);
        if (o.ApiKey.Length == 0)
        {
            throw new ArgusConfigurationException("ApiKey is required.");
        }
        if (o.ApiKey.Any(c => c is < '!' or > '~'))
        {
            throw new ArgusConfigurationException("ApiKey must consist of visible ASCII characters.");
        }
        if (o.HmacSecret.Length == 0)
        {
            throw new ArgusConfigurationException("HmacSecret is required; generate one with: openssl rand -hex 32");
        }
        if (!EntityHasher.IsKeyVersion(o.HmacKeyVersion))
        {
            throw new ArgusConfigurationException(EntityHasher.KeyVersionMessage);
        }
        if (o.IdempotencyKeyPrefix.Length > MaxIdempotencyKeyPrefixLength || !o.IdempotencyKeyPrefix.All(IsKeyPrefixCharacter))
        {
            throw new ArgusConfigurationException("IdempotencyKeyPrefix may have up to 64 characters of A-Z a-z 0-9 . _ : -");
        }
        if (!string.IsNullOrEmpty(DefaultCountryIso) && o.DefaultCountryIso is null)
        {
            throw new ArgusConfigurationException("DefaultCountryIso must be a two-letter ISO 3166-1 code.");
        }
        return o;
    }

    /// <summary>
    /// Returns a copy with the defaults and bounds of the numbers and time spans applied, without
    /// validating anything else. <see cref="ArgusHttpHandler.Create"/> uses it, so that the handler
    /// gets the same timeouts as the client.
    /// </summary>
    internal ArgusClientOptions Clamped()
    {
        var o = (ArgusClientOptions)MemberwiseClone();
        o.PhonePrefixDigits = PhoneNumbers.ClampPrefixDigits(OrDefault(PhonePrefixDigits, DefaultPhonePrefixDigits));
        o.EvaluateTimeout = ClampTimeout(EvaluateTimeout, DefaultEvaluateTimeout);
        o.ConnectTimeout = Min(ClampTimeout(ConnectTimeout, DefaultConnectTimeout), o.EvaluateTimeout);
        o.EventsTimeout = ClampTimeout(EventsTimeout, DefaultEventsTimeout);
        o.NetIntelTimeout = ClampTimeout(NetIntelTimeout, DefaultNetIntelTimeout);
        o.BreakerFailureThreshold = Math.Min(OrDefault(BreakerFailureThreshold, DefaultBreakerFailureThreshold), 1000);
        o.BreakerOpenDuration = Min(Max(OrDefault(BreakerOpenDuration, DefaultBreakerOpenDuration), MinBreakerOpenDuration), MaxBreakerOpenDuration);
        o.BreakerMisconfigurationThreshold = Math.Min(OrDefault(BreakerMisconfigurationThreshold, DefaultBreakerMisconfigurationThreshold), 1000);
        o.BreakerMaxRetryAfter = Min(Max(OrDefault(BreakerMaxRetryAfter, DefaultBreakerMaxRetryAfter), MinBreakerMaxRetryAfter), MaxBreakerMaxRetryAfter);
        o.MaxBackgroundEvents = Math.Min(OrDefault(MaxBackgroundEvents, DefaultMaxBackgroundEvents), 100_000);
        return o;
    }

    /// <summary>The shortest of the call timeouts, after clamping.</summary>
    internal TimeSpan ShortestCallTimeout() => Min(Min(EvaluateTimeout, EventsTimeout), NetIntelTimeout);

    /// <summary>Returns a copy without the secrets.</summary>
    internal ArgusClientOptions Masked()
    {
        var o = (ArgusClientOptions)MemberwiseClone();
        o.ApiKey = ArgusSdk.Mask(ApiKey);
        o.HmacSecret = ArgusSdk.Mask(HmacSecret);
        return o;
    }

    /// <summary>
    /// Validates <paramref name="raw"/> and returns it without a trailing slash. The messages never
    /// quote it, because it may carry credentials by mistake.
    /// </summary>
    private static string NormalizeBaseUrl(string raw)
    {
        raw = raw.Trim();
        if (raw.Contains("?") || raw.Contains("#"))
        {
            throw new ArgusConfigurationException("BaseUrl must not contain a query string or a fragment.");
        }
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.IsFile || string.IsNullOrEmpty(uri.Host))
        {
            throw new ArgusConfigurationException("BaseUrl must be an absolute URL such as " + DefaultBaseUrl);
        }
        if (uri.UserInfo.Length > 0)
        {
            throw new ArgusConfigurationException("BaseUrl must not contain credentials.");
        }
        if (uri.Scheme == Uri.UriSchemeHttp)
        {
            if (uri.Host is not ("localhost" or "127.0.0.1" or "[::1]"))
            {
                throw new ArgusConfigurationException(
                    "BaseUrl must use https://; plain http:// is accepted only for localhost, 127.0.0.1 and [::1].");
            }
        }
        else if (uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgusConfigurationException("BaseUrl must use https://.");
        }
        return uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath.TrimEnd('/');
    }

    private static bool IsKeyPrefixCharacter(char c) =>
        c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or ':' or '-';

    private static int OrDefault(int value, int fallback) => value <= 0 ? fallback : value;

    private static TimeSpan OrDefault(TimeSpan value, TimeSpan fallback) => value <= TimeSpan.Zero ? fallback : value;

    private static TimeSpan ClampTimeout(TimeSpan value, TimeSpan fallback) =>
        Min(Max(OrDefault(value, fallback), MinTimeout), MaxTimeout);

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
