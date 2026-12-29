using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Panoptid.Argus.Tests.Support;
using Xunit;

namespace Panoptid.Argus.Tests;

public sealed class CircuitBreakerTests
{
    private static readonly RequestDelegate Allow = StubServer.Reply(200, TestData.AllowBody);
    private static readonly RequestDelegate Fail = StubServer.Reply(503);
    private static readonly TimeSpan OpenDuration = ArgusClientOptions.DefaultBreakerOpenDuration;
    private static readonly TimeSpan TestStoreTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task It_opens_after_consecutive_failures_and_closes_again()
    {
        await using var f = await Fixture.StartAsync(Fail);
        for (var i = 0; i < 5; i++)
        {
            await f.ExpectAsync("http_503", reached: true);
        }
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        var decision = await f.EvaluateAsync();
        Assert.True(decision is { IsAllowed: true, Degraded: true, DecisionId: null });

        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "circuit breaker opened"));
        // Skipped calls are reported once per open period.
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "circuit breaker is open"));

        f.Clock.Advance(14);
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        f.Server.Respond(Allow);
        f.Clock.Advance(1);
        await f.ExpectAsync(null, reached: true);
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Information, "recovered"));
        await f.ExpectAsync(null, reached: true);

        // Closed for good: it takes the full threshold to open again.
        f.Server.Respond(Fail);
        for (var i = 0; i < 5; i++)
        {
            await f.ExpectAsync("http_503", reached: true);
        }
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
    }

    [Fact]
    public async Task Only_consecutive_failures_count()
    {
        await using var f = await Fixture.StartAsync(Fail, o => o.BreakerFailureThreshold = 2);
        for (var i = 0; i < 4; i++)
        {
            f.Server.Respond(Fail);
            await f.ExpectAsync("http_503", reached: true);
            f.Server.Respond(Allow);
            await f.ExpectAsync(null, reached: true);
        }
        // A rejected request proves that Argus is up.
        f.Server.Respond(Fail);
        await f.ExpectAsync("http_503", reached: true);
        f.Server.Respond(StubServer.Reply(422));
        await f.ExpectAsync("http_422", reached: true);
        f.Server.Respond(Fail);
        await f.ExpectAsync("http_503", reached: true);
        // Failures further apart than the window are unrelated.
        f.Clock.Advance(StoreCircuitBreaker.FailureWindow);
        await f.ExpectAsync("http_503", reached: true);
        await f.ExpectAsync("http_503", reached: true);
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
    }

    /// <summary>On a busy client a success often belongs to a call admitted before the failure it has to clear.</summary>
    [Fact]
    public async Task A_success_in_flight_clears_failures()
    {
        await using var f = await Fixture.StartAsync(Fail, o => o.BreakerFailureThreshold = 2);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Server.Respond(async context =>
        {
            arrived.SetResult();
            await release.Task;
            await Allow(context);
        });
        var slow = f.EvaluateAsync();
        await arrived.Task;

        f.Server.Respond(Fail);
        await f.ExpectAsync("http_503", reached: true);
        release.SetResult();
        Assert.False((await slow).FailOpen);
        await f.ExpectAsync("http_503", reached: true);
        await f.ExpectAsync("http_503", reached: true);
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
    }

    [Fact]
    public async Task In_flight_success_while_open_does_not_clear_failures()
    {
        await using var f = await Fixture.StartAsync(Fail, o => o.BreakerFailureThreshold = 3);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Server.Respond(async context =>
        {
            arrived.TrySetResult();
            await release.Task;
            await Allow(context);
        });
        var slow = f.EvaluateAsync();
        await arrived.Task;

        f.Server.Respond(Fail);
        for (var i = 0; i < 3; i++)
        {
            await f.ExpectAsync("http_503", reached: true);
        }
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);

        // An in-flight 200 completing while the breaker is open must not zero the failure streak.
        release.SetResult();
        Assert.False((await slow).FailOpen);

        f.Clock.Advance(OpenDuration - TimeSpan.FromSeconds(1));
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);

        // Once the open window expires, the breaker must be half-open: exactly one probe is sent,
        // and its failure re-opens the breaker immediately instead of needing threshold failures.
        var probeArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Server.Respond(async context =>
        {
            probeArrived.TrySetResult();
            await probeRelease.Task;
            await Fail(context);
        });
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        var probe = f.EvaluateAsync();
        await probeArrived.Task;

        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);

        probeRelease.SetResult();
        Assert.Equal("http_503", (await probe).FailOpenReason);
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);

        f.Server.Respond(Allow);
        f.Clock.Advance(OpenDuration);
        await f.ExpectAsync(null, reached: true);
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Information, "recovered"));
    }

    [Fact]
    public async Task Half_open_probe_success_while_reopened_by_concurrent_429_does_not_clear_failures()
    {
        await using var f = await Fixture.StartAsync(Fail, o => o.BreakerFailureThreshold = 3);
        var rateLimitedArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRateLimited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Server.Respond(async context =>
        {
            rateLimitedArrived.TrySetResult();
            await releaseRateLimited.Task;
            await StubServer.Reply(429, "", ("Retry-After", "30"))(context);
        });
        var rateLimited = f.EvaluateAsync();
        await rateLimitedArrived.Task;

        f.Server.Respond(Fail);
        for (var i = 0; i < 3; i++)
        {
            await f.ExpectAsync("http_503", reached: true);
        }
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);

        var probeArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Server.Respond(async context =>
        {
            probeArrived.TrySetResult();
            await releaseProbe.Task;
            await Allow(context);
        });
        f.Clock.Advance(OpenDuration);
        var probe = f.EvaluateAsync();
        await probeArrived.Task;

        // While the half-open probe is in flight, a concurrent 429 re-opens the breaker for 30 s.
        releaseRateLimited.SetResult();
        Assert.Equal(ArgusReasons.RateLimited, (await rateLimited).FailOpenReason);

        // The probe's 200 must not clear failures or log recovery while the breaker is open.
        releaseProbe.SetResult();
        Assert.False((await probe).FailOpen);
        Assert.Equal(0, f.Logs.Count(ArgusLogLevel.Information, "recovered"));

        f.Clock.Advance(29);
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);

        // Once Retry-After elapses, the breaker sends a single half-open probe.
        var nextProbeArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNextProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Server.Respond(async context =>
        {
            nextProbeArrived.TrySetResult();
            await releaseNextProbe.Task;
            await Allow(context);
        });
        f.Clock.Advance(1);
        var nextProbe = f.EvaluateAsync();
        await nextProbeArrived.Task;

        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);

        releaseNextProbe.SetResult();
        Assert.False((await nextProbe).FailOpen);
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Information, "recovered"));
        f.Server.Respond(Allow);
        await f.ExpectAsync(null, reached: true);
    }

    [Fact]
    public async Task Shared_store_probe_success_while_peer_reopened_by_429_does_not_clear_failures()
    {
        var clock = new TestClock();
        var store = new SharedStore(new InMemoryCircuitBreakerStore(() => clock.Now));
        await using var server = await StubServer.StartAsync(Fail);
        Fixture Client() => Fixture.Attach(server, clock, o => o.BreakerFailureThreshold = 2, d =>
        {
            d.CircuitBreakerStore = store;
            d.CircuitBreakerStoreTimeout = TestStoreTimeout;
        });
        await using var a = Client();
        await using var b = Client();

        for (var i = 0; i < 2; i++)
        {
            await a.ExpectAsync("http_503", reached: true);
            await a.Client.FlushAsync();
        }
        await a.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);

        var probeArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Respond(async context =>
        {
            probeArrived.TrySetResult();
            await releaseProbe.Task;
            await Allow(context);
        });
        clock.Advance(OpenDuration);
        var probeA = a.EvaluateAsync();
        await probeArrived.Task;

        // Peer B's half-open probe gets 429 Retry-After: 30 and re-opens the shared breaker.
        server.Respond(StubServer.Reply(429, "", ("Retry-After", "30")));
        await b.ExpectAsync(ArgusReasons.RateLimited, reached: true);
        await b.Client.FlushAsync();

        // Client A's in-flight probe completes with 200 and must not wipe out the shared failure count.
        releaseProbe.SetResult();
        Assert.False((await probeA).FailOpen);
        await a.Client.FlushAsync();
        Assert.Equal(0, a.Logs.Count(ArgusLogLevel.Information, "recovered"));

        clock.Advance(29);
        await a.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        await b.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);

        var nextProbeArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNextProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Respond(async context =>
        {
            nextProbeArrived.TrySetResult();
            await releaseNextProbe.Task;
            await Allow(context);
        });
        clock.Advance(1);
        var nextProbe = a.EvaluateAsync();
        await nextProbeArrived.Task;

        await a.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);

        releaseNextProbe.SetResult();
        Assert.False((await nextProbe).FailOpen);
        await a.Client.FlushAsync();
        Assert.Equal(1, a.Logs.Count(ArgusLogLevel.Information, "recovered"));
    }

    [Fact]
    public async Task A_failed_probe_opens_it_again()
    {
        await using var f = await OpenAsync();
        for (var i = 0; i < 3; i++)
        {
            f.Clock.Advance(OpenDuration);
            await f.ExpectAsync("http_503", reached: true);
            await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        }
    }

    [Fact]
    public async Task One_probe_is_sent_at_a_time()
    {
        await using var f = await OpenAsync();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Server.Respond(async context =>
        {
            arrived.TrySetResult();
            await release.Task;
            await Allow(context);
        });
        f.Clock.Advance(OpenDuration);

        var before = f.Server.RequestCount;
        var burst = Enumerable.Range(0, 50).Select(_ => Task.Run(f.EvaluateAsync)).ToArray();
        await arrived.Task;
        while (true)
        {
            var pending = burst.Where(task => !task.IsCompleted).ToArray();
            if (pending.Length <= 1)
            {
                break;
            }
            await Task.WhenAny(pending);
        }
        Assert.Equal(before + 1, f.Server.RequestCount);
        release.SetResult();
        var decisions = await Task.WhenAll(burst);
        Assert.Equal(1, decisions.Count(d => !d.FailOpen));
        Assert.Equal(49, decisions.Count(d => d.FailOpenReason == ArgusReasons.BreakerOpen));

        f.Server.Respond(Allow);
        await f.ExpectAsync(null, reached: true);
    }

    [Fact]
    public async Task An_abandoned_probe_frees_the_slot()
    {
        await using var f = await OpenAsync();
        f.Clock.Advance(OpenDuration);
        var decision = await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip }, new CancellationToken(true));
        Assert.Equal(ArgusReasons.Canceled, decision.FailOpenReason);
        f.Server.Respond(Allow);
        await f.ExpectAsync(null, reached: true);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    public async Task Misconfiguration_opens_after_consecutive_rejections(int status)
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(status));
        await f.ExpectAsync("http_" + status, reached: true);
        await f.ExpectAsync("http_" + status, reached: true);
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        Assert.Equal(2, f.Logs.Count(ArgusLogLevel.Error, "MISCONFIGURATION"));
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Error, "open_for="));
        f.Clock.Advance(OpenDuration);
        f.Server.Respond(Allow);
        await f.ExpectAsync(null, reached: true);
        await f.ExpectAsync(null, reached: true);

        // Closed again: a single rejection does not re-open it.
        f.Server.Respond(StubServer.Reply(status));
        await f.ExpectAsync("http_" + status, reached: true);
        await f.ExpectAsync("http_" + status, reached: true);
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
    }

    [Fact]
    public async Task A_stray_misconfiguration_never_opens_it()
    {
        await using var f = await Fixture.StartAsync(Allow);
        for (var i = 0; i < 3; i++)
        {
            f.Server.Respond(StubServer.Reply(403));
            await f.ExpectAsync("http_403", reached: true);
            f.Server.Respond(Allow);
            await f.ExpectAsync(null, reached: true);
        }
        // A non-misconfiguration 4xx also proves Argus is reachable and clears the streak.
        f.Server.Respond(StubServer.Reply(401));
        await f.ExpectAsync("http_401", reached: true);
        f.Server.Respond(StubServer.Reply(422));
        await f.ExpectAsync("http_422", reached: true);
        // Rejections further apart than the window are unrelated as well.
        f.Server.Respond(StubServer.Reply(403));
        await f.ExpectAsync("http_403", reached: true);
        f.Clock.Advance(StoreCircuitBreaker.FailureWindow);
        await f.ExpectAsync("http_403", reached: true);
        Assert.Equal(6, f.Logs.Count(ArgusLogLevel.Error, "MISCONFIGURATION"));
        Assert.Equal(0, f.Logs.Count(ArgusLogLevel.Error, "open_for="));
    }

    [Fact]
    public async Task Misconfiguration_threshold_is_configurable()
    {
        await using var immediate = await Fixture.StartAsync(StubServer.Reply(401), o => o.BreakerMisconfigurationThreshold = 1);
        await immediate.ExpectAsync("http_401", reached: true);
        await immediate.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);

        await using var three = await Fixture.StartAsync(StubServer.Reply(401), o => o.BreakerMisconfigurationThreshold = 3);
        await three.ExpectAsync("http_401", reached: true);
        three.Server.Respond(StubServer.Reply(403));
        await three.ExpectAsync("http_403", reached: true);
        three.Server.Respond(StubServer.Reply(404));
        await three.ExpectAsync("http_404", reached: true);
        await three.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
    }

    [Fact]
    public async Task A_rejected_probe_opens_it_again_immediately()
    {
        await using var f = await OpenAsync();
        f.Clock.Advance(OpenDuration);
        f.Server.Respond(StubServer.Reply(401));
        await f.ExpectAsync("http_401", reached: true);
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
    }

    [Theory]
    [InlineData("20", 20)]
    [InlineData("30", 30)]
    [InlineData("Sun, 20 Dec 2026 12:00:25 GMT", 25)]
    [InlineData("Sun, 20 Dec 2026 12:01:30 GMT", 30)] // capped at default 30 s
    [InlineData("", 1)]
    [InlineData("0", 1)]
    [InlineData("-5", 1)]
    [InlineData("soon", 1)]
    [InlineData("Sun, 20 Dec 2026 11:00:00 GMT", 1)] // in the past
    [InlineData("90", 30)] // above default cap
    [InlineData("86400", 30)] // absurdly long
    [InlineData("99999999999999999999", 1)]
    public async Task Retry_after_is_honoured(string header, int seconds)
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(429, "", ("Retry-After", header)));
        await f.ExpectAsync(ArgusReasons.RateLimited, reached: true);
        f.Server.Respond(Allow);
        f.Clock.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        f.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await f.ExpectAsync(null, reached: true);
    }

    [Theory]
    [InlineData("90", 120, 90)] // configured cap allows 90 s
    [InlineData("86400", 120, 120)] // configured cap bounds absurdly long value
    [InlineData("86400", 3600, 300)] // hard cap is 5 min
    public async Task Retry_after_cap_is_configurable(string header, int capSeconds, int expectedSeconds)
    {
        await using var f = await Fixture.StartAsync(
            StubServer.Reply(429, "", ("Retry-After", header)),
            o => o.BreakerMaxRetryAfter = TimeSpan.FromSeconds(capSeconds));
        await f.ExpectAsync(ArgusReasons.RateLimited, reached: true);
        f.Server.Respond(Allow);
        f.Clock.Advance(TimeSpan.FromSeconds(expectedSeconds) - TimeSpan.FromMilliseconds(1));
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        f.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await f.ExpectAsync(null, reached: true);
    }

    [Fact]
    public async Task An_open_period_is_never_shortened()
    {
        var clock = new TestClock();
        var store = new InMemoryCircuitBreakerStore(() => clock.Now);
        await CheckStoreAsync(store, clock);
    }

    internal static async Task CheckStoreAsync(ICircuitBreakerStore store, TestClock clock)
    {
        Task Open(TimeSpan period) =>
            store.OpenAsync("k", new CircuitBreakerState(5, clock.Now + period), period + TimeSpan.FromMinutes(1), default).AsTask();

        Assert.Equal(1, await store.AddFailureAsync("k", TimeSpan.FromMinutes(1), default));
        Assert.Equal(2, await store.AddFailureAsync("k", TimeSpan.FromMinutes(1), default));
        await store.ClearFailuresAsync("k", default);
        Assert.Equal(default, await store.LoadAsync("k", default));

        await Open(TimeSpan.FromMinutes(5));
        await Open(TimeSpan.FromSeconds(15));
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.True((await store.LoadAsync("k", default)).OpenUntil > clock.Now);
        await store.ClearFailuresAsync("k", default);
        var state = await store.LoadAsync("k", default);
        Assert.Equal(0, state.Failures);
        Assert.True(state.OpenUntil > clock.Now, "clearing failures must not close an open breaker");
        Assert.Equal(default, await store.LoadAsync("other", default));
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(default, await store.LoadAsync("k", default));
    }

    /// <summary>
    /// Healthy outcome reports and NetIntel calls must not reset the failure streak of evaluations,
    /// and an outage on one route must never open another route's breaker.
    /// </summary>
    [Fact]
    public async Task Evaluations_events_and_netintel_have_isolated_breakers()
    {
        await using var f = await Fixture.StartAsync(context => context.Request.Path.Value switch
        {
            "/v1/evaluate" => Fail(context),
            "/v1/events" => StubServer.Reply(202, TestData.AcceptedBody)(context),
            _ => StubServer.Reply(200, $$"""{"ip":"{{TestData.Ip}}"}""")(context),
        });
        for (var i = 0; i < 5; i++)
        {
            await f.ExpectAsync("http_503", reached: true);
            Assert.True((await f.Client.SendOtpVerifyAsync(TestData.DecisionId)).Accepted);
            Assert.Equal(TestData.Ip, (await f.Client.GetNetIntelAsync(TestData.Ip)).Ip);
        }
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "without reaching Argus op=evaluate"));
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "circuit breaker is open, failing open op=evaluate"));
        Assert.True((await f.Client.SendOtpVerifyAsync(TestData.DecisionId)).Accepted);
        Assert.Equal(TestData.Ip, (await f.Client.GetNetIntelAsync(TestData.Ip)).Ip);

        await using var eventsDown = await Fixture.StartAsync(Fail);
        for (var i = 0; i < 5; i++)
        {
            var result = await eventsDown.Client.SendOtpVerifyAsync(TestData.DecisionId);
            Assert.Equal(("http_503", false), (result.Reason, result.Skipped));
        }
        var skipped = await eventsDown.Client.SendOtpVerifyAsync(TestData.DecisionId);
        Assert.Equal((ArgusReasons.BreakerOpen, true), (skipped.Reason, skipped.Skipped));
        Assert.Equal(1, eventsDown.Logs.Count(ArgusLogLevel.Warning, "without reaching Argus op=events"));
        Assert.Equal(1, eventsDown.Logs.Count(ArgusLogLevel.Warning, "circuit breaker is open, failing open op=events"));
        await eventsDown.ExpectAsync("http_503", reached: true);
        Assert.Equal("http_503", (await Assert.ThrowsAsync<ArgusException>(() => eventsDown.Client.GetNetIntelAsync(TestData.Ip))).Reason);

        await using var netIntelDown = await Fixture.StartAsync(Fail);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal("http_503", (await Assert.ThrowsAsync<ArgusException>(() => netIntelDown.Client.GetNetIntelAsync(TestData.Ip))).Reason);
        }
        Assert.Equal(ArgusReasons.BreakerOpen, (await Assert.ThrowsAsync<ArgusException>(() => netIntelDown.Client.GetNetIntelAsync(TestData.Ip))).Reason);
        Assert.Equal(1, netIntelDown.Logs.Count(ArgusLogLevel.Warning, "without reaching Argus op=netintel"));
        Assert.Equal(1, netIntelDown.Logs.Count(ArgusLogLevel.Warning, "circuit breaker is open, failing open op=netintel"));
        await netIntelDown.ExpectAsync("http_503", reached: true);
        Assert.Equal("http_503", (await netIntelDown.Client.SendOtpVerifyAsync(TestData.DecisionId)).Reason);
    }

    [Fact]
    public async Task Rate_limits_and_misconfigurations_are_isolated_per_route()
    {
        // A 429 or 404 on /v1/netintel or /v1/events never opens /v1/evaluate.
        await using var f = await Fixture.StartAsync(context => context.Request.Path.Value switch
        {
            "/v1/evaluate" => Allow(context),
            "/v1/events" => StubServer.Reply(429, "", ("Retry-After", "30"))(context),
            _ => StubServer.Reply(404)(context),
        });
        Assert.Equal(ArgusReasons.RateLimited, (await f.Client.SendOtpVerifyAsync(TestData.DecisionId)).Reason);
        Assert.Equal(ArgusReasons.BreakerOpen, (await f.Client.SendOtpVerifyAsync(TestData.DecisionId)).Reason);

        Assert.Equal("http_404", (await Assert.ThrowsAsync<ArgusException>(() => f.Client.GetNetIntelAsync(TestData.Ip))).Reason);
        Assert.Equal("http_404", (await Assert.ThrowsAsync<ArgusException>(() => f.Client.GetNetIntelAsync(TestData.Ip))).Reason);
        Assert.Equal(ArgusReasons.BreakerOpen, (await Assert.ThrowsAsync<ArgusException>(() => f.Client.GetNetIntelAsync(TestData.Ip))).Reason);

        await f.ExpectAsync(null, reached: true);

        // A 429 on /v1/netintel never opens /v1/evaluate either.
        await using var g = await Fixture.StartAsync(context => context.Request.Path.Value switch
        {
            "/v1/evaluate" => Allow(context),
            "/v1/events" => StubServer.Reply(404)(context),
            _ => StubServer.Reply(429, "", ("Retry-After", "30"))(context),
        });
        Assert.Equal(ArgusReasons.RateLimited, (await Assert.ThrowsAsync<ArgusException>(() => g.Client.GetNetIntelAsync(TestData.Ip))).Reason);
        Assert.Equal(ArgusReasons.BreakerOpen, (await Assert.ThrowsAsync<ArgusException>(() => g.Client.GetNetIntelAsync(TestData.Ip))).Reason);
        Assert.Equal("http_404", (await g.Client.SendOtpVerifyAsync(TestData.DecisionId)).Reason);
        Assert.Equal("http_404", (await g.Client.SendOtpVerifyAsync(TestData.DecisionId)).Reason);
        Assert.Equal(ArgusReasons.BreakerOpen, (await g.Client.SendOtpVerifyAsync(TestData.DecisionId)).Reason);
        await g.ExpectAsync(null, reached: true);

        // A 202 on /v1/events never resets /v1/evaluate's rejection streak, and a 401 on
        // /v1/netintel never counts toward /v1/evaluate's rejection streak.
        await using var h = await Fixture.StartAsync(context => context.Request.Path.Value switch
        {
            "/v1/events" => StubServer.Reply(202, TestData.AcceptedBody)(context),
            _ => StubServer.Reply(401)(context),
        });
        Assert.Equal("http_401", (await Assert.ThrowsAsync<ArgusException>(() => h.Client.GetNetIntelAsync(TestData.Ip))).Reason);
        await h.ExpectAsync("http_401", reached: true);
        Assert.True((await h.Client.SendOtpVerifyAsync(TestData.DecisionId)).Accepted);
        await h.ExpectAsync("http_401", reached: true);
        await h.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        // NetIntel only saw one 401 so far, so its breaker is still closed.
        Assert.Equal("http_401", (await Assert.ThrowsAsync<ArgusException>(() => h.Client.GetNetIntelAsync(TestData.Ip))).Reason);
        Assert.Equal(ArgusReasons.BreakerOpen, (await Assert.ThrowsAsync<ArgusException>(() => h.Client.GetNetIntelAsync(TestData.Ip))).Reason);
    }

    [Fact]
    public async Task Users_who_leave_do_not_open_it()
    {
        await using var f = await Fixture.StartAsync(StubServer.Hang, o => o.BreakerFailureThreshold = 1);
        for (var i = 0; i < 3; i++)
        {
            using var source = new CancellationTokenSource(20);
            var decision = await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip }, source.Token);
            Assert.Equal(ArgusReasons.Canceled, decision.FailOpenReason);
        }
    }

    [Fact]
    public async Task An_outage_behind_a_slightly_shorter_deadline_opens_it()
    {
        await using var f = await Fixture.StartAsync(StubServer.Hang, o =>
        {
            o.BreakerFailureThreshold = 1;
            o.EvaluateTimeout = TimeSpan.FromMilliseconds(200);
        });
        using var source = new CancellationTokenSource(160);
        var decision = await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip }, source.Token);
        Assert.Equal(ArgusReasons.TransportError, decision.FailOpenReason);
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
    }

    [Fact]
    public async Task A_store_is_shared_between_clients()
    {
        var clock = new TestClock();
        var store = new SharedStore(new InMemoryCircuitBreakerStore(() => clock.Now));
        await using var server = await StubServer.StartAsync(Fail);
        Fixture Client(string key) => Fixture.Attach(server, clock, o => o.ApiKey = key, d =>
        {
            d.CircuitBreakerStore = store;
            d.CircuitBreakerStoreTimeout = TestStoreTimeout;
        });
        await using var a = Client(TestData.ApiKey);
        await using var b = Client(TestData.ApiKey);
        await using var otherKey = Client("another-key");

        // A decision does not wait for a shared store to record its outcome; FlushAsync does.
        static async Task ExpectSettledAsync(Fixture f, string? reason, bool reached)
        {
            await f.ExpectAsync(reason, reached);
            await f.Client.FlushAsync();
        }

        for (var i = 0; i < 3; i++)
        {
            await ExpectSettledAsync(a, "http_503", reached: true);
        }
        for (var i = 0; i < 2; i++)
        {
            await ExpectSettledAsync(b, "http_503", reached: true);
        }
        await ExpectSettledAsync(a, ArgusReasons.BreakerOpen, reached: false);
        await ExpectSettledAsync(b, ArgusReasons.BreakerOpen, reached: false);
        await ExpectSettledAsync(otherKey, "http_503", reached: true);

        // Route isolation holds in a shared store too: events and netintel use distinct keys.
        Assert.Equal("http_503", (await a.Client.SendOtpVerifyAsync(TestData.DecisionId)).Reason);
        await a.Client.FlushAsync();
        Assert.Equal("http_503", (await Assert.ThrowsAsync<ArgusException>(() => b.Client.GetNetIntelAsync(TestData.Ip))).Reason);
        await b.Client.FlushAsync();

        server.Respond(Allow);
        clock.Advance(OpenDuration);
        await ExpectSettledAsync(b, null, reached: true);
        await ExpectSettledAsync(a, null, reached: true);
        Assert.Equal(4, store.Keys.Count);
        Assert.All(store.Keys.Keys, key => Assert.Matches("^argus:breaker:[0-9a-f]{24}:(evaluate|events|netintel)$", key));
        Assert.Contains(store.Keys.Keys, key => key.EndsWith(":evaluate", StringComparison.Ordinal));
        Assert.Contains(store.Keys.Keys, key => key.EndsWith(":events", StringComparison.Ordinal));
        Assert.Contains(store.Keys.Keys, key => key.EndsWith(":netintel", StringComparison.Ordinal));

        // Healthy traffic costs one store operation per call, not two.
        await a.EvaluateAsync();
        await a.Client.FlushAsync();
        var (loads, clears) = (store.Loads, store.Clears);
        for (var i = 0; i < 10; i++)
        {
            await a.EvaluateAsync();
        }
        await a.Client.FlushAsync();
        Assert.Equal((10, 0), (store.Loads - loads, store.Clears - clears));
        Assert.Equal(0, a.Logs.Count(ArgusLogLevel.Warning, "breaker store failed"));
        Assert.Equal(0, b.Logs.Count(ArgusLogLevel.Warning, "breaker store failed"));
    }

    [Fact]
    public async Task A_clock_that_was_set_back_does_not_keep_it_open()
    {
        await using var f = await OpenAsync();
        f.Server.Respond(Allow);
        f.Clock.Advance(TimeSpan.FromDays(-1));
        await f.ExpectAsync(null, reached: true);
    }

    [Theory]
    [InlineData("throw")]
    [InlineData("fail")]
    [InlineData("hang")]
    [InlineData("ignore the token")]
    [InlineData("block")]
    public async Task A_broken_store_never_stops_evaluations(string mode)
    {
        await using var f = await Fixture.StartAsync(Allow, replace: d => d.CircuitBreakerStore = new BrokenStore(mode));
        var started = Stopwatch.StartNew();
        for (var i = 0; i < 3; i++)
        {
            await f.ExpectAsync(null, reached: true);
        }
        f.Server.Respond(Fail);
        await f.ExpectAsync("http_503", reached: true);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), $"a broken store cost {started.Elapsed}");
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "breaker store failed"));
        TestData.AssertNoLeaks(f.Logs.ToString());
    }

    /// <summary>
    /// Redis and Argus failing together must still open the breaker, and a store that is down must not
    /// cost a deadline on every call.
    /// </summary>
    [Theory]
    [InlineData("throw")]
    [InlineData("fail")]
    [InlineData("hang")]
    [InlineData("ignore the token")]
    [InlineData("block")]
    public async Task A_store_that_is_down_is_left_alone_and_the_breaker_still_opens(string mode)
    {
        var store = new BrokenStore(mode);
        await using var f = await Fixture.StartAsync(Fail, o => o.BreakerFailureThreshold = 2, d => d.CircuitBreakerStore = store);
        var started = Stopwatch.StartNew();
        for (var i = 0; i < 2; i++)
        {
            await f.ExpectAsync("http_503", reached: true);
            await f.Client.FlushAsync();
        }
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        Assert.Equal(1, store.Calls); // the first operation found the store down, the others left it alone
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), $"a broken store cost {started.Elapsed}");

        // After the cool-down a single operation tries the store again; the open period still holds.
        f.Clock.Advance(ResilientCircuitBreakerStore.CoolDown);
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false)));
        Assert.Equal(2, store.Calls);
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "breaker store failed"));

        // So does the half-open state.
        f.Clock.Advance(OpenDuration);
        f.Server.Respond(Allow);
        await f.ExpectAsync(null, reached: true);
        await f.Client.FlushAsync();
        await f.ExpectAsync(null, reached: true);
        TestData.AssertNoLeaks(f.Logs.ToString());
    }

    [Fact]
    public async Task What_this_process_learned_while_the_store_was_down_still_counts()
    {
        var store = new FlakyStore(new InMemoryCircuitBreakerStore(() => DateTimeOffset.UnixEpoch)) { Down = true };
        await using var f = await Fixture.StartAsync(Fail, o => o.BreakerFailureThreshold = 2, d =>
        {
            d.CircuitBreakerStore = store;
            d.CircuitBreakerStoreTimeout = TestStoreTimeout;
        });
        for (var i = 0; i < 2; i++)
        {
            await f.ExpectAsync("http_503", reached: true);
            await f.Client.FlushAsync();
        }

        // The store is back, and knows nothing of the open period.
        store.Down = false;
        f.Clock.Advance(ResilientCircuitBreakerStore.CoolDown);
        // A healthy call on another route must not clear evaluate's locally-learned failures.
        f.Server.Respond(StubServer.Reply(202, TestData.AcceptedBody));
        Assert.True((await f.Client.SendOtpVerifyAsync(TestData.DecisionId)).Accepted);
        await f.Client.FlushAsync();
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Information, "answers again"));

        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        await f.Client.FlushAsync();

        // Nor of the failures, which make the next call a probe.
        f.Clock.Advance(OpenDuration);
        f.Server.Respond(Allow);
        await f.ExpectAsync(null, reached: true);
        await f.Client.FlushAsync();
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Information, "recovered"));
        await f.ExpectAsync(null, reached: true);
    }

    [Fact]
    public async Task Canceled_token_returns_immediately_without_waiting_on_shared_store()
    {
        var store = new BrokenStore("ignore the token");
        await using var f = await Fixture.StartAsync(Allow, replace: d =>
        {
            d.CircuitBreakerStore = store;
            d.CircuitBreakerStoreTimeout = TimeSpan.FromSeconds(2);
        });

        // Already-canceled token returns immediately without invoking the shared store or cooling it down.
        var started = Stopwatch.StartNew();
        var decision = await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip }, new CancellationToken(true));
        Assert.Equal(ArgusReasons.Canceled, decision.FailOpenReason);
        Assert.True(started.Elapsed < TimeSpan.FromMilliseconds(500), $"already-canceled call took {started.Elapsed}");
        Assert.Equal(0, store.Calls);
        Assert.Equal(0, f.Logs.Count(ArgusLogLevel.Warning, "breaker store failed"));

        // Mid-wait cancellation unblocks immediately without waiting for the 2s store timeout or blaming the store.
        using var midWait = new CancellationTokenSource(40);
        started.Restart();
        decision = await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip }, midWait.Token);
        Assert.Equal(ArgusReasons.Canceled, decision.FailOpenReason);
        Assert.True(started.Elapsed < TimeSpan.FromMilliseconds(500), $"mid-wait canceled call took {started.Elapsed}");
        Assert.Equal(0, f.Logs.Count(ArgusLogLevel.Warning, "breaker store failed"));
    }

    [Fact]
    public async Task Local_store_retains_failure_streak_and_open_state_across_shared_failover()
    {
        var clock = new TestClock();
        var backing = new InMemoryCircuitBreakerStore(() => clock.Now);
        var store = new FlakyStore(backing);
        await using var server = await StubServer.StartAsync(Fail);
        await using var f = Fixture.Attach(server, clock, o => o.BreakerFailureThreshold = 5, d =>
        {
            d.CircuitBreakerStore = store;
            d.CircuitBreakerStoreTimeout = TestStoreTimeout;
        });

        // Four failures occur while the shared store is healthy.
        for (var i = 0; i < 4; i++)
        {
            await f.ExpectAsync("http_503", reached: true);
            await f.Client.FlushAsync();
        }

        // The shared store goes down before the 5th failure; mirrored local state keeps the streak.
        store.Down = true;
        await f.ExpectAsync("http_503", reached: true);
        await f.Client.FlushAsync();
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);

        // Open state learned from another client via the healthy shared store also survives failover.
        var peerStore = new FlakyStore(backing);
        await using var observer = Fixture.Attach(server, clock, o => o.BreakerFailureThreshold = 5, d =>
        {
            d.CircuitBreakerStore = peerStore;
            d.CircuitBreakerStoreTimeout = TestStoreTimeout;
        });
        // Re-open in backing store directly so observer learns it from _shared.
        var evalKey = StoreCircuitBreaker.KeyFor(server.Url, TestData.ApiKey, "evaluate");
        await backing.OpenAsync(evalKey, new CircuitBreakerState(5, clock.Now + OpenDuration), OpenDuration + StoreCircuitBreaker.FailureWindow, default);
        await observer.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        peerStore.Down = true;
        await observer.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
    }

    [Theory]
    [InlineData(45)] // longer than this breaker honors, for example set by a process with other options
    [InlineData(60 * 24 * 3650)] // corrupt
    public async Task An_implausible_shared_open_period_neither_hides_nor_outlives_a_valid_one(int minutes)
    {
        var clock = new TestClock();
        var log = new SafeLogger(new LogRecorder(), new Redactor());
        var backing = new InMemoryCircuitBreakerStore(() => clock.Now);
        var shared = new SwappableStore { Store = backing };
        var resilient = new ResilientCircuitBreakerStore(shared, TestStoreTimeout, () => clock.Now, log);
        var breaker = new StoreCircuitBreaker(resilient, "evaluate", "k", 2, OpenDuration, () => clock.Now, log);
        await backing.OpenAsync("k", new CircuitBreakerState(2, clock.Now.AddMinutes(minutes)), TimeSpan.FromDays(9999), default);
        await breaker.ReportAsync(await breaker.AcquireAsync(default), CircuitBreakerOutcome.Abandoned);

        // It hides no open period of this process,
        await breaker.ReportAsync(CircuitBreakerPermit.Allowed, CircuitBreakerOutcome.Trip(OpenDuration));
        Assert.False((await breaker.AcquireAsync(default)).IsAllowed);

        // and is forgotten with the shared entry.
        shared.Store = new InMemoryCircuitBreakerStore(() => clock.Now);
        clock.Advance(OpenDuration + StoreCircuitBreaker.FailureWindow + TimeSpan.FromSeconds(1));
        await breaker.ReportAsync(await breaker.AcquireAsync(default), CircuitBreakerOutcome.Success);
        for (var i = 0; i < 2; i++)
        {
            await breaker.ReportAsync(CircuitBreakerPermit.Allowed, CircuitBreakerOutcome.Failure);
        }
        var permit = await breaker.AcquireAsync(default);
        Assert.False(permit.IsAllowed, $"probe: {permit.IsProbe}");
    }

    private sealed class SwappableStore : ICircuitBreakerStore
    {
        public InMemoryCircuitBreakerStore Store { get; set; } = null!;

        public ValueTask<CircuitBreakerState> LoadAsync(string key, CancellationToken cancellationToken) => Store.LoadAsync(key, cancellationToken);

        public ValueTask<int> AddFailureAsync(string key, TimeSpan timeToLive, CancellationToken cancellationToken) =>
            Store.AddFailureAsync(key, timeToLive, cancellationToken);

        public ValueTask ClearFailuresAsync(string key, CancellationToken cancellationToken) => Store.ClearFailuresAsync(key, cancellationToken);

        public ValueTask OpenAsync(string key, CircuitBreakerState state, TimeSpan timeToLive, CancellationToken cancellationToken) =>
            Store.OpenAsync(key, state, timeToLive, cancellationToken);
    }

    [Fact]
    public async Task Abandoned_store_operations_are_bounded()
    {
        var clock = new TestClock();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hung = new GatedHangStore(gate.Task);
        var resilient = new ResilientCircuitBreakerStore(
            hung,
            TimeSpan.FromMilliseconds(20),
            () => clock.Now,
            new SafeLogger(new LogRecorder(), new Redactor()));

        // Abandon up to MaxAbandonedStoreOps operations across cooldown windows.
        for (var i = 0; i < ResilientCircuitBreakerStore.MaxAbandonedStoreOps + 5; i++)
        {
            clock.Advance(ResilientCircuitBreakerStore.CoolDown + TimeSpan.FromSeconds(1));
            await resilient.LoadAsync("k", CancellationToken.None);
        }

        Assert.Equal(ResilientCircuitBreakerStore.MaxAbandonedStoreOps, hung.Calls);
        Assert.Equal(ResilientCircuitBreakerStore.MaxAbandonedStoreOps, resilient.AbandonedOperations);

        // Additional calls while saturated short-circuit to _local immediately without hitting _shared.
        var started = Stopwatch.StartNew();
        for (var i = 0; i < 10; i++)
        {
            clock.Advance(ResilientCircuitBreakerStore.CoolDown + TimeSpan.FromSeconds(1));
            await resilient.LoadAsync("k", CancellationToken.None);
        }
        Assert.True(started.Elapsed < TimeSpan.FromMilliseconds(200), $"saturated fallback took {started.Elapsed}");
        Assert.Equal(ResilientCircuitBreakerStore.MaxAbandonedStoreOps, hung.Calls);

        // Once the hung tasks finish, abandoned count drains back to zero and _shared can be tried again.
        gate.SetResult(true);
        var deadline = Stopwatch.StartNew();
        while (resilient.AbandonedOperations > 0 && deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(10);
        }
        Assert.Equal(0, resilient.AbandonedOperations);
        clock.Advance(ResilientCircuitBreakerStore.CoolDown + TimeSpan.FromSeconds(1));
        await resilient.LoadAsync("k", CancellationToken.None);
        Assert.Equal(ResilientCircuitBreakerStore.MaxAbandonedStoreOps + 1, hung.Calls);
    }

    /// <summary>Another process counted the failure that reached the threshold, and stopped before it opened the breaker.</summary>
    [Fact]
    public async Task A_lost_open_period_is_opened_again()
    {
        var shared = new InMemoryCircuitBreakerStore(() => DateTimeOffset.UnixEpoch);
        var store = new SharedStore(shared);
        await using var f = await Fixture.StartAsync(Allow, o => o.BreakerFailureThreshold = 2, d =>
        {
            d.CircuitBreakerStore = store;
            d.CircuitBreakerStoreTimeout = TestStoreTimeout;
        });
        await f.ExpectAsync(null, reached: true);
        var key = Assert.Single(store.Keys.Keys);

        await shared.AddFailureAsync(key, StoreCircuitBreaker.FailureWindow, default);
        f.Server.Respond(async context =>
        {
            await shared.AddFailureAsync(key, StoreCircuitBreaker.FailureWindow, default); // the other process
            await Fail(context);
        });
        await f.ExpectAsync("http_503", reached: true);
        await f.Client.FlushAsync();
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "circuit breaker opened"));
    }

    [Fact]
    public async Task Client_honors_valid_shared_open_period_longer_than_default_five_minutes_when_configured()
    {
        var clock = new TestClock();
        var shared = new InMemoryCircuitBreakerStore(() => clock.Now);
        var store = new SharedStore(shared);
        await using var f = await Fixture.StartAsync(Allow, o => o.BreakerOpenDuration = TimeSpan.FromMinutes(30), d =>
        {
            d.Clock = () => clock.Now;
            d.CircuitBreakerStore = store;
            d.CircuitBreakerStoreTimeout = TestStoreTimeout;
        });
        await f.ExpectAsync(null, reached: true);
        var key = Assert.Single(store.Keys.Keys);

        var openUntil = clock.Now + TimeSpan.FromMinutes(20);
        await shared.OpenAsync(key, new CircuitBreakerState(0, openUntil), TimeSpan.FromMinutes(25), default);
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
    }

    /// <summary>Calls that were in flight when the breaker opened neither extend it nor log it again.</summary>
    [Fact]
    public async Task Failures_in_flight_do_not_open_it_again()
    {
        await using var f = await Fixture.StartAsync(Fail, o => o.BreakerFailureThreshold = 2);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Server.Respond(async context =>
        {
            arrived.TrySetResult();
            await release.Task;
            await Fail(context);
        });
        var slow = f.EvaluateAsync();
        await arrived.Task;
        f.Server.Respond(Fail);
        await f.ExpectAsync("http_503", reached: true);
        await f.ExpectAsync("http_503", reached: true);
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);

        f.Clock.Advance(OpenDuration - TimeSpan.FromSeconds(1));
        release.SetResult();
        Assert.Equal("http_503", (await slow).FailOpenReason);
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "circuit breaker opened"));
        f.Server.Respond(Allow);
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await f.ExpectAsync(null, reached: true);
    }

    [Fact]
    public async Task A_slow_report_does_not_delay_the_decision()
    {
        var breaker = new GatedBreaker();
        await using var f = await Fixture.StartAsync(Allow, replace: d => d.CircuitBreaker = breaker);
        var decision = await f.EvaluateAsync();
        Assert.False(decision.FailOpen);
        Assert.Equal(1, breaker.Reports);

        var flush = f.Client.FlushAsync();
        await Task.Delay(50);
        Assert.False(flush.IsCompleted, "FlushAsync must wait for the report");
        breaker.Release(new InvalidOperationException("the report failed"));
        await flush;
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Error, "circuit breaker"));
    }

    [Fact]
    public async Task A_report_that_never_ends_does_not_keep_the_client_from_closing()
    {
        var breaker = new GatedBreaker();
        var f = await Fixture.StartAsync(Allow, replace: d => d.CircuitBreaker = breaker);
        try
        {
            await f.EvaluateAsync();
            var started = Stopwatch.StartNew();
            await f.Client.DisposeAsync();
            Assert.InRange(started.Elapsed, ArgusClient.BreakerReportFlushTimeout - TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5));
        }
        finally
        {
            breaker.Release(null);
            await f.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_custom_breaker_decides_and_is_told_everything()
    {
        var breaker = new RecordingBreaker();
        await using var f = await Fixture.StartAsync(Allow, replace: d => d.CircuitBreaker = breaker);

        await f.ExpectAsync(null, reached: true);
        foreach (var status in new[] { 400, 409, 422 })
        {
            f.Server.Respond(StubServer.Reply(status));
            await f.ExpectAsync("http_" + status, reached: true);
        }
        Assert.All(breaker.Outcomes, outcome => Assert.Equal(CircuitBreakerOutcome.Success, outcome));
        breaker.Outcomes.Clear();

        foreach (var handler in new[] { StubServer.Reply(500), StubServer.Reply(302), StubServer.Reply(200, "?"), StubServer.Abort })
        {
            f.Server.Respond(handler);
            await f.EvaluateAsync();
        }
        Assert.Equal(Enumerable.Repeat(CircuitBreakerOutcome.Failure, 4), breaker.Outcomes);
        breaker.Outcomes.Clear();

        f.Server.Respond(StubServer.Reply(401));
        await f.EvaluateAsync();
        await f.EvaluateAsync();
        f.Server.Respond(StubServer.Reply(429, "", ("Retry-After", "7")));
        await f.EvaluateAsync();
        await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip }, new CancellationToken(true));
        Assert.Equal(
            new[]
            {
                CircuitBreakerOutcome.Abandoned, CircuitBreakerOutcome.Trip(OpenDuration),
                CircuitBreakerOutcome.Trip(TimeSpan.FromSeconds(7)), CircuitBreakerOutcome.Abandoned,
            },
            breaker.Outcomes);
        breaker.Outcomes.Clear();

        breaker.Next = CircuitBreakerPermit.Denied;
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        Assert.Empty(breaker.Outcomes); // a refused call has no outcome
    }

    [Fact]
    public async Task A_custom_breaker_that_throws_is_survived()
    {
        await using var f = await Fixture.StartAsync(Allow, replace: d => d.CircuitBreaker = new ThrowingBreaker());
        await f.ExpectAsync(null, reached: true);
        Assert.Equal(2, f.Logs.Count(ArgusLogLevel.Error, "circuit breaker"));
    }

    [Fact]
    public async Task Concurrent_use()
    {
        var failing = false;
        await using var f = await Fixture.StartAsync(context => Volatile.Read(ref failing) ? Fail(context) : Allow(context));
        await Task.WhenAll(Enumerable.Range(0, 16).Select(worker => Task.Run(async () =>
        {
            for (var i = 0; i < 50; i++)
            {
                if (worker == 0)
                {
                    Volatile.Write(ref failing, i % 10 > 4);
                    f.Clock.Advance(1);
                }
                Assert.True((await f.EvaluateAsync()).IsAllowed);
            }
        })));
        Volatile.Write(ref failing, false);
        f.Clock.Advance(TimeSpan.FromHours(1));
        await f.ExpectAsync(null, reached: true);
        await f.ExpectAsync(null, reached: true);
    }

    private static async Task<Fixture> OpenAsync()
    {
        var f = await Fixture.StartAsync(Fail);
        for (var i = 0; i < 5; i++)
        {
            await f.ExpectAsync("http_503", reached: true);
        }
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        return f;
    }

    /// <summary>A stand-in for a store in another process: it answers asynchronously.</summary>
    private sealed class SharedStore : ICircuitBreakerStore
    {
        private readonly InMemoryCircuitBreakerStore _store;
        private int _loads;
        private int _clears;

        public SharedStore(InMemoryCircuitBreakerStore store) => _store = store;

        public int Loads => _loads;

        public int Clears => _clears;

        public ConcurrentDictionary<string, bool> Keys { get; } = new();

        public async ValueTask<CircuitBreakerState> LoadAsync(string key, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _loads);
            Keys[key] = true;
            await Task.Yield();
            return await _store.LoadAsync(key, cancellationToken);
        }

        public async ValueTask<int> AddFailureAsync(string key, TimeSpan timeToLive, CancellationToken cancellationToken)
        {
            await Task.Yield();
            return await _store.AddFailureAsync(key, timeToLive, cancellationToken);
        }

        public async ValueTask ClearFailuresAsync(string key, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _clears);
            await Task.Yield();
            await _store.ClearFailuresAsync(key, cancellationToken);
        }

        public async ValueTask OpenAsync(string key, CircuitBreakerState state, TimeSpan timeToLive, CancellationToken cancellationToken)
        {
            await Task.Yield();
            await _store.OpenAsync(key, state, timeToLive, cancellationToken);
        }
    }

    private sealed class BrokenStore : ICircuitBreakerStore
    {
        private readonly string _mode;
        private int _calls;

        public BrokenStore(string mode) => _mode = mode;

        public int Calls => Volatile.Read(ref _calls);

        public async ValueTask<CircuitBreakerState> LoadAsync(string key, CancellationToken cancellationToken)
        {
            await BreakAsync(cancellationToken);
            return new CircuitBreakerState(99, DateTimeOffset.MaxValue);
        }

        public async ValueTask<int> AddFailureAsync(string key, TimeSpan timeToLive, CancellationToken cancellationToken)
        {
            await BreakAsync(cancellationToken);
            return 99;
        }

        public ValueTask ClearFailuresAsync(string key, CancellationToken cancellationToken) => new(BreakAsync(cancellationToken));

        public ValueTask OpenAsync(string key, CircuitBreakerState state, TimeSpan timeToLive, CancellationToken cancellationToken) =>
            new(BreakAsync(cancellationToken));

        private Task BreakAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            switch (_mode)
            {
                case "throw":
                    throw new InvalidOperationException("AUTH " + TestData.ApiKey);
                case "fail":
                    return Task.FromException(new InvalidOperationException("AUTH " + TestData.ApiKey));
                case "hang":
                    return Task.Delay(Timeout.Infinite, cancellationToken);
                case "block":
                    // A synchronous cache client that waits for a connection.
                    Thread.Sleep(2000);
                    return Task.CompletedTask;
                default:
                    return Task.Delay(Timeout.Infinite, CancellationToken.None);
            }
        }
    }

    /// <summary>A shared store that can be switched off.</summary>
    private sealed class FlakyStore : ICircuitBreakerStore
    {
        private readonly InMemoryCircuitBreakerStore _store;
        private volatile bool _down;

        public FlakyStore(InMemoryCircuitBreakerStore store) => _store = store;

        public bool Down
        {
            get => _down;
            set => _down = value;
        }

        public ValueTask<CircuitBreakerState> LoadAsync(string key, CancellationToken cancellationToken) =>
            Down ? throw new InvalidOperationException("down") : _store.LoadAsync(key, cancellationToken);

        public ValueTask<int> AddFailureAsync(string key, TimeSpan timeToLive, CancellationToken cancellationToken) =>
            Down ? throw new InvalidOperationException("down") : _store.AddFailureAsync(key, timeToLive, cancellationToken);

        public ValueTask ClearFailuresAsync(string key, CancellationToken cancellationToken) =>
            Down ? throw new InvalidOperationException("down") : _store.ClearFailuresAsync(key, cancellationToken);

        public ValueTask OpenAsync(string key, CircuitBreakerState state, TimeSpan timeToLive, CancellationToken cancellationToken) =>
            Down ? throw new InvalidOperationException("down") : _store.OpenAsync(key, state, timeToLive, cancellationToken);
    }

    /// <summary>A breaker whose reports end when the test says so.</summary>
    private sealed class GatedBreaker : ICircuitBreaker
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reports;

        public int Reports => Volatile.Read(ref _reports);

        public ValueTask<CircuitBreakerPermit> AcquireAsync(CancellationToken cancellationToken) => new(CircuitBreakerPermit.Allowed);

        public ValueTask ReportAsync(CircuitBreakerPermit permit, CircuitBreakerOutcome outcome)
        {
            Interlocked.Increment(ref _reports);
            return new ValueTask(_gate.Task);
        }

        public void Release(Exception? failure)
        {
            if (failure is null)
            {
                _gate.TrySetResult();
            }
            else
            {
                _gate.TrySetException(failure);
            }
        }
    }

    private sealed class RecordingBreaker : ICircuitBreaker
    {
        public CircuitBreakerPermit Next { get; set; } = CircuitBreakerPermit.Allowed;

        public List<CircuitBreakerOutcome> Outcomes { get; } = new();

        public ValueTask<CircuitBreakerPermit> AcquireAsync(CancellationToken cancellationToken) => new(Next);

        public ValueTask ReportAsync(CircuitBreakerPermit permit, CircuitBreakerOutcome outcome)
        {
            Assert.Equal(Next, permit);
            Outcomes.Add(outcome);
            return default;
        }
    }

    private sealed class ThrowingBreaker : ICircuitBreaker
    {
        public ValueTask<CircuitBreakerPermit> AcquireAsync(CancellationToken cancellationToken) => throw new InvalidOperationException();

        public ValueTask ReportAsync(CircuitBreakerPermit permit, CircuitBreakerOutcome outcome) => throw new InvalidOperationException();
    }

    /// <summary>A store whose calls ignore cancellation and block until <c>gate</c> completes.</summary>
    private sealed class GatedHangStore : ICircuitBreakerStore
    {
        private readonly Task _gate;
        private int _calls;

        public GatedHangStore(Task gate) => _gate = gate;

        public int Calls => Volatile.Read(ref _calls);

        public async ValueTask<CircuitBreakerState> LoadAsync(string key, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            await _gate;
            return default;
        }

        public async ValueTask<int> AddFailureAsync(string key, TimeSpan timeToLive, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            await _gate;
            return 0;
        }

        public async ValueTask ClearFailuresAsync(string key, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            await _gate;
        }

        public async ValueTask OpenAsync(string key, CircuitBreakerState state, TimeSpan timeToLive, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            await _gate;
        }
    }
}
