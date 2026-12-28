using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Panoptid.Argus;

/// <summary>A verdict.</summary>
[JsonConverter(typeof(ArgusVerdictJsonConverter))]
public enum ArgusVerdict
{
    /// <summary>The event may proceed.</summary>
    Allow,

    /// <summary>The user should prove something first, for example with a CAPTCHA.</summary>
    Challenge,

    /// <summary>The event must be refused.</summary>
    Block,
}

/// <summary>
/// The answer to an evaluation. It can be stored as JSON next to the OTP or session it belongs to.
/// </summary>
public sealed class ArgusDecision
{
    /// <summary>
    /// Links event reports to this decision. Keep it until you have reported one. It is
    /// <see langword="null"/> when failing open.
    /// </summary>
    [JsonPropertyName("decision_id")]
    public string? DecisionId { get; set; }

    /// <summary>The verdict, and the only property to enforce.</summary>
    [JsonPropertyName("decision")]
    public ArgusVerdict Verdict { get; set; }

    /// <summary>Identifies the rules that decided.</summary>
    [JsonPropertyName("ruleset_version")]
    public string? RulesetVersion { get; set; }

    /// <summary>The reason codes of the rules that decided.</summary>
    [JsonPropertyName("reasons")]
    public IReadOnlyList<string> Reasons { get; set; } = Array.Empty<string>();

    /// <summary>What rules in shadow mode would have done. Informational only.</summary>
    [JsonPropertyName("shadow")]
    public ArgusShadow Shadow { get; set; } = new();

    /// <summary>The decision was made with reduced accuracy.</summary>
    [JsonPropertyName("degraded")]
    public bool Degraded { get; set; }

    /// <summary>The parts of Argus that were not available, for example <c>state_store</c>.</summary>
    [JsonPropertyName("degraded_components")]
    public IReadOnlyList<string> DegradedComponents { get; set; } = Array.Empty<string>();

    /// <summary>The signals that were missing or stale, for example <c>ja4_absent</c>.</summary>
    [JsonPropertyName("degraded_signals")]
    public IReadOnlyList<string> DegradedSignals { get; set; } = Array.Empty<string>();

    /// <summary>What Argus knows about the IP address.</summary>
    [JsonPropertyName("enrichment")]
    public ArgusEnrichment Enrichment { get; set; } = new();

    /// <summary>
    /// Argus gave no usable answer and the SDK allowed the event by itself.
    /// </summary>
    [JsonPropertyName("fail_open")]
    public bool FailOpen { get; set; }

    /// <summary>
    /// The cause of <see cref="FailOpen"/>, one of <see cref="ArgusReasons"/>, suitable as a metric
    /// label.
    /// </summary>
    [JsonPropertyName("fail_open_reason")]
    public string? FailOpenReason { get; set; }

    /// <summary>
    /// The detailed cause. It is <see langword="null"/> unless <see cref="FailOpen"/> is set.
    /// </summary>
    [JsonIgnore]
    public ArgusException? Error { get; set; }

    /// <summary>The event may proceed.</summary>
    [JsonIgnore]
    public bool IsAllowed => Verdict == ArgusVerdict.Allow;

    /// <summary>The user should prove something first, for example with a CAPTCHA.</summary>
    [JsonIgnore]
    public bool IsChallenged => Verdict == ArgusVerdict.Challenge;

    /// <summary>The event must be refused.</summary>
    [JsonIgnore]
    public bool IsBlocked => Verdict == ArgusVerdict.Block;

    /// <summary>Describes the decision.</summary>
    /// <returns>The main properties.</returns>
    public override string ToString() =>
        $"ArgusDecision {{ Verdict = {Verdict}, DecisionId = {DecisionId}, Reasons = [{string.Join(", ", Reasons)}], "
        + $"Degraded = {Degraded}, FailOpen = {FailOpen}, FailOpenReason = {FailOpenReason} }}";

    internal static ArgusDecision FailedOpen(ArgusException error) => new()
    {
        Verdict = ArgusVerdict.Allow,
        Degraded = true,
        FailOpen = true,
        FailOpenReason = error.Reason,
        Error = error,
    };
}

/// <summary>The result of the rules that run without being enforced.</summary>
public sealed class ArgusShadow
{
    /// <summary>
    /// What those rules would have decided. It is <see langword="null"/> when failing open.
    /// </summary>
    [JsonPropertyName("decision")]
    public ArgusVerdict? Verdict { get; set; }

    /// <summary>The rules that matched.</summary>
    [JsonPropertyName("matched_rules")]
    public IReadOnlyList<ArgusMatchedRule> MatchedRules { get; set; } = Array.Empty<ArgusMatchedRule>();
}

/// <summary>A single rule that matched in shadow mode.</summary>
public sealed class ArgusMatchedRule
{
    /// <summary>The id of the rule.</summary>
    [JsonPropertyName("rule_id")]
    public string? RuleId { get; set; }

    /// <summary>
    /// What the rule asks for. It is <see langword="null"/> when this version of the SDK does not know
    /// the action.
    /// </summary>
    [JsonPropertyName("action")]
    public ArgusVerdict? Action { get; set; }

    /// <summary>The reason code of the rule.</summary>
    [JsonPropertyName("reason_code")]
    public string? ReasonCode { get; set; }
}

/// <summary>Summarizes what Argus knows about the IP address of an event.</summary>
public sealed class ArgusEnrichment
{
    /// <summary>The ISO 3166-1 alpha-2 country of the address.</summary>
    [JsonPropertyName("ip_country_iso")]
    public string? IpCountryIso { get; set; }

    /// <summary>The number of the autonomous system that announces the address.</summary>
    [JsonPropertyName("asn")]
    public long Asn { get; set; }

    /// <summary>The kind of network, for example <c>hosting</c>.</summary>
    [JsonPropertyName("net_type")]
    public string? NetType { get; set; }

    /// <summary>The address is a Tor exit.</summary>
    [JsonPropertyName("is_tor")]
    public bool IsTor { get; set; }
}

/// <summary>Uses the names of the API: <c>allow</c>, <c>challenge</c> and <c>block</c>.</summary>
/// <remarks>
/// Public only so that source-generated <see cref="JsonSerializerContext"/>s of other assemblies can
/// use it.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ArgusVerdictJsonConverter : JsonConverter<ArgusVerdict>
{
    /// <inheritdoc/>
    public override ArgusVerdict Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        WireNames.ParseVerdict(reader.GetString()) ?? throw new JsonException("Unknown verdict.");

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, ArgusVerdict value, JsonSerializerOptions options) =>
        writer.WriteStringValue(WireNames.Of(value));
}
