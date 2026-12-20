using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Panoptid.Argus.Tests.Support;
using Xunit;

namespace Panoptid.Argus.Tests;

public sealed class EventTests
{
    private static readonly RequestDelegate Accept = StubServer.Reply(202, TestData.AcceptedBody);

    [Fact]
    public async Task Every_outcome_on_the_wire()
    {
        await using var f = await Fixture.StartAsync(Accept);
        foreach (var (name, send) in new (string, Func<string?, CancellationToken, Task<EventResult>>)[]
        {
            ("otp.verify", f.Client.SendOtpVerifyAsync),
            ("otp.send_failed", f.Client.SendOtpSendFailedAsync),
            ("auth.login_succeeded", f.Client.SendLoginSucceededAsync),
            ("auth.login_failed", f.Client.SendLoginFailedAsync),
            ("feedback.fraud_confirmed", f.Client.SendFraudConfirmedAsync),
            ("feedback.false_positive", f.Client.SendFalsePositiveAsync),
        })
        {
            var result = await send(TestData.DecisionId, CancellationToken.None);
            Assert.True(result is { Accepted: true, Deduplicated: false, Skipped: false, Reason: null, Error: null }, result.ToString());
            var request = f.Server.Last;
            Assert.Equal(("POST", "/v1/events"), (request.Method, request.Target));
            Assert.Equal("Bearer " + TestData.ApiKey, request.Header("Authorization"));
            Assert.Null(request.Header("Idempotency-Key"));
            Assert.Equal(
                $$"""{"decision_id":"{{TestData.DecisionId}}","event_type":"{{name}}","occurred_at":"2026-12-20T12:00:00.000Z"}""",
                request.Body);
        }
    }

