# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and
this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [2.0.1] - 2026-12-30

### Fixed

- `StoreCircuitBreaker` no longer clears the failure streak or logs recovery when an
  in-flight success or half-open probe completes while the route circuit breaker is open
  (including when another process re-opened the breaker via a shared store or when a local
  HTTP 429 races with a probe success, guarded with a local open-generation counter and
  atomic conditional failure clearing), preserving single-probe half-open behaviour once
  the open period expires.
- `Redactor` now runs a linear-time keep-first pass for UUIDs, versioned entity hashes
  (`v<N>:<64-hex>`), and valid ISO 8601 dates/timestamps (validating month `01`–`12` and
  day `01`–`31`, including nanosecond precision and parenthesized forms such as
  `(2026-12-11.1)`) before phone-like masking so valid IDs, hashes, and timestamps are
  not partially redacted.
- `ResilientCircuitBreakerStore` and `StoreCircuitBreaker` now align with the other
  official SDKs by honoring valid shared open periods up to `1 h`
  (`BreakerOpenDuration` maximum) and clamping corrupt far-future remote `OpenUntil`
  timestamps to `1 h` once per raw value (without sliding forward on repeated reads),
  instead of discarding them.
- `DistributedCacheCircuitBreakerStore` now clamps far-future `openUntil` and `expires`
  timestamps (using `1 h` plus 1 min / 2 min skew slack without sliding forward on
  repeated reads) and saturates failure counts at `int.MaxValue` instead of overflowing.
- Updated `SECURITY.md` to list `2.x` as supported, corrected the other-4xx circuit
  breaker wording in `README.md`, and clarified XML documentation for `GetNetIntelAsync`
  per-route breaker isolation and unkeyed SHA-256 wire/header safety replacement on
  `EventId` and `IdempotencyKey`.

### Security

- `EvaluateAsync` now masks the request's end-user IP address (and its percent-encoded
  form) from transport errors, HTTP error titles, logs, and `ArgusException` messages,
  matching `GetNetIntelAsync` and `LookupAsync`.
- `Redactor` now masks standalone `arg_*` API key tokens (`arg_[A-Za-z0-9_-]{8,}`) in
  linear time even when they differ from the configured `ApiKey`.
- `argus-doctor` now redacts `base_url` (including any `arg_*` path segments or secrets)
  in text output, JSON reports, and failure messages while continuing to probe the raw
  configured endpoint URL.

## [2.0.0] - 2026-12-29

### Added

- `argus-doctor --no-network` flag to validate runtime, HMAC-SHA256 test vectors,
  `ARGUS_HMAC_SECRET` length, and endpoint URL without making network calls (always
  emits the skipped `network` check even when endpoint config validation fails).
- Single 250 ms retry for background outcome reports (`TryQueueEvent`) on transient
  transport errors while the events circuit breaker is closed (canceled on `Dispose()` so
  no post-dispose request or warning fires).

### Changed

- **Breaking (JSON serialization of `EvaluateRequest`):** `System.Text.Json`
  serialization of `EvaluateRequest` (both reflection-based and source-generated
  `JsonSerializerContext`s / Native AOT) now masks `IpAddress`, `PhoneNumber`,
  `AccountId`, `DeviceId`, `IdempotencyKey`, invalid `CustomChannel` values, and
  `Context` values so accidental structured `System.Text.Json` logging cannot expose
  end-user data; deserializing `EvaluateRequest` from JSON throws `NotSupportedException`.
  Internal HTTP wire serialization is unaffected.
- Exposed `EvaluateRequestRedactingJsonConverter`, `SecretJsonConverter`, and
  `ArgusVerdictJsonConverter` as `public` with `[EditorBrowsable(EditorBrowsableState.Never)]`
  so external source-generated `JsonSerializerContext`s can serialize `EvaluateRequest`,
  `ArgusClientOptions`, and `ArgusDecision` without compile errors, runtime failures, or
  unmasked secrets.
- **Breaking (`argus-doctor --json`):** Updated JSON output to canonical cross-SDK
  **schema v2**: added `schema_version` (`2`) and `sdk` (`"argus-dotnet"`), renamed
  `recommended_timeouts_ms.evaluate_timeout` to `recommended_timeouts_ms.eval_timeout`,
  and aligned `--no-network` check emission across SDKs. `latency_ms.keep_alive_p95` is
  populated by `argus-dotnet` when network probes run and is optional across SDKs in
  schema v2.
