using System.Threading;
using System.Threading.Tasks;

namespace Panoptid.Argus;

/// <summary>
/// The client for PanoptID Argus, a real-time antifraud API for OTP and login flows. Ask before you
/// send a one-time password or accept a login, enforce the answer, and report what happened
/// afterwards.
/// </summary>
/// <remarks>
/// <para>
/// <b>Evaluations and event reports never throw.</b> When Argus gives no usable answer the verdict is
/// <see cref="ArgusVerdict.Allow"/>, with <see cref="ArgusDecision.FailOpen"/> set and the cause in
/// <see cref="ArgusDecision.FailOpenReason"/> and <see cref="ArgusDecision.Error"/>. That includes a
/// canceled <see cref="CancellationToken"/>. No call lasts longer than its timeout.
/// </para>
/// <para>
/// Phone numbers, account ids and device ids never leave the process: Argus receives a key-versioned
/// HMAC-SHA256 of each (see <see cref="EntityHasher"/>) and a phone prefix of at most seven digits.
/// </para>
/// <para>
/// Implementations are safe for concurrent use. Create one per process and share it.
/// </para>
/// </remarks>
public interface IArgusClient
{
    /// <summary>
    /// Asks whether an OTP may be sent. Call it before handing the message to your SMS, WhatsApp, voice
    /// or e-mail gateway.
    /// </summary>
    /// <param name="request">The event.</param>
    /// <param name="cancellationToken">Ends the call early, with the verdict to allow.</param>
    /// <returns>The decision. The task never fails.</returns>
    Task<ArgusDecision> EvaluateOtpSendAsync(EvaluateRequest request, CancellationToken cancellationToken = default);

    /// <summary>Asks whether a login attempt may proceed.</summary>
    /// <param name="request">The event.</param>
    /// <param name="cancellationToken">Ends the call early, with the verdict to allow.</param>
    /// <returns>The decision. The task never fails.</returns>
    Task<ArgusDecision> EvaluateLoginAttemptAsync(EvaluateRequest request, CancellationToken cancellationToken = default);