    [Theory]
    [InlineData(202, """{"accepted":true,"deduplicated":true}""", true, true, null)]
    [InlineData(202, """{"accepted":false,"deduplicated":false}""", false, false, null)]
    [InlineData(202, "ok", false, false, ArgusReasons.InvalidResponse)]
    [InlineData(202, "{}", false, false, ArgusReasons.InvalidResponse)]
    [InlineData(200, TestData.AcceptedBody, false, false, "http_200")]
    [InlineData(422, """{"title":"Validation Failed"}""", false, false, "http_422")]
    [InlineData(429, "", false, false, ArgusReasons.RateLimited)]
    [InlineData(504, "", false, false, "http_504")]
    public async Task Results(int status, string body, bool accepted, bool deduplicated, string? reason)
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(status, body));
        var result = await f.Client.SendOtpVerifyAsync(TestData.DecisionId);
        Assert.Equal((accepted, deduplicated, false, reason), (result.Accepted, result.Deduplicated, result.Skipped, result.Reason));
        Assert.Equal(reason, result.Error?.Reason);
    }

    [Theory]
    [InlineData(null, OutcomeType.OtpVerify, ArgusReasons.MissingDecisionId, 0)] // the decision failed open
    [InlineData("", OutcomeType.OtpVerify, ArgusReasons.MissingDecisionId, 0)]
    [InlineData("  ", OutcomeType.OtpVerify, ArgusReasons.MissingDecisionId, 0)]
    [InlineData("9b2f1c3e-5a7d-4e8f-9a1b-2c3d4e5f6a7b", OutcomeType.OtpVerify, ArgusReasons.InvalidDecisionId, 1)] // version 4
    [InlineData("019b8a14-c210-7d3e-cb1a-4f9e2c1108ab", OutcomeType.OtpVerify, ArgusReasons.InvalidDecisionId, 1)] // wrong variant
    [InlineData("019b8a14c2107d3e8b1a4f9e2c1108ab", OutcomeType.OtpVerify, ArgusReasons.InvalidDecisionId, 1)]
    [InlineData("{019b8a14-c210-7d3e-8b1a-4f9e2c1108ab}", OutcomeType.OtpVerify, ArgusReasons.InvalidDecisionId, 1)]
    [InlineData("019b8a14-c210-7d3e-8b1a-4f9e2c1108ab\nx", OutcomeType.OtpVerify, ArgusReasons.InvalidDecisionId, 1)]
    [InlineData("019b8a14-c210-7d3e-8b1a-4f9e2c1108a\u0661", OutcomeType.OtpVerify, ArgusReasons.InvalidDecisionId, 1)]
    [InlineData(TestData.DecisionId, (OutcomeType)99, ArgusReasons.InvalidEventType, 1)]
    public async Task Invalid_events_are_not_sent(string? decisionId, OutcomeType type, string reason, int warnings)
    {
        await using var f = await Fixture.StartAsync(Accept);
        var result = await f.Client.SendEventAsync(new OutcomeEvent(type, decisionId));
        Assert.Equal((false, true, reason), (result.Accepted, result.Skipped, result.Reason));
        Assert.NotNull(result.Error);
        Assert.Equal(warnings, f.Logs.Count(ArgusLogLevel.Warning));
        Assert.Equal(0, f.Server.RequestCount);
    }

    [Fact]
    public async Task Upper_case_ids_are_canonicalized()
    {
        await using var f = await Fixture.StartAsync(Accept);
        // Some databases return UUIDs in upper case.
        Assert.True((await f.Client.SendOtpVerifyAsync(" " + TestData.DecisionId.ToUpperInvariant() + " ")).Accepted);
        Assert.Contains(TestData.DecisionId, f.Server.Last.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_null_event_is_survived()
    {
        await using var f = await Fixture.StartAsync(Accept);
        Assert.Equal(ArgusReasons.InternalError, (await f.Client.SendEventAsync(null!)).Reason);
        Assert.False(f.Client.TryQueueEvent(null!));
    }

    [Fact]
    public async Task Events_have_their_own_timeout()
    {
        await using var f = await Fixture.StartAsync(StubServer.Hang, o => o.EventsTimeout = TimeSpan.FromMilliseconds(40));
        var task = f.Client.SendOtpVerifyAsync(TestData.DecisionId);
        Assert.Same(task, await Task.WhenAny(task, Task.Delay(5000)));
        Assert.Equal(ArgusReasons.TransportError, (await task).Reason);
    }

    /// <summary>Every pooled client has this race: the server closes an idle connection just as the client reuses it.</summary>
    [Fact]
    public async Task An_event_survives_a_closed_keep_alive_connection()
    {
        var requests = 0;
        await using var f = await Fixture.StartAsync(context =>
            Interlocked.Increment(ref requests) == 2 ? StubServer.Abort(context) : Accept(context));
        Assert.True((await f.Client.SendOtpVerifyAsync(TestData.DecisionId)).Accepted);
        Assert.True((await f.Client.SendOtpVerifyAsync(TestData.DecisionId)).Accepted);
        Assert.Equal(3, requests);
        Assert.Equal(0, f.Logs.Count(ArgusLogLevel.Warning));
    }

    [Fact]
    public async Task Only_repeatable_calls_are_repeated_and_only_once()
    {
        await using var f = await Fixture.StartAsync(StubServer.Abort);
        Assert.Equal(ArgusReasons.TransportError, (await f.Client.SendOtpVerifyAsync(TestData.DecisionId)).Reason);
        Assert.Equal(2, f.Server.RequestCount);

        await f.ExpectAsync(ArgusReasons.TransportError, reached: true);
        Assert.Equal(3, f.Server.RequestCount);

        // Argus answers a repeated idempotency key with the same decision.
        await f.Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip, IdempotencyKey = "otp-1" });
        Assert.Equal(5, f.Server.RequestCount);
    }

    [Fact]
    public async Task Background_events()
    {
        using var release = new SemaphoreSlim(0);
        await using var f = await Fixture.StartAsync(
            async context =>
            {
                await release.WaitAsync();
                await Accept(context);
            },
            o => o.MaxBackgroundEvents = 2);

        var outcome = new OutcomeEvent(OutcomeType.OtpVerify, TestData.DecisionId);
        Assert.True(f.Client.TryQueueEvent(outcome));
        Assert.True(f.Client.TryQueueEvent(outcome));
        Assert.False(f.Client.TryQueueEvent(outcome)); // the limit
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "dropping one"));
        outcome.DecisionId = "reused"; // the caller may reuse the object
        f.Clock.Advance(60); // and the reports may run later

        using var impatient = new CancellationTokenSource(20);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Client.FlushAsync(impatient.Token));
        release.Release(2);
        await f.Client.FlushAsync();

        Assert.Equal(2, f.Server.RequestCount);
        Assert.Contains("2026-12-20T12:00:00.000Z", f.Server.Last.Body, StringComparison.Ordinal);
        Assert.Contains(TestData.DecisionId, f.Server.Last.Body, StringComparison.Ordinal);

        // There is room again.
        release.Release();
        Assert.True(f.Client.TryQueueEvent(new OutcomeEvent(OutcomeType.OtpVerify, TestData.DecisionId)));
        await f.Client.FlushAsync();
    }

    [Fact]
    public async Task Dropped_reports_are_counted_and_warned_about_once_a_minute()
    {
        using var release = new SemaphoreSlim(0);
        var f = await Fixture.StartAsync(
            async context =>
            {
                await release.WaitAsync();
                await Accept(context);
            },
            o => o.MaxBackgroundEvents = 1);
        try
        {
            var outcome = new OutcomeEvent(OutcomeType.OtpVerify, TestData.DecisionId);
            Assert.True(f.Client.TryQueueEvent(outcome));
            for (var i = 0; i < 5; i++)
            {
                Assert.False(f.Client.TryQueueEvent(outcome));
            }
            Assert.Equal(5, f.Client.DroppedEventCount);
            Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "dropping one"));
            Assert.Equal(4, f.Logs.Count(ArgusLogLevel.Debug, "dropping one"));
            Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "dropped_total=1"));

            f.Clock.Advance(61);
            Assert.False(f.Client.TryQueueEvent(outcome));
            Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "dropped_total=6"));

            release.Release();
            await f.Client.FlushAsync();
        }
        finally
        {
            await f.DisposeAsync();
        }

        // A drop after disposal has a warning of its own.
        Assert.False(f.Client.TryQueueEvent(new OutcomeEvent(OutcomeType.OtpVerify, TestData.DecisionId)));
        Assert.False(f.Client.TryQueueEvent(new OutcomeEvent(OutcomeType.OtpVerify, TestData.DecisionId)));
        Assert.Equal(8, f.Client.DroppedEventCount);
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "is disposed"));
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Debug, "is disposed"));
    }

    [Fact]
    public async Task Disposing_asynchronously_waits_for_background_events()
    {
        await using var f = await Fixture.StartAsync(async context =>
        {
            await Task.Delay(100);
            await Accept(context);
        });
        for (var i = 0; i < 5; i++)
        {
            Assert.True(f.Client.TryQueueEvent(new OutcomeEvent(OutcomeType.OtpVerify, TestData.DecisionId)));
        }
        await f.Client.DisposeAsync();
        Assert.Equal(5, f.Server.RequestCount);
        Assert.Equal(0, f.Logs.Count(ArgusLogLevel.Warning));
        Assert.False(f.Client.TryQueueEvent(new OutcomeEvent(OutcomeType.OtpVerify, TestData.DecisionId)));
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "is disposed"));
    }

    [Fact]
    public async Task Failing_background_events_are_logged_and_never_thrown()
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(500));
        Assert.True(f.Client.TryQueueEvent(new OutcomeEvent(OutcomeType.OtpVerify, TestData.DecisionId)));
        await f.Client.FlushAsync();
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Warning, "http_500"));
    }
}