- `ArgusClient.DroppedEventCount` now includes post-queue background delivery failures
  (such as an open circuit breaker, non-202 response, or transport error after the retry)
  in addition to queue-full and disposed refusals. Blank/whitespace `DecisionId` reports
  are skipped before queue and drop accounting.
- Aligned `ArgusClientOptions.NetIntelTimeout` default to `1 s` (previously `500 ms`) to
  match the other official SDKs.
- Unnormalizable phone numbers in `EvaluateRequest` now log at throttled `Warning` level
  (at most once per minute, then `Debug`) instead of unthrottled `Debug`.

### Fixed

- `StoreCircuitBreaker` and `ResilientCircuitBreakerStore` now honor the caller's
  `CancellationToken` in `AcquireAsync`/`LoadAsync`, mirror failures and valid open state
  into process memory even while a shared store is healthy (ignoring shared open periods
  longer than the breaker's maximum honored duration so stale/corrupt entries cannot hide
  a valid local open period), and stop starting new shared store operations while at least
  8 abandoned in-flight operations are still running (`MaxAbandonedStoreOps`, a soft cap
  matching `argus-go`) to prevent sustained thread-pool exhaustion under a hung
  distributed cache.

### Security

- Fixed external source-generated `System.Text.Json` serialization (`JsonSerializerContext`)
  of `ArgusClientOptions` so `ApiKey` and `HmacSecret` are masked (previously
  `SecretJsonConverter` was `internal` and ignored by external source generators).
- `Redactor` now strips ANSI/CSI/OSC escape sequences (in linear time, avoiding
  catastrophic backtracking on hostile 8-bit OSC input), non-whitespace control
  characters, and Unicode format (`Cf`) characters (including Bidi overrides), walks
  `AggregateException.InnerExceptions` recursively with ancestor-based cycle and depth
  guards in `Vet`, and masks phone-like sequences inside `MaskSecrets`.
- `GetNetIntelAsync` and `LookupAsync` now mask the target end-user IP address (and its
  percent-encoded form) from transport errors, HTTP error titles, logs, and
  `ArgusException` messages.
- `argus-doctor` now sanitizes server-supplied strings (including ASN `Organization` and
  error details) before writing to JSON reports or `Console.Out`.
- Aligned `SECURITY.md` with organization policy (`security@panoptid.online`, private
  reporting only without public-issue fallback, and 48-hour acknowledgement SLA).

## [1.5.0] - 2026-12-27

### Added

- `ArgusClientOptions.BreakerMisconfigurationThreshold` (default `2`, clamped to `1..1000`):
  consecutive `401`, `403` or `404` responses required to open a route's circuit breaker.
- `ArgusClientOptions.BreakerMaxRetryAfter` (default `30 s`, clamped to `1 s..5 min` and
  validated at startup by `AddArgusClient`): caps how long an HTTP `429` `Retry-After`
  header can keep a route's circuit breaker open.

### Changed

- Circuit breakers are now isolated per route (`evaluate`, `events` and `netintel`), with
  route-scoped shared store keys (`argus:breaker:<hash>:<route>`), so an outage, rate
  limit or success on `/v1/events` or `/v1/netintel/{ip}` never opens or resets the
  `/v1/evaluate` breaker.
- Default HTTP `429` `Retry-After` cap lowered from 5 minutes to 30 seconds (configurable
  via `BreakerMaxRetryAfter`), and misconfiguration (`401`/`403`/`404`) now requires 2
  consecutive hits by default before opening a route's breaker (a rejected half-open probe
  still re-opens immediately).
- Phone country-table contract parity test now reads the language-neutral
  `ARGUS_DIAL_CODES_JSON` fixture instead of a server source file.

## [1.4.0] - 2026-12-22

### Added

- `EvaluateRequest.Context` (`IDictionary<string, string?>?`) for optional universal
  lowercase client dimensions (`attributes.context`, max 16 pairs). Locally sorts raw keys
  ordinally, ASCII-trims/lowercases, drops invalid or sensitive/PII entries without logging
  key names, omits empty `context`/`attributes` (including in NativeAOT `WireJson`), and
  formats `ContextCount` in `ToString()`. Requires Argus engine `>= v3.2.0`.

