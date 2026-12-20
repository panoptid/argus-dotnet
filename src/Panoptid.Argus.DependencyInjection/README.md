# Panoptid.Argus.DependencyInjection

Registers the [PanoptID Argus](https://github.com/panoptid/argus-dotnet) client, a
real-time antifraud API for OTP and login flows, with ASP.NET Core and the Generic Host.

```csharp
builder.Services.AddOptions<ArgusClientOptions>().BindConfiguration("Argus");
builder.Services.AddArgusClient();
```

Supply `Argus__ApiKey` and `Argus__HmacSecret` as environment variables or user secrets,
then inject `IArgusClient`:

```csharp
var decision = await argus.EvaluateOtpSendAsync(
    new EvaluateRequest { IpAddress = clientIp, PhoneNumber = phone, Channel = ArgusChannel.Sms },
    cancellationToken);
if (decision.IsBlocked)
{
    return Results.StatusCode(StatusCodes.Status429TooManyRequests);
}
```

What it sets up:

- `IArgusClient` as a singleton, with a long-lived handler from `IHttpClientFactory` that
  never follows redirects. The returned `IHttpClientBuilder` customizes it.
- Options validated, and the client built, when the application starts: a wrong setting,
  a time span such as `"300"` that means 300 days, or a missing `IDistributedCache` stops
  the start instead of failing requests.
- Log records through `ILogger`, in the category `Panoptid.Argus`, without secrets or
  identifiers.
- Queued outcome reports are delivered when the application stops.
- `AddArgusDistributedCircuitBreaker()` shares the circuit breaker between processes
  through the `IDistributedCache` of the application.

An `IPhoneNormalizer`, `ICircuitBreaker` or `ICircuitBreakerStore` registered in the
container is used automatically.

The [main documentation](https://github.com/panoptid/argus-dotnet#readme) covers
configuration, timeouts per region, fail-open behaviour and privacy.