    /// <summary>Sends an event to <c>POST /v1/evaluate</c>.</summary>
    /// <param name="eventType">What is being evaluated.</param>
    /// <param name="request">The event.</param>
    /// <param name="cancellationToken">Ends the call early, with the verdict to allow.</param>
    /// <returns>The decision. The task never fails.</returns>
    Task<ArgusDecision> EvaluateAsync(EvaluateEventType eventType, EvaluateRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reports that the user entered the right code. Report it reliably: the share of codes that get
    /// verified is the strongest signal against SMS pumping.
    /// </summary>
    /// <param name="decisionId">
    /// The <see cref="ArgusDecision.DecisionId"/> of the evaluation. An empty one is skipped.
    /// </param>
    /// <param name="cancellationToken">Ends the call early.</param>
    /// <returns>What became of the report. The task never fails.</returns>
    Task<EventResult> SendOtpVerifyAsync(string? decisionId, CancellationToken cancellationToken = default);

    /// <summary>Reports that your gateway could not deliver the code.</summary>
    /// <param name="decisionId">
    /// The <see cref="ArgusDecision.DecisionId"/> of the evaluation. An empty one is skipped.
    /// </param>
    /// <param name="cancellationToken">Ends the call early.</param>
    /// <returns>What became of the report. The task never fails.</returns>
    Task<EventResult> SendOtpSendFailedAsync(string? decisionId, CancellationToken cancellationToken = default);

    /// <summary>Reports an accepted login.</summary>
    /// <param name="decisionId">
    /// The <see cref="ArgusDecision.DecisionId"/> of the evaluation. An empty one is skipped.
    /// </param>
    /// <param name="cancellationToken">Ends the call early.</param>
    /// <returns>What became of the report. The task never fails.</returns>
    Task<EventResult> SendLoginSucceededAsync(string? decisionId, CancellationToken cancellationToken = default);

    /// <summary>Reports a login refused for a wrong password or code.</summary>
    /// <param name="decisionId">
    /// The <see cref="ArgusDecision.DecisionId"/> of the evaluation. An empty one is skipped.
    /// </param>
    /// <param name="cancellationToken">Ends the call early.</param>
    /// <returns>What became of the report. The task never fails.</returns>
    Task<EventResult> SendLoginFailedAsync(string? decisionId, CancellationToken cancellationToken = default);

    /// <summary>Reports that an analyst confirmed the event was fraud.</summary>
    /// <param name="decisionId">
    /// The <see cref="ArgusDecision.DecisionId"/> of the evaluation. An empty one is skipped.
    /// </param>
    /// <param name="cancellationToken">Ends the call early.</param>
    /// <returns>What became of the report. The task never fails.</returns>
    Task<EventResult> SendFraudConfirmedAsync(string? decisionId, CancellationToken cancellationToken = default);

    /// <summary>Reports that a challenged or blocked user was legitimate.</summary>
    /// <param name="decisionId">
    /// The <see cref="ArgusDecision.DecisionId"/> of the evaluation. An empty one is skipped.
    /// </param>
    /// <param name="cancellationToken">Ends the call early.</param>
    /// <returns>What became of the report. The task never fails.</returns>
    Task<EventResult> SendFalsePositiveAsync(string? decisionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends an event to <c>POST /v1/events</c> and waits for the answer, at most
    /// <see cref="ArgusClientOptions.EventsTimeout"/>. Use <see cref="TryQueueEvent"/> on a request
    /// path.
    /// </summary>
    /// <param name="outcome">What happened.</param>
    /// <param name="cancellationToken">Ends the call early.</param>
    /// <returns>What became of the report. The task never fails.</returns>
    Task<EventResult> SendEventAsync(OutcomeEvent outcome, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends an event in the background, so that the user does not wait for it. The report does not
    /// depend on the request that caused it: it goes on after the response has been sent.
    /// </summary>
    /// <remarks>
    /// It never blocks and never throws. A report that fails with a transport error is retried once
    /// after 250 ms while the events circuit breaker is closed. Reports with a blank
    /// <see cref="OutcomeEvent.DecisionId"/> are skipped immediately without consuming a queue slot.
    /// Call <see cref="FlushAsync"/>, or dispose the client asynchronously, before the process exits;
    /// otherwise reports in flight are lost.
    /// </remarks>
    /// <param name="outcome">What happened.</param>
    /// <returns>
    /// <see langword="false"/> when nothing was queued: the client is disabled or disposed,
    /// <see cref="OutcomeEvent.DecisionId"/> is blank, or
    /// <see cref="ArgusClientOptions.MaxBackgroundEvents"/> reports are in flight already.
    /// </returns>
    bool TryQueueEvent(OutcomeEvent outcome);

    /// <summary>
    /// Waits until the reports queued so far with <see cref="TryQueueEvent"/> are delivered or given up.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting. The reports go on.</param>
    /// <returns>A task that ends with the last report.</returns>
    /// <exception cref="System.OperationCanceledException">The token was canceled first.</exception>
    Task FlushAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns IP intelligence from <c>GET /v1/netintel/{ip}</c>. Private addresses are answered, with
    /// <c>private_ip</c> in <see cref="NetIntel.DegradedSignals"/>.
    /// </summary>
    /// <remarks>
    /// The call uses its own per-route circuit breaker (<c>netintel</c>), isolated from evaluations and
    /// outcome reports.
    /// </remarks>
    /// <param name="ipAddress">An IPv4 or IPv6 address.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What Argus knows about the address.</returns>
    /// <exception cref="ArgusException">There is no usable answer.</exception>
    /// <exception cref="System.OperationCanceledException">The token was canceled.</exception>
    Task<NetIntel> GetNetIntelAsync(string ipAddress, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the geolocation of a public address from <c>GET /lookup/{ip}</c>. The route is public:
    /// the API key is not sent.
    /// </summary>
    /// <remarks>The call is independent of the circuit breaker, in both directions.</remarks>
    /// <param name="ipAddress">A public IPv4 or IPv6 address.</param>
    /// <param name="options">The language and the extent of the answer.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The geolocation record.</returns>
    /// <exception cref="ArgusException">
    /// There is no usable answer. <see cref="ArgusException.StatusCode"/> is 404 for an address without
    /// a record and 400 for a private one.
    /// </exception>
    /// <exception cref="System.OperationCanceledException">The token was canceled.</exception>
    Task<LookupResult> LookupAsync(string ipAddress, LookupOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks <c>GET /healthz</c> whether the endpoint is ready. The API key is not sent and the circuit
    /// breaker is not involved, so the answer says nothing about either.
    /// </summary>
    /// <param name="cancellationToken">Ends the check early.</param>
    /// <returns>The state of the endpoint. The task never fails.</returns>
    Task<ArgusHealth> HealthCheckAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Converts a phone number to strict E.164 with the configured <see cref="IPhoneNormalizer"/>.
    /// </summary>
    /// <param name="phoneNumber">The number as typed.</param>
    /// <param name="countryIso">
    /// The country of a number in national format. When empty,
    /// <see cref="ArgusClientOptions.DefaultCountryIso"/> applies.
    /// </param>
    /// <returns>The number, or <see langword="null"/> when it cannot be read.</returns>
    string? NormalizePhone(string? phoneNumber, string? countryIso = null);
}
