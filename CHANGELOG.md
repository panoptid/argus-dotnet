# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and
this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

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

[1.0.0]: https://github.com/panoptid/argus-dotnet/releases/tag/v1.0.0
