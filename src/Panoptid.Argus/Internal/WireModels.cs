using System;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Panoptid.Argus;

/// <summary>
/// The body of POST /v1/evaluate. Argus rejects unknown fields, and every optional group is omitted
/// when it is empty.
/// </summary>
internal sealed class EvaluateBody
{
    [JsonPropertyName("event_id")]
    public string EventId { get; set; } = string.Empty;

    [JsonPropertyName("event_type")]
    public string EventType { get; set; } = string.Empty;

    [JsonPropertyName("occurred_at")]
    public string OccurredAt { get; set; } = string.Empty;

    [JsonPropertyName("ip")]
    public string Ip { get; set; } = string.Empty;

    [JsonPropertyName("entities")]
    public EntitiesBody? Entities { get; set; }

    [JsonPropertyName("attributes")]
    public AttributesBody? Attributes { get; set; }

    [JsonPropertyName("signals")]
    public SignalsBody? Signals { get; set; }
}

internal sealed class EntitiesBody
{
    [JsonPropertyName("phone_hash")]
    public string? PhoneHash { get; set; }

    [JsonPropertyName("account_hash")]
    public string? AccountHash { get; set; }

    [JsonPropertyName("device_hash")]
    public string? DeviceHash { get; set; }

    [JsonIgnore]
    public bool IsEmpty => PhoneHash is null && AccountHash is null && DeviceHash is null;
}

internal sealed class AttributesBody
{
    [JsonPropertyName("phone_country_iso")]
    public string? PhoneCountryIso { get; set; }

    [JsonPropertyName("market_country_iso")]
    public string? MarketCountryIso { get; set; }

    [JsonPropertyName("phone_prefix")]
    public string? PhonePrefix { get; set; }

    [JsonPropertyName("channel")]
    public string? Channel { get; set; }

    [JsonPropertyName("context")]
    public Dictionary<string, string>? Context { get; set; }

    [JsonIgnore]
    public bool IsEmpty => PhoneCountryIso is null && MarketCountryIso is null && PhonePrefix is null && Channel is null && Context is null;
}

internal sealed class SignalsBody
{
    [JsonPropertyName("ja4")]
    public string? Ja4 { get; set; }

    [JsonPropertyName("attestation")]
    public AttestationBody? Attestation { get; set; }

    [JsonIgnore]
    public bool IsEmpty => Ja4 is null && Attestation is null;
}

internal sealed class AttestationBody
{
    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("provider")]
    public string? Provider { get; set; }

    [JsonPropertyName("verified_at")]
    public string? VerifiedAt { get; set; }
}

/// <summary>
/// The response of POST /v1/evaluate. Verdicts are texts here, so that one this version does not know
/// can be told apart from a response that is not from Argus.
/// </summary>
internal sealed class EvaluateAnswer
{
    [JsonPropertyName("decision_id")]
    public string? DecisionId { get; set; }

    [JsonPropertyName("decision")]
    public string? Decision { get; set; }

    [JsonPropertyName("ruleset_version")]
    public string? RulesetVersion { get; set; }

    [JsonPropertyName("reasons")]
    public List<string>? Reasons { get; set; }

    [JsonPropertyName("shadow")]
    public ShadowAnswer? Shadow { get; set; }

    [JsonPropertyName("degraded")]
    public bool Degraded { get; set; }

    [JsonPropertyName("degraded_components")]
    public List<string>? DegradedComponents { get; set; }

    [JsonPropertyName("degraded_signals")]
    public List<string>? DegradedSignals { get; set; }

    [JsonPropertyName("enrichment")]
    public ArgusEnrichment? Enrichment { get; set; }

    /// <summary>Converts the response, or returns null when the verdict is not known.</summary>
    public ArgusDecision? ToDecision() => WireNames.ParseVerdict(Decision) is not { } verdict ? null : new ArgusDecision
    {
        DecisionId = DecisionId,
        Verdict = verdict,
        RulesetVersion = RulesetVersion,
        Reasons = OrEmpty(Reasons),
        Shadow = new ArgusShadow
        {
            Verdict = WireNames.ParseVerdict(Shadow?.Decision),
            MatchedRules = Shadow?.MatchedRules?.ConvertAll(rule => new ArgusMatchedRule
            {
                RuleId = rule?.RuleId,
                Action = WireNames.ParseVerdict(rule?.Action),
                ReasonCode = rule?.ReasonCode,
            }) ?? (IReadOnlyList<ArgusMatchedRule>)Array.Empty<ArgusMatchedRule>(),
        },
        Degraded = Degraded,
        DegradedComponents = OrEmpty(DegradedComponents),
        DegradedSignals = OrEmpty(DegradedSignals),
        Enrichment = Enrichment ?? new ArgusEnrichment(),
    };

    private static IReadOnlyList<string> OrEmpty(List<string>? list) => list ?? (IReadOnlyList<string>)Array.Empty<string>();
}

internal sealed class ShadowAnswer
{
    [JsonPropertyName("decision")]
    public string? Decision { get; set; }

    [JsonPropertyName("matched_rules")]
    public List<MatchedRuleAnswer?>? MatchedRules { get; set; }
}

internal sealed class MatchedRuleAnswer
{
    [JsonPropertyName("rule_id")]
    public string? RuleId { get; set; }

    [JsonPropertyName("action")]
    public string? Action { get; set; }

    [JsonPropertyName("reason_code")]
    public string? ReasonCode { get; set; }
}

/// <summary>The body of POST /v1/events.</summary>
internal sealed class EventBody
{
    [JsonPropertyName("decision_id")]
    public string DecisionId { get; set; } = string.Empty;

    [JsonPropertyName("event_type")]
    public string EventType { get; set; } = string.Empty;

    [JsonPropertyName("occurred_at")]
    public string OccurredAt { get; set; } = string.Empty;
}

/// <summary>The response of POST /v1/events.</summary>
internal sealed class EventAnswer
{
    [JsonPropertyName("accepted")]
    public bool? Accepted { get; set; }

    [JsonPropertyName("deduplicated")]
    public bool Deduplicated { get; set; }
}

/// <summary>Generated at compile time, so that the SDK works with trimming and native AOT.</summary>
[JsonSerializable(typeof(EvaluateBody))]
[JsonSerializable(typeof(EvaluateAnswer))]
[JsonSerializable(typeof(EventBody))]
[JsonSerializable(typeof(EventAnswer))]
[JsonSerializable(typeof(NetIntel))]
[JsonSerializable(typeof(LookupResult))]
[JsonSerializable(typeof(ArgusProblem))]
internal sealed partial class WireJson : JsonSerializerContext
{
    /// <summary>
    /// The context to use. The relaxed encoder keeps "+62812" readable; the default one writes the
    /// plus sign as an escape sequence, which only matters inside HTML.
    /// </summary>
    public static WireJson Instance { get; } = new(new JsonSerializerOptions
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}
