using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Panoptid.Argus;

/// <summary>What is being evaluated.</summary>
public enum EvaluateEventType
{
    /// <summary>A one-time password is about to be sent (<c>otp.send</c>).</summary>
    OtpSend,

    /// <summary>Somebody tries to log in (<c>auth.login_attempt</c>).</summary>
    LoginAttempt,
}

/// <summary>
/// Well-known OTP delivery channels. For other local or custom delivery channels, set
/// <see cref="EvaluateRequest.CustomChannel"/>. Non-legacy channels (other than <see cref="Sms"/>,
/// <see cref="WhatsApp"/>, <see cref="Voice"/>, and <see cref="Email"/>) require Argus engine
/// <c>&gt;= v3.1.1</c> (older engines return HTTP 422 and fail open with <c>http_422</c>).
/// </summary>
public enum ArgusChannel
{
    /// <summary>Text message.</summary>
    Sms,

    /// <summary>WhatsApp message.</summary>
    WhatsApp,

    /// <summary>Voice call.</summary>
    Voice,

    /// <summary>E-mail.</summary>
    Email,

    /// <summary>Deprecated surface channel.</summary>
    [Obsolete("Surface channels are deprecated; omit Channel for login attempts or use an OTP delivery channel or CustomChannel.")]
    Web,

    /// <summary>Deprecated surface channel.</summary>
    [Obsolete("Surface channels are deprecated; omit Channel for login attempts or use an OTP delivery channel or CustomChannel.")]
    Mobile,

    /// <summary>Telegram message.</summary>
    Telegram,

    /// <summary>Viber message.</summary>
    Viber,

    /// <summary>Flash call verification.</summary>
    FlashCall,

    /// <summary>Push notification.</summary>
    Push,

    /// <summary>RCS message.</summary>
    Rcs,

    /// <summary>LINE message.</summary>
    Line,

    /// <summary>Zalo message.</summary>
    Zalo,

    /// <summary>WeChat message.</summary>
    WeChat,

    /// <summary>KakaoTalk message.</summary>
    KakaoTalk,
}

/// <summary>The outcome of an app attestation.</summary>
public enum AttestationStatus
{
    /// <summary>There was no attestation.</summary>
    None,

    /// <summary>The attestation is valid.</summary>
    Pass,

    /// <summary>The attestation is not valid.</summary>
    Fail,
}

/// <summary>The service that issued an app attestation.</summary>
public enum AttestationProvider
{
    /// <summary>Apple App Attest.</summary>
    AppAttest,

    /// <summary>Google Play Integrity.</summary>
    PlayIntegrity,

    /// <summary>Firebase App Check.</summary>
    FirebaseAppCheck,

    /// <summary>Anything else.</summary>
    Custom,
}

/// <summary>An app attestation verdict that your backend already verified.</summary>
public sealed class ArgusAttestation
{
    /// <summary>The verdict.</summary>
    public AttestationStatus Status { get; set; }

    /// <summary>Who issued it.</summary>
    public AttestationProvider? Provider { get; set; }

    /// <summary>When the verdict was obtained.</summary>
    public DateTimeOffset? VerifiedAt { get; set; }
}

/// <summary>
/// Describes one event. Only <see cref="IpAddress"/> is required, but every identifier you add makes
/// the decision better.
/// </summary>
/// <remarks>
/// A malformed optional value, such as a broken JA4, is left out of the request: it costs that
/// signal, never the whole evaluation. <see cref="ToString"/> and <c>System.Text.Json</c>
/// serialization (including source-generated <see cref="JsonSerializerContext"/>s) mask
/// <see cref="IpAddress"/>, <see cref="PhoneNumber"/>, <see cref="AccountId"/>,
/// <see cref="DeviceId"/>, <see cref="IdempotencyKey"/>, invalid <see cref="CustomChannel"/> values,
/// and <see cref="Context"/> values so accidental structured <c>System.Text.Json</c> logging cannot
/// expose end-user data; deserializing an <see cref="EvaluateRequest"/> from JSON throws
/// <see cref="NotSupportedException"/> because redacted output cannot be round-tripped.
/// </remarks>
[JsonConverter(typeof(EvaluateRequestRedactingJsonConverter))]
public sealed class EvaluateRequest
{
    /// <summary>
    /// The end user's address, without a port. Behind a proxy, resolve it from a header your own proxy
    /// sets; the address of the connection would be the proxy.
    /// </summary>
    public string? IpAddress { get; set; }

    /// <summary>
    /// The phone number as typed. It is normalized and hashed locally and never sent.
    /// </summary>
    public string? PhoneNumber { get; set; }

