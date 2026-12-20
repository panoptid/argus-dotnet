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
    public async Task Misconfiguration_opens_it_immediately(int status)
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(status));
        await f.ExpectAsync("http_" + status, reached: true);
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Error, "MISCONFIGURATION"));
        f.Clock.Advance(OpenDuration);
        f.Server.Respond(Allow);
        await f.ExpectAsync(null, reached: true);
        await f.ExpectAsync(null, reached: true);
    }

    [Theory]
    [InlineData("30", 30)]
    [InlineData("Sun, 20 Dec 2026 12:01:30 GMT", 90)]
    [InlineData("", 1)]
    [InlineData("0", 1)]
    [InlineData("-5", 1)]
    [InlineData("soon", 1)]
    [InlineData("Sun, 20 Dec 2026 11:00:00 GMT", 1)] // in the past
    [InlineData("86400", 300)] // absurdly long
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

    [Fact]
    public async Task Evaluations_events_and_netintel_share_it()
    {
        await using var f = await Fixture.StartAsync(Fail);
        for (var i = 0; i < 3; i++)
        {
            var result = await f.Client.SendOtpVerifyAsync(TestData.DecisionId);
            Assert.Equal(("http_503", false), (result.Reason, result.Skipped));
        }
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal("http_503", (await Assert.ThrowsAsync<ArgusException>(() => f.Client.GetNetIntelAsync(TestData.Ip))).Reason);
        }
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        var skipped = await f.Client.SendOtpVerifyAsync(TestData.DecisionId);
        Assert.Equal((ArgusReasons.BreakerOpen, true), (skipped.Reason, skipped.Skipped));
        Assert.Equal(ArgusReasons.BreakerOpen, (await Assert.ThrowsAsync<ArgusException>(() => f.Client.GetNetIntelAsync(TestData.Ip))).Reason);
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
        Fixture Client(string key) => Fixture.Attach(server, clock, o => o.ApiKey = key, d => d.CircuitBreakerStore = store);
        await using var a = Client(TestData.ApiKey);
        await using var b = Client(TestData.ApiKey);
        await using var otherKey = Client("another-key");

        for (var i = 0; i < 3; i++)
        {
            await a.ExpectAsync("http_503", reached: true);
        }
        for (var i = 0; i < 2; i++)
        {
            await b.ExpectAsync("http_503", reached: true);
        }
        await a.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        await b.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        await otherKey.ExpectAsync("http_503", reached: true);

        server.Respond(Allow);
        clock.Advance(OpenDuration);
        await b.ExpectAsync(null, reached: true);
        await a.ExpectAsync(null, reached: true);
        Assert.Equal(2, store.Keys.Count);
        Assert.All(store.Keys.Keys, key => Assert.Matches("^argus:breaker:[0-9a-f]{24}$", key));

        // Healthy traffic costs one store operation per call, not two.
        await a.EvaluateAsync();
        var (loads, clears) = (store.Loads, store.Clears);
        for (var i = 0; i < 10; i++)
        {
            await a.EvaluateAsync();
        }
        Assert.Equal((10, 0), (store.Loads - loads, store.Clears - clears));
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
        f.Server.Respond(StubServer.Reply(429, "", ("Retry-After", "7")));
        await f.EvaluateAsync();
        await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip }, new CancellationToken(true));
        Assert.Equal(
            new[]
            {
                CircuitBreakerOutcome.Trip(OpenDuration), CircuitBreakerOutcome.Trip(TimeSpan.FromSeconds(7)), CircuitBreakerOutcome.Abandoned,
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

        public BrokenStore(string mode) => _mode = mode;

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

        private Task BreakAsync(CancellationToken cancellationToken) => _mode switch
        {
            "throw" => throw new InvalidOperationException("AUTH " + TestData.ApiKey),
            "fail" => Task.FromException(new InvalidOperationException("AUTH " + TestData.ApiKey)),
            "hang" => Task.Delay(Timeout.Infinite, cancellationToken),
            _ => Task.Delay(Timeout.Infinite, CancellationToken.None),
        };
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
}