## [1.3.0] - 2026-12-22

### Added

- Expanded `ArgusChannel` with OTP delivery channels (`Telegram`, `Viber`, `FlashCall`,
  `Push`, `Rcs`, `Line`, `Zalo`, `WeChat`, `KakaoTalk`).
- `EvaluateRequest.CustomChannel` for any local or custom delivery channel slug matching
  `^[a-z][a-z0-9_-]{1,31}$` (trimmed and ASCII-lowercased locally), taking precedence over
  `Channel` when non-empty. Invalid values omit `channel` and log a warning. Non-legacy
  channels (other than `sms`, `whatsapp`, `voice`, `email`) require Argus engine
  `>= v3.1.1` (older engines return HTTP `422` and fail open with `http_422`).

### Deprecated

- `ArgusChannel.Web` and `ArgusChannel.Mobile` are marked `[Obsolete]`; omit `Channel`
  for login attempts or use an OTP delivery channel or `CustomChannel`.

## [1.2.1] - 2026-12-21

### Added

- Multi-country (`MarketCountryIso`) code example in the README.

## [1.2.0] - 2026-12-21

### Added

- `EvaluateRequest.MarketCountryIso` (normalized uppercase ISO 3166-1 alpha-2, strictly
  opt-in and never derived from `ArgusClientOptions.DefaultCountryIso` or `PhoneNumber`).
  Setting `market_country_iso` requires Argus engine `>= v3.1.0`.

## [1.1.0] - 2026-12-21

### Fixed

- An `HttpClient` of your own whose handler ignores the cancellation token, blocks its
  thread or never ends the response body can no longer hold an evaluation, an outcome
  report, the half-open probe or `DisposeAsync` beyond the timeout. A response that arrives
  too late is disposed.
- `ArgusHttpHandler.Create` applies the limits of the client: `ConnectTimeout` never
  exceeds `EvaluateTimeout`, and an out-of-range value is clamped.
- A shared `ICircuitBreakerStore` that is down is left alone for 5 seconds after a failure
  instead of being waited for on every call. Meanwhile the breaker counts in process
  memory, so Argus and the store failing together still open it, and what it counted
  meanwhile still counts in this process once the store answers again. A store operation that blocks its thread no longer
  delays the call, and a busy thread pool is not taken for a store failure.
- Recording the outcome of a call in a slow store no longer delays the result.
  `FlushAsync` waits for it, `DisposeAsync` for at most one second.
- The breaker opens when the failure count passes the threshold without hitting it
  exactly, as with concurrent failures in a non-atomic store or an open period that was
  lost; calls that were in flight when it opened do not extend it.
- On .NET Framework a request whose kept-alive connection was closed by the server is
  repeated once, as on .NET 8: the `IOException` or `WebException` is now found anywhere in
  the chain of inner exceptions.
- `phone_prefix` always leaves the last four digits out, and is omitted when fewer than two
  digits would remain.

### Changed

- With `DefaultCountryIso`, `DefaultPhoneNormalizer` no longer reads digits without `+` or
  `00` with the calling code of another country: `(202) 555-0100` in the US became `+20…`,
  Egypt. A national number of a country with a fixed length (the North American plan,
  Russia, Kazakhstan, India, Spain and ~25 others — aligned with the Go and PHP SDKs) is
  completed with its calling code; anything else that is neither trunk-prefixed nor led
  by the country's own code is refused. Such numbers get a different `phone_hash`; the
  old one belonged to a number in another country. Without a default country nothing
  changes.
- `AddArgusClient` builds the client when the host starts, so a missing `IDistributedCache`
  for `AddArgusDistributedCircuitBreaker` stops the start with a message that says what to
  register. `Panoptid.Argus.DependencyInjection` now depends on
  `Microsoft.Extensions.Hosting.Abstractions`.
- Validation at start refuses a time span outside its range, 20 ms to 10 s for the timeouts
  and 1 s to 1 h for `BreakerOpenDuration`. In a configuration file `"300"` is 300 days.
- The release workflow builds, tests and packs in a job without publishing permissions;
  only the publish job may request an OIDC token, and it publishes only commits on
  `master`, with exactly the packages the build job made.

