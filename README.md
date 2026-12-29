# PanoptID Argus .NET SDK

[![CI](https://github.com/panoptid/argus-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/panoptid/argus-dotnet/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Panoptid.Argus.svg)](https://www.nuget.org/packages/Panoptid.Argus)
[![.NET 8+ and netstandard2.0](https://img.shields.io/badge/.NET-8%2B%20%7C%20netstandard2.0-512BD4.svg)](#installation)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/panoptid/argus-dotnet/blob/master/LICENSE)

The official .NET client for **PanoptID Argus**, a real-time antifraud API for OTP and
login flows. Before you send an SMS code or accept a login, you ask Argus; it answers
`allow`, `challenge` or `block`. Afterwards you report what happened (the code was
verified, the login failed), and that feedback is what makes SMS pumping and credential
stuffing visible.

```text
your service                              Argus
   |  1. EvaluateOtpSendAsync(ip, phone)    |
   |--------------------------------------->|   hashes only, never the phone number
   |        allow | challenge | block       |
   |<---------------------------------------|
   |  2. send the OTP (or not)              |
   |  3. SendOtpVerifyAsync(decision id)    |
   |--------------------------------------->|
```

- **Fails open, always.** A timeout, an outage or a rejected key never stops your user:
  the decision is `Allow`, and the cause is in the result and in the log.
- **Private by construction.** Phone numbers, account ids and device ids are hashed with
  HMAC-SHA256 in your process. Argus receives the hashes and a short phone prefix.
- **Circuit breaker.** During an outage a handful of requests wait for a timeout, not
  every one of them.
- **No dependencies on .NET 8 and newer.** On netstandard2.0 only `System.Text.Json`.
- **Fits ASP.NET Core.** `IHttpClientFactory`, `IOptions`, `ILogger` and
  `IDistributedCache` through a separate package. Trimming and native AOT are supported.
- **`argus-doctor`**, a command that tells you which timeouts fit your server.

## Contents

- [Installation](#installation)
- [Quick start: ASP.NET Core](#quick-start-aspnet-core)
- [Quick start: OTP](#quick-start-otp)
- [Quick start: login](#quick-start-login)
- [IP intelligence](#ip-intelligence)
- [Configuration](#configuration)
- [Timeouts](#timeouts)
- [When Argus gives no answer](#when-argus-gives-no-answer)
- [Privacy and hashing](#privacy-and-hashing)
- [Phone numbers](#phone-numbers)
- [argus-doctor](#argus-doctor)
- [Testing your integration](#testing-your-integration)
- [.NET Framework and netstandard2.0](#net-framework-and-netstandard20)
- [Versioning, contributing, security, license](#versioning-contributing-security-license)

## Installation

```bash
dotnet add package Panoptid.Argus.DependencyInjection   # ASP.NET Core, worker services
dotnet add package Panoptid.Argus                       # everything else
dotnet tool install --global Panoptid.Argus.Doctor      # the argus-doctor command
```

| Package | Targets | Contents |
|---|---|---|
| `Panoptid.Argus` | `netstandard2.0`, `net8.0` | The client |
| `Panoptid.Argus.DependencyInjection` | `netstandard2.0`, `net8.0` | `AddArgusClient()`; brings `Panoptid.Argus` along |
| `Panoptid.Argus.Doctor` | .NET 8 or newer | [`argus-doctor`](#argus-doctor) |

You need an API key from PanoptID and an HMAC secret that you generate yourself and
keep:

```bash
openssl rand -hex 32
```

## Quick start: ASP.NET Core

```csharp
builder.Services.AddOptions<ArgusClientOptions>().BindConfiguration("Argus");
builder.Services.AddArgusClient();
```

```json
{
  "Argus": {
    "DefaultCountryIso": "ID",
    "EvaluateTimeout": "00:00:00.500"
  }
}
```

Supply the two secrets outside of `appsettings.json`, for example as the environment
variables `Argus__ApiKey` and `Argus__HmacSecret` or with `dotnet user-secrets`. The
options are validated and the client is built when the application starts, so a mistake
stops the start, not a user. That includes a time span outside its range: in a
configuration file a bare `"300"` is 300 days, so write `"00:00:00.300"`.

Inject `IArgusClient`, a singleton:

```csharp
app.MapPost("/otp", async (OtpForm form, HttpContext http, IArgusClient argus) =>
{
    var decision = await argus.EvaluateOtpSendAsync(
        new EvaluateRequest
        {
            IpAddress = http.Connection.RemoteIpAddress?.ToString(), // see the note below
            PhoneNumber = form.Phone,
            Channel = ArgusChannel.Sms,
        },
        http.RequestAborted);

    return decision.IsBlocked
        ? Results.StatusCode(StatusCodes.Status429TooManyRequests)
        : Results.Ok(); // send the code
});
```

> **Pass the end user's IP address.** Behind a load balancer `RemoteIpAddress` is the
> balancer's address until you enable the
> [forwarded headers middleware](https://learn.microsoft.com/aspnet/core/host-and-deploy/proxy-load-balancer):
>
> ```csharp
> builder.Services.Configure<ForwardedHeadersOptions>(options =>
> {
>     options.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
>     options.KnownProxies.Add(IPAddress.Parse("192.0.2.10")); // your own proxy, nobody else
> });
> app.UseForwardedHeaders();
> ```
>
> Never read `X-Forwarded-For` yourself: a client can send one. An IPv4-mapped address
> such as `::ffff:203.0.113.42` is fine; an address with a port is refused, with
> `FailOpenReason` `invalid_ip`.

`AddArgusClient` returns an `IHttpClientBuilder`, in case the connection needs a handler
of your own. A logger, an `IPhoneNormalizer`, an `ICircuitBreaker` or an
`ICircuitBreakerStore` registered in the container is used automatically.

## Quick start: OTP

Without a container, create one client per process and share it. It owns the connection
pool and the circuit breaker, and is safe for concurrent use.

```csharp
using Panoptid.Argus;

await using var argus = new ArgusClient(new ArgusClientOptions
{
    ApiKey = Environment.GetEnvironmentVariable("ARGUS_API_KEY") ?? "",
    HmacSecret = Environment.GetEnvironmentVariable("ARGUS_HMAC_SECRET") ?? "",
    DefaultCountryIso = "ID", // optional: reads 0812... as +62812...
}); // throws ArgusConfigurationException, the only exception you need to expect
```

Ask before you send the code:

```csharp
var decision = await argus.EvaluateOtpSendAsync(
    new EvaluateRequest
    {
        IpAddress = clientIp,   // the end user's address
        PhoneNumber = phone,    // hashed locally, never sent
        DeviceId = deviceId,    // optional, hashed locally, never sent
        Channel = ArgusChannel.Sms,
    },
    cancellationToken);

switch (decision.Verdict)
{
    case ArgusVerdict.Block:
        return TooManyRequests();
    case ArgusVerdict.Challenge:
        return AskForCaptcha(); // then send the code
}

// Send the OTP and store decision.DecisionId next to it.
```

Report what happened. The share of codes that get verified is the strongest signal
against SMS pumping, so report **every** successful verification:

```csharp
argus.TryQueueEvent(new OutcomeEvent(OutcomeType.OtpVerify, storedDecisionId));
```

`TryQueueEvent` returns at once and reports in the background. A background report that
fails with a transient transport error is retried once after 250 ms while the events
circuit breaker is closed. Reports with a blank `DecisionId` (the normal consequence of a
fail-open decision) are skipped immediately without consuming a queue slot. Disposing the
client with `DisposeAsync`, which the container does when the application stops, delivers
the reports in flight; `FlushAsync` waits for them earlier. A short-lived process, such as
a console job or a function, must await one of them before it exits.

When `MaxBackgroundEvents` reports are in flight, or the client is disposed, `TryQueueEvent`
returns `false` and drops the report. `DroppedEventCount` counts every background outcome
report that never reached Argus — both queue-full/disposed refusals and post-queue
delivery failures (such as an open circuit breaker, non-202 response, or transport error
after the retry), excluding blank `DecisionId` calls — for your metrics; queue refusal
warnings are logged at most once a minute.

To wait for the result, as in a queue worker, use `SendOtpVerifyAsync`,
`SendOtpSendFailedAsync` or `SendEventAsync`. All of them accept the missing decision id
of a fail-open decision, and skip it.

Set `IdempotencyKey` on the request if your own endpoint may be retried: for 60 seconds Argus
answers a repeated key with the same decision when the payload matches. Reuse a key **only**
for network retries of the exact same attempt — generate a fresh key for every new user click,
resend, or delivery-channel cascade step (reusing a key with different attributes returns HTTP
`409 Conflict` and fails open).

### Delivery channels

`ArgusChannel` covers common OTP delivery channels: `Sms`, `WhatsApp`, `Voice`, `Email`,
`Telegram`, `Viber`, `FlashCall`, `Push`, `Rcs`, `Line`, `Zalo`, `WeChat`, and `KakaoTalk`.

For any other local messenger or custom delivery channel, set `EvaluateRequest.CustomChannel`
to a slug matching `^[a-z][a-z0-9_-]{1,31}$` (trimmed and ASCII-lowercased locally, for
example `"vk"`, `"max"`, `"signal"`, or `"telegram-gateway"`):

```csharp
var decision = await argus.EvaluateOtpSendAsync(
    new EvaluateRequest
    {
        IpAddress = clientIp,
        PhoneNumber = phone,
        CustomChannel = "telegram-gateway",
    },
    cancellationToken);
```

When `CustomChannel` is non-empty, it takes precedence over `Channel`. An invalid
`CustomChannel` is dropped with a warning log and omits `channel` from the request without
failing the evaluation.

Non-legacy channels (anything other than `Sms`, `WhatsApp`, `Voice`, `Email`) require
Argus engine `>= v3.1.1`; older engine versions reject them with HTTP `422` and the SDK
fails open (`http_422`), leaving protection off for those requests.

## Quick start: login

```csharp
var decision = await argus.EvaluateLoginAttemptAsync(
    new EvaluateRequest
    {
        IpAddress = clientIp,
        AccountId = login, // hashed locally, never sent
        Ja4 = ja4,         // optional: the TLS fingerprint from your own proxy
    },
    cancellationToken);
if (decision.IsBlocked)
{
    return TooManyRequests();
}

if (CheckPassword(login, password))
{
    await argus.SendLoginSucceededAsync(decision.DecisionId);
}
else
{
    await argus.SendLoginFailedAsync(decision.DecisionId);
}
```

When you learn the truth later, tell Argus: `SendFraudConfirmedAsync` for confirmed
fraud, `SendFalsePositiveAsync` for a legitimate user who was challenged or blocked.

## IP intelligence

`GetNetIntelAsync` and `LookupAsync` are ordinary .NET methods: they throw an
`ArgusException` when there is no answer, and `OperationCanceledException` when your token
is canceled.

```csharp
var intel = await argus.GetNetIntelAsync("203.0.113.42");
if (intel.NetType?.Kind == "hosting")
{
    // a data centre address, unusual for a person
}
```

`LookupAsync` reads the public geolocation record. It sends no API key:

```csharp
try
{
    var record = await argus.LookupAsync("198.51.100.10", new LookupOptions { Locale = "de" });
    Console.WriteLine(record.City?.Name);
}
catch (ArgusException e) when (e.StatusCode == 404)
{
    // no record for this address
}
```

`HealthCheckAsync` asks `/healthz` and never throws. It suits a health page, not a check
before every call: the circuit breaker does that job.

## Configuration

Only `ApiKey` and `HmacSecret` are required. A value that is zero or negative takes its
default.

| Property | Default | Meaning |
|---|---|---|
| `BaseUrl` | `https://api.panoptid.online` | HTTPS only; `http://` is accepted for loopback |
| `ApiKey` | | Bearer token of your application |
| `HmacSecret` | | Keys the hashing of identifiers, used byte for byte |
| `HmacKeyVersion` | `v1` | Label of the secret: `v1`, `v2`, ... |
| `DefaultCountryIso` | none | Country of phone numbers typed in national format |
| `PhonePrefixDigits` | `5` | Digits of `phone_prefix`, 2 to 7 |
| `ConnectTimeout` | 300 ms | DNS, TCP and TLS together, at most `EvaluateTimeout` |
| `EvaluateTimeout` | 500 ms | One whole evaluation |
| `EventsTimeout` | 1 s | One whole outcome report |
| `NetIntelTimeout` | 1 s | One `GetNetIntelAsync`, `LookupAsync` or `HealthCheckAsync` call |
| `BreakerFailureThreshold` | `5` | Consecutive failures that open a route's circuit breaker |
| `BreakerOpenDuration` | 15 s | How long a route's breaker stays open |
| `BreakerMisconfigurationThreshold` | `2` | Consecutive 401, 403 or 404 responses that open a route's breaker |
| `BreakerMaxRetryAfter` | 30 s | Maximum backoff for HTTP 429 `Retry-After`, 1 s to 5 min |
| `IdempotencyKeyPrefix` | none | Keeps applications that share an API key apart |
| `MaxBackgroundEvents` | `256` | Limit of queued outcome reports |
| `Disabled` | `false` | Allow everything without network access |

Timeouts are clamped to 20 ms to 10 s, `BreakerOpenDuration` to 1 s to 1 h and
`BreakerMaxRetryAfter` to 1 s to 5 min. `AddArgusClient` refuses a value outside these
ranges at start instead. A `CancellationToken` that is canceled earlier always wins.

`ArgusClientDependencies`, the second argument of the constructor, replaces collaborators:

| Property | Default |
|---|---|
| `HttpClient` | a tuned keep-alive HTTP/2 pool that honours `HTTPS_PROXY` |
| `Logger` | warnings and errors go to `System.Diagnostics.Trace` |
| `CircuitBreaker` | the built-in one |
| `CircuitBreakerStore` | process memory |
| `PhoneNormalizer` | `DefaultPhoneNormalizer` |
| `Clock` | the system clock |

If you bring your own `HttpClient`, build it on `ArgusHttpHandler.Create(options)`, which
applies the same limits to `ConnectTimeout`, or set `AllowAutoRedirect = false` yourself.
The SDK refuses an answer that came through a redirect, but it cannot stop a handler from
following one. Your handler cannot hold a call beyond its timeout either, even if it
ignores the cancellation token.

## Timeouts

A timeout that is too short is the most common integration mistake: every call fails open
and Argus protects nothing. Start from the region of your servers:

| Your servers | `ConnectTimeout` | `EvaluateTimeout` | `EventsTimeout` |
|---|---|---|---|
| Europe, CIS (defaults) | 300 ms | 500 ms | 1000 ms |
| South-East Asia, Latin America | 700 ms | 1000 ms | 2000 ms |

```csharp
builder.Services.AddArgusClient(options =>
{
    options.ConnectTimeout = TimeSpan.FromMilliseconds(700);
    options.EvaluateTimeout = TimeSpan.FromMilliseconds(1000);
    options.EventsTimeout = TimeSpan.FromMilliseconds(2000);
    options.NetIntelTimeout = TimeSpan.FromMilliseconds(1000);
});
```

A running service keeps its connection open, so a call costs about one round trip. A new
connection costs two or three more, for DNS, TCP and TLS. The defaults leave room for that
up to a round trip of about 70 ms; beyond it, the first request after a quiet period would
fail open. The connection it started is kept for the next one either way.

Do not guess: run [`argus-doctor`](#argus-doctor) on the production host.

## When Argus gives no answer

Evaluations and outcome reports never throw. Without a usable answer the verdict is
`Allow`, `FailOpen` is `true`, `FailOpenReason` is a stable string for your metrics, and
`Error` is the cause:

```csharp
if (decision.FailOpen)
{
    failOpenCounter.Add(1, new KeyValuePair<string, object?>("reason", decision.FailOpenReason));
}
if (decision.FailOpenReason == ArgusReasons.BreakerOpen)
{
    // for callers that want to apply rules of their own meanwhile
}
```

| `FailOpenReason` | Cause | Log level | Circuit breaker |
|---|---|---|---|
| `transport_error` | Timeout, connection or TLS failure | warning | counts as a failure |
| `http_503` and other 5xx | Argus is in trouble | warning | counts as a failure |
| `http_301` and other 3xx | Redirect refused, `BaseUrl` is wrong | warning | counts as a failure |
| `invalid_response` | Not an Argus response | warning | counts as a failure |
| `rate_limited` | 429 | warning | opens for `Retry-After`, 1 s to `BreakerMaxRetryAfter` (default 30 s) |
| `http_401`, `http_403`, `http_404` | Wrong API key or `BaseUrl` | **error** | opens after `BreakerMisconfigurationThreshold` consecutive hits (default 2) |
| `http_422` and other 4xx | Request rejected, e.g. the clock is off | error | resets failure streak and closes a half-open probe (endpoint is reachable; ignored while open) |
| `breaker_open` | Skipped while the breaker is open | warning, once per period | |
| `canceled` | Your token was canceled first | debug | no effect |
| `invalid_ip`, `invalid_event_type` | Nothing was sent | warning | no effect |
| `disabled` | `Disabled` is set | none | |
| `internal_error` | An unexpected exception was caught | error | no effect |

Alert on the error level: a wrong API key looks healthy from the outside, because
everything is allowed.

A token that is canceled after more than half of the configured timeout counts as a
`transport_error`. Otherwise an outage behind a short deadline of your own would never
open the breaker.

### The circuit breaker

Evaluations, outcome reports and `GetNetIntelAsync` each have their own isolated circuit
breaker, so an outage, rate limit or error on one route never opens or resets another
route's breaker. After `BreakerFailureThreshold` consecutive failures on a route (or
`BreakerMisconfigurationThreshold` consecutive 401/403/404 responses), calls on that route
fail open at once for `BreakerOpenDuration`. Then one request per process tests the route
while the others keep failing open. If it succeeds, that route's breaker closes.

When sharing state through `ICircuitBreakerStore`, each route uses its own key
(`evaluate`, `events`, `netintel`). Its state lives in process memory by default, which is
right for a long-lived service; an adapter for `IMemoryCache` would add nothing. For many
short-lived or small processes, share it through the `IDistributedCache` of the
application, for example Redis:

```csharp
builder.Services.AddStackExchangeRedisCache(options => options.Configuration = "localhost:6379");
builder.Services.AddArgusDistributedCircuitBreaker();
builder.Services.AddArgusClient();
```

`IDistributedCache` has no atomic counter, so failures that happen at the same instant may
count once and the breaker may open a little later. Implement `ICircuitBreakerStore` on
the native commands of your store if that matters.

A store that is down never stops an evaluation, nor the breaker. Each store operation may
take 50 ms at most, or a quarter of the shortest timeout when that is shorter. After a
failure the client leaves the store alone for 5 s and keeps counting in process memory, so
Argus and Redis failing together still open the breaker; what it counted meanwhile still
counts in this process when the store answers again. The outcome of a call is recorded in the background, after the
decision is returned; `FlushAsync` and `DisposeAsync` wait for it.

To replace the logic as well, register an `ICircuitBreaker`. It is asked before every call
and told the outcome after it:

```csharp
public sealed class KillSwitchBreaker(IFeatureFlags flags) : ICircuitBreaker
{
    public ValueTask<CircuitBreakerPermit> AcquireAsync(CancellationToken cancellationToken) =>
        new(flags.IsEnabled("argus") ? CircuitBreakerPermit.Allowed : CircuitBreakerPermit.Denied);

    public ValueTask ReportAsync(CircuitBreakerPermit permit, CircuitBreakerOutcome outcome) => default;
}
```

## Privacy and hashing

Phone numbers, account ids and device ids never leave your process. What Argus receives:

| You pass | Argus receives |
|---|---|
| `PhoneNumber` | `phone_hash`, the first `PhonePrefixDigits` digits, the country |
| `AccountId` | `account_hash` |
| `DeviceId` | `device_hash` |
| `IpAddress`, `Channel`, `CustomChannel`, `MarketCountryIso`, `Context`, `Ja4`, `Attestation` | as given, after normalization and validation |
| `EventId`, `IdempotencyKey` | as given: do not put personal data in them |

`phone_prefix` always leaves the last four digits out: a short number sends fewer digits,
and none when fewer than two would remain.

A hash is the key version, a colon and the lowercase hexadecimal HMAC-SHA256:

```text
v1:hex(HMAC-SHA256(secret, "phone:"   + E.164 number))
v1:hex(HMAC-SHA256(secret, "account:" + account id, trimmed, A-Z lower-cased))
v1:hex(HMAC-SHA256(secret, "device:"  + device id, trimmed))
```

Trimming removes space, tab, line feed, carriage return, NUL and vertical tab. That is
less than `string.Trim()` removes, and lower-casing is less than `ToLowerInvariant()`
does: use `EntityHasher` instead of writing it yourself.

Use these vectors to check another implementation. The secret is
`argus-example-hmac-secret-change-me`, the key version `v1`:

| Kind | Input | Hash |
|---|---|---|
| phone | `+12025550100` | `v1:06bf8ce17689765d9dde5877a7900c0b3206b4eec711bcad1ed93447e68e0ac5` |
| account | `user_42@example.com` | `v1:cd271772dee1fafb508a3abb967eae72dd6d4171d15cb573327a8a9849e5280a` |
| device | `dev-9f8e7d6c` | `v1:7dec0f52d9b95fb4ad69a735d617dea3776e6d5cb8b82d688014668d2cc80649` |

**Keep the secret stable.** Argus recognizes a phone number by its hash, so a new secret
starts every history from zero. If you must change it, raise `HmacKeyVersion` at the same
time. Every service that reports to the same Argus application needs the same secret.

**Logs** contain no secret, phone number, account id, device id, end-user IP address or
response body; a phone number in an error message is masked, also when it is written with
spaces, dashes or brackets, and ANSI escape sequences and Unicode format/Bidi override
characters are stripped. Printing, logging or encoding `ArgusClientOptions` with
`System.Text.Json` (both reflection and source-generated `JsonSerializerContext`s / Native
AOT) shows `***REDACTED***` in place of both secrets. `EvaluateRequest.ToString()` and
`System.Text.Json` serialization of `EvaluateRequest` (including source-generated
`JsonSerializerContext`s) mask `IpAddress`, `PhoneNumber`, `AccountId`, `DeviceId`,
`IdempotencyKey`, invalid `CustomChannel` values, and `Context` values so accidental
structured `System.Text.Json` logging cannot expose end-user data (deserializing
`EvaluateRequest` from JSON throws `NotSupportedException` because redacted output cannot
be round-tripped; internal wire serialization for HTTP requests is unaffected).
`AddArgusClient` also removes the request logging of `IHttpClientFactory`, which would
write IP addresses into the log.

## Phone numbers

The built-in normalizer turns what people type into E.164:

| Input | `DefaultCountryIso` | Result |
|---|---|---|
| `+1 (202) 555-0100` | any | `+12025550100` |
| `0012025550100` | any | `+12025550100` |
| `0812 0000 0000` | `ID` | `+6281200000000` |
| `8 900 000-00-00` | `RU` | `+79000000000` |
| `916 123 45 67` | `RU` | `+79161234567` |
| `(202) 555-0100` | `US` | `+12025550100` |
| `8123456789` | `ID` | refused, not Japan |

It also reads Arabic, Persian, Devanagari, Bengali, Thai, Lao, Myanmar, Khmer and
full-width digits. `PhoneCountryIso` on the request overrides `DefaultCountryIso` for one
call. Argus derives the country from the number itself whenever it can; the country you
state is sent only when the prefix is unknown.

For multi-country applications that serve several markets under one API key, set
`EvaluateRequest.MarketCountryIso` (ISO 3166-1 alpha-2, for example `"ID"` or `"KZ"`) to
report the business market/flow separately from the destination phone country:

```csharp
var decision = await argus.EvaluateOtpSendAsync(
    new EvaluateRequest
    {
        IpAddress = clientIp,
        PhoneNumber = phone,               // E.164, e.g. "+4915123456789"
        Channel = ArgusChannel.Sms,        // or ArgusChannel.WhatsApp, ArgusChannel.Telegram, or CustomChannel = "vk"
        MarketCountryIso = marketCountry,  // e.g. "ID" (the market/flow the user is registering in)
    },
    cancellationToken);
```

`MarketCountryIso` is strictly opt-in and never derived from `DefaultCountryIso` or
`PhoneNumber`. Setting `market_country_iso` requires Argus engine `>= v3.1.0`; older engines
reject unknown fields with HTTP 422 and the client fails open (`http_422`), so upgrade the
engine before setting it.

For additional universal client dimensions (for example `brand`, `locale`, `flow`, or
`platform`), set `EvaluateRequest.Context` (max 16 pairs; requires Argus engine `>= v3.2.0`):

```csharp
var decision = await argus.EvaluateOtpSendAsync(
    new EvaluateRequest
    {
        IpAddress = clientIp,
        PhoneNumber = phone,
        Channel = ArgusChannel.Sms,
        Context = new Dictionary<string, string?>
        {
            ["brand"] = "acme",
            ["locale"] = "en-us",
            ["flow"] = "signup",
        },
    },
    cancellationToken);
```

Keys and values are ASCII-trimmed and ASCII-lowercased locally; invalid or sensitive/PII
entries are omitted fail-open without logging key names, and `ToString()` logs only
`ContextCount`.

With `DefaultCountryIso`, digits without `+` or `00` are a number of that country: after
its trunk prefix, or with its own calling code in front. Where national numbers have one
length, in the North American plan, Russia, Kazakhstan, India, Spain and ~25 others, a number without
either is completed too. Anything else is refused rather than read with the calling code
of another country. Without `DefaultCountryIso` the digits are read as an international
number.

The normalizer knows trunk prefixes and these lengths, not numbering plans. If your users
type numbers in other formats, add the country code yourself or plug in a phone number
library as `IPhoneNormalizer`; if you have the E.164 number that you pass to your SMS
gateway, pass that one. A number that cannot be read costs only the phone signals, not the
evaluation.

## argus-doctor

Run it on the host that will run your service, before you go live:

```bash
dotnet tool install --global Panoptid.Argus.Doctor
export ARGUS_API_KEY=...
argus-doctor
```

It checks `/healthz`, measures new and pooled connections, recommends timeouts, checks the
API key with a read-only call, verifies the hashing test vectors and compares the clock
with the server's. Argus rejects evaluations from a clock that is more than five minutes
off.

A report from a host far away from the endpoint looks like this (the numbers are
illustrative):

```text
PanoptID Argus doctor (argus-dotnet 1.0.0)
Endpoint: https://api.panoptid.online

[ OK ] runtime      .NET 10.0.1 on linux-x64
[ OK ] hmac         All three HMAC-SHA256 test vectors match the specification.
[ OK ] hmac-secret  ARGUS_HMAC_SECRET is set (64 bytes).
[ OK ] config       The endpoint URL is acceptable.
[ OK ] health       /healthz answered 200 in 561 ms.
[ OK ] network      40 of 40 requests were answered over HTTP/2.0 and TLS 1.3.
[INFO] cold         New connection: DNS+TCP+TLS p50 364 ms, p95 380 ms; whole request p50 546 ms, p95 560 ms.
[INFO] keep-alive   Pooled connection: whole request p50 182 ms, p95 190 ms. This is what most calls of a running service cost.
[ OK ] api-key      API key accepted; /v1/netintel/203.0.113.42 answered.
[ OK ] clock        This host is 1 s ahead of the Argus clock; the limit is 300 s.

Recommended timeouts for this host:

    new ArgusClientOptions
    {
        ConnectTimeout = TimeSpan.FromMilliseconds(600),
        EvaluateTimeout = TimeSpan.FromMilliseconds(700),
        EventsTimeout = TimeSpan.FromMilliseconds(1400),
    }

Result: OK (0 failed, 0 warnings)
```

| Option | Environment | Meaning |
|---|---|---|
| `--base-url` | `ARGUS_BASE_URL` | Endpoint, default `https://api.panoptid.online` |
| `--api-key` | `ARGUS_API_KEY` | API key; prefer the environment, command lines are visible to other users |
| `--probe-ip` | | Address to look up, default `203.0.113.42`, which is reserved for documentation |
| `--samples` | | Measured requests per connection mode, 3 to 100, default 20 |
| `--no-network` | | Skip network, latency, API key and clock checks (validates runtime, HMAC vectors, secret length and base URL only) |
| `--json` | | Report as JSON (canonical schema v2: includes `schema_version: 2`, `sdk: "argus-dotnet"`, and `recommended_timeouts_ms.eval_timeout`) |
| `--version` | | Print the version |

`ARGUS_HMAC_SECRET` is checked for its length, if it is set; it is never sent. The exit
status is 0 when no check failed, 1 when one did and 2 on a usage error.

## Testing your integration

`IArgusClient` is an interface, and decisions can be created by hand:

```csharp
var decision = new ArgusDecision
{
    Verdict = ArgusVerdict.Block,
    DecisionId = "019400d6-5c00-7000-8000-000000000001",
};
```

With `Disabled = true` the real client needs no credentials and no network: every decision
is `Allow`, with `FailOpenReason` `disabled`. To test the other verdicts end to end, point
`BaseUrl` at a server on a loopback port, or replace the handler:

```csharp
services.AddArgusClient(options => options.ApiKey = options.HmacSecret = "test")
    .ConfigurePrimaryHttpMessageHandler(() => new MyStubHandler());
```

## .NET Framework and netstandard2.0

The netstandard2.0 build runs on .NET Framework 4.7.2 or newer, with the same behaviour
and these differences in the connection handling of the platform:

- `ConnectTimeout` has no effect; `EvaluateTimeout` still bounds the whole call.
- Connections use HTTP/1.1.
- TLS versions are those of the operating system.
- DNS changes are picked up according to `ServicePointManager.DnsRefreshTimeout` and
  `ServicePoint.ConnectionLeaseTimeout`.

## Versioning, contributing, security, license

The packages follow [semantic versioning](https://semver.org/); changes are listed in the
[changelog](https://github.com/panoptid/argus-dotnet/blob/master/CHANGELOG.md). Read
[CONTRIBUTING.md](https://github.com/panoptid/argus-dotnet/blob/master/CONTRIBUTING.md)
before you open a pull request and
[SECURITY.md](https://github.com/panoptid/argus-dotnet/blob/master/SECURITY.md) to report a
vulnerability. Released under the
[MIT License](https://github.com/panoptid/argus-dotnet/blob/master/LICENSE).
