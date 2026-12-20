using System;

namespace Panoptid.Argus;

/// <summary>What happened after a decision.</summary>
public enum OutcomeType
{
    /// <summary>The user entered the right code (<c>otp.verify</c>).</summary>
    OtpVerify,

    /// <summary>Your gateway could not deliver the code (<c>otp.send_failed</c>).</summary>
    OtpSendFailed,

    /// <summary>The login was accepted (<c>auth.login_succeeded</c>).</summary>
    LoginSucceeded,

    /// <summary>The password or code was wrong (<c>auth.login_failed</c>).</summary>
    LoginFailed,

    /// <summary>An analyst confirmed fraud (<c>feedback.fraud_confirmed</c>).</summary>
    FraudConfirmed,

    /// <summary>
    /// A challenged or blocked user was legitimate (<c>feedback.false_positive</c>).
    /// </summary>
    FalsePositive,
}

/// <summary>Reports one outcome of an earlier decision.</summary>
public sealed class OutcomeEvent
{
    /// <summary>Creates an empty report.</summary>
    public OutcomeEvent()
    {
    }

    /// <summary>Creates a report.</summary>
    /// <param name="type">What happened.</param>
    /// <param name="decisionId">The <see cref="ArgusDecision.DecisionId"/> of the evaluation.</param>
    public OutcomeEvent(OutcomeType type, string? decisionId)
    {
        Type = type;
        DecisionId = decisionId;
    }

    /// <summary>What happened.</summary>
    public OutcomeType Type { get; set; }

    /// <summary>
    /// The <see cref="ArgusDecision.DecisionId"/> of the evaluation. An empty id, which is what a
    /// fail-open decision has, is accepted and skipped.
    /// </summary>
    public string? DecisionId { get; set; }

    /// <summary>
    /// When it happened. Defaults to now. Argus rejects outcomes more than 24 hours away from its own
    /// clock.
    /// </summary>
    public DateTimeOffset? OccurredAt { get; set; }
}

/// <summary>
/// Tells what became of an event report. It is safe to ignore: failures have been logged already.
/// </summary>
public sealed class EventResult
{
    /// <summary>Argus took the event.</summary>
    public bool Accepted { get; set; }

    /// <summary>Argus had this event already.</summary>
    public bool Deduplicated { get; set; }

    /// <summary>
    /// Nothing was sent: the client is disabled, the decision id is missing or malformed, or the
    /// circuit breaker is open.
    /// </summary>
    public bool Skipped { get; set; }

    /// <summary>
    /// The cause when the event was not delivered, one of <see cref="ArgusReasons"/>, suitable as a
    /// metric label.
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>The detailed cause when the event was not delivered.</summary>
    public ArgusException? Error { get; set; }

    /// <summary>Describes the result.</summary>
    /// <returns>The main properties.</returns>
    public override string ToString() =>
        $"EventResult {{ Accepted = {Accepted}, Deduplicated = {Deduplicated}, Skipped = {Skipped}, Reason = {Reason} }}";

    internal static EventResult Failed(ArgusException error, bool skipped = false) => new()
    {
        Skipped = skipped,
        Reason = error.Reason,
        Error = error,
    };
}