### Added

- `ArgusClient.DroppedEventCount`, the number of outcome reports `TryQueueEvent` dropped.
  The warning about a drop is logged at most once a minute for each cause, the others at
  the debug level.

### Security

- Log records mask phone numbers written with spaces, dashes or brackets, not only
  runs of digits.
- `EvaluateRequest.ToString()` masks the IP address as well.

## [1.0.0] - 2026-12-20

First public release of `Panoptid.Argus`, `Panoptid.Argus.DependencyInjection` and
`Panoptid.Argus.Doctor`.

### Added

- `ArgusClient` and `IArgusClient` for `POST /v1/evaluate`, `POST /v1/events`,
  `GET /v1/netintel/{ip}`, `GET /lookup/{ip}` and `GET /healthz`, with typed requests and
  results. Targets `netstandard2.0` and `net8.0`; no dependencies on .NET 8 and newer,
  compatible with trimming and native AOT.
- Fail-open contract: evaluations and outcome reports never throw and never outlast their
  timeout or the caller's `CancellationToken`. The cause is available in
  `ArgusDecision.FailOpenReason` and `ArgusDecision.Error`.
- Local HMAC-SHA256 hashing of phone numbers, account ids and device ids
  (`EntityHasher`) with published golden vectors.
- Phone normalizer without dependencies: international and `00` prefixes, national trunk
  prefixes, and the digits of Arabic, Persian, Devanagari, Bengali, Thai, Lao, Myanmar,
  Khmer and full-width keyboards. `IPhoneNormalizer` plugs in another one.
- `PhoneNumbers.GetCountryIso`, identical to the resolution on the Argus server.
- Circuit breaker shared by evaluations, outcome reports and `GetNetIntelAsync`, with a
  single half-open probe per process. It opens immediately, with an error record, on 401,
  403 and 404, and honours `Retry-After` on 429. `ICircuitBreaker` replaces it,
  `ICircuitBreakerStore` shares its state between processes.
- `TryQueueEvent`, `FlushAsync` and `DisposeAsync` for outcome reports off the request
  path.
- `AddArgusClient` for ASP.NET Core and the Generic Host: `IHttpClientFactory`, options
  validated at start-up, `ILogger`, and `AddArgusDistributedCircuitBreaker` for
  `IDistributedCache`.
- Keep-alive HTTP/2 connection pool that detects dead connections and keeps a connection
  whose handshake finished too late for the request that started it. An outcome report, or
  an evaluation with an idempotency key, is repeated once when the server closed its
  connection.
- `argus-doctor` command: health check, latency of cold and pooled connections with a
  timeout recommendation, API key check, HMAC test vectors and clock skew check.

### Security

- HTTPS is mandatory except for loopback addresses, TLS 1.2 is the minimum on .NET 8 and
  newer, and redirects are never followed.
- Secrets are masked when `ArgusClientOptions` is printed, logged or encoded as JSON. Log
  records contain no secret, phone number, account id, device id or response body.
- IP addresses are validated before they are placed in a URL. Unsafe or over-long
  `Idempotency-Key` and `event_id` values are replaced by their SHA-256.
- Responses longer than 1 MiB are refused.

[Unreleased]: https://github.com/panoptid/argus-dotnet/compare/v2.0.1...HEAD
[2.0.1]: https://github.com/panoptid/argus-dotnet/compare/v2.0.0...v2.0.1
[2.0.0]: https://github.com/panoptid/argus-dotnet/compare/v1.5.0...v2.0.0
[1.5.0]: https://github.com/panoptid/argus-dotnet/compare/v1.4.0...v1.5.0
[1.4.0]: https://github.com/panoptid/argus-dotnet/compare/v1.3.0...v1.4.0
[1.3.0]: https://github.com/panoptid/argus-dotnet/compare/v1.2.1...v1.3.0
[1.2.1]: https://github.com/panoptid/argus-dotnet/compare/v1.2.0...v1.2.1
[1.2.0]: https://github.com/panoptid/argus-dotnet/compare/v1.1.0...v1.2.0
[1.1.0]: https://github.com/panoptid/argus-dotnet/compare/v1.0.0...v1.1.0
[1.0.0]: https://github.com/panoptid/argus-dotnet/releases/tag/v1.0.0