    /// <summary>
    /// The ISO 3166-1 alpha-2 country of <see cref="PhoneNumber"/>, when known. It takes precedence
    /// over <see cref="ArgusClientOptions.DefaultCountryIso"/> for reading a national format. A
    /// country that follows from the number itself always wins.
    /// </summary>
    public string? PhoneCountryIso { get; set; }

    /// <summary>
    /// Optional ISO 3166-1 alpha-2 country of the business market or flow (for example <c>"ID"</c> or
    /// <c>"KZ"</c>) in multi-country applications. Strictly opt-in and never derived from
    /// <see cref="ArgusClientOptions.DefaultCountryIso"/> or <see cref="PhoneNumber"/>.
    /// Setting <c>market_country_iso</c> requires Argus engine <c>&gt;= v3.1.0</c>.
    /// </summary>
    public string? MarketCountryIso { get; set; }

    /// <summary>Your user id or login. It is hashed locally and never sent.</summary>
    public string? AccountId { get; set; }

    /// <summary>
    /// Identifies the app installation or device. It is hashed locally and never sent.
    /// </summary>
    public string? DeviceId { get; set; }

    /// <summary>
    /// Well-known OTP delivery channel. Ignored when <see cref="CustomChannel"/> is non-empty. Omit
    /// for login attempts.
    /// </summary>
    public ArgusChannel? Channel { get; set; }

    /// <summary>
    /// Custom lowercase delivery channel slug matching <c>^[a-z][a-z0-9_-]{1,31}$</c> (trimmed and
    /// ASCII-lowercased locally, for example <c>"vk"</c>, <c>"max"</c>, <c>"signal"</c> or
    /// <c>"telegram-gateway"</c>). Takes precedence over <see cref="Channel"/> when non-empty. If
    /// set to an invalid value, <c>channel</c> is omitted from the request and a warning is logged.
    /// Non-legacy channels (other than <c>sms</c>, <c>whatsapp</c>, <c>voice</c>, <c>email</c>)
    /// require Argus engine <c>&gt;= v3.1.1</c> (older engines return HTTP 422 and fail open with
    /// <c>http_422</c>).
    /// </summary>
    public string? CustomChannel { get; set; }

    /// <summary>The JA4 TLS fingerprint computed by your edge proxy.</summary>
    public string? Ja4 { get; set; }

    /// <summary>
    /// Optional universal lowercase key/value dimensions (<c>attributes.context</c>, max 16 pairs;
    /// for example <c>brand</c>, <c>locale</c>, <c>flow</c>, or <c>platform</c>). Keys and values
    /// are ASCII-trimmed and ASCII-lowercased locally; invalid or sensitive/PII entries are omitted
    /// without failing the evaluation or logging key names. Requires Argus engine <c>&gt;= v3.2.0</c>.
    /// </summary>
    public IDictionary<string, string?>? Context { get; set; }

    /// <summary>The app attestation verdict.</summary>
    public ArgusAttestation? Attestation { get; set; }

    /// <summary>
    /// Your correlation id, sent as it is when valid (at most 128 UTF-8 bytes, no control characters or
    /// lone surrogates); over-long or unsafe values are deterministically replaced with their unkeyed
    /// SHA-256 for wire safety only (never put personal data in it). Generated when empty.
    /// </summary>
    public string? EventId { get; set; }

    /// <summary>
    /// Makes a retry within 60 seconds return the same decision. Sent as it is (with
    /// <see cref="ArgusClientOptions.IdempotencyKeyPrefix"/> prepended) when it is printable ASCII of at
    /// most 128 bytes; over-long or unsafe values are deterministically replaced with
    /// <c>prefix + SHA-256</c> for header safety only (never put personal data in it).
    /// </summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>
    /// When it happened. Defaults to now. Argus rejects events more than five minutes away from its own
    /// clock.
    /// </summary>
    public DateTimeOffset? OccurredAt { get; set; }

    /// <summary>Describes the event with the identifiers and the IP address masked.</summary>
    /// <returns>The name and value of the main properties.</returns>
    public override string ToString() =>
        $"EvaluateRequest {{ IpAddress = {ArgusSdk.Mask(IpAddress)}, PhoneNumber = {ArgusSdk.Mask(PhoneNumber)}, "
        + $"PhoneCountryIso = {PhoneCountryIso}, MarketCountryIso = {MarketCountryIso}, AccountId = {ArgusSdk.Mask(AccountId)}, DeviceId = {ArgusSdk.Mask(DeviceId)}, "
        + $"Channel = {Channel}, CustomChannel = {SafeCustomChannel(CustomChannel)}, ContextCount = {Context?.Count ?? 0}, EventId = {EventId}, IdempotencyKey = {ArgusSdk.Mask(IdempotencyKey)}, OccurredAt = {OccurredAt:O} }}";

    private static string SafeCustomChannel(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : WireNames.ParseChannelSlug(value) ?? ArgusSdk.Redacted;
}
