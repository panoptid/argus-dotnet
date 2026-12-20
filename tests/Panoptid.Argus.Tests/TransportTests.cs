using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Panoptid.Argus.Tests.Support;
using Xunit;

namespace Panoptid.Argus.Tests;

public sealed class TransportTests
{
    [Fact]
    public async Task Connections_are_reused()
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(200, TestData.AllowBody));
        for (var i = 0; i < 20; i++)
        {
            await f.ExpectAsync(null, reached: true);
        }
        Assert.Equal(1, f.Server.ConnectionCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Oversized_responses_are_refused(bool announced)
    {
        var body = "{\"decision\":\"block\",\"padding\":\"" + new string('x', ArgusTransport.MaxResponseBytes) + "\"}";
        await using var f = await Fixture.StartAsync(async context =>
        {
            context.Response.ContentLength = announced ? body.Length : null;
            await context.Response.WriteAsync(body);
        });
        await f.ExpectAsync(ArgusReasons.InvalidResponse, reached: true);
    }

    [Fact]
    public async Task An_endless_response_is_cut_off()
    {
        await using var f = await Fixture.StartAsync(async context =>
        {
            var chunk = new byte[64 * 1024];
            while (!context.RequestAborted.IsCancellationRequested)
            {
                await context.Response.Body.WriteAsync(chunk);
            }
        });
        await f.ExpectAsync(ArgusReasons.InvalidResponse, reached: true);
    }

    [Fact]
    public async Task Compressed_responses_are_not_requested()
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(200, TestData.AllowBody));
        await f.EvaluateAsync();
        Assert.Null(f.Server.Last.Header("Accept-Encoding"));
    }

    [Fact]
    public async Task Cookies_are_not_kept()
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(200, TestData.AllowBody, ("Set-Cookie", "a=b")));
        await f.EvaluateAsync();
        await f.EvaluateAsync();
        Assert.Null(f.Server.Last.Header("Cookie"));
    }

    [Fact]
    public async Task An_unreachable_endpoint_fails_open()
    {
        using var client = new ArgusClient(
            TestData.Options("http://127.0.0.1:" + FreePort()), new ArgusClientDependencies { Logger = new LogRecorder() });
        var decision = await client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip });
        Assert.Equal(ArgusReasons.TransportError, decision.FailOpenReason);
        // The error says what happened without the caller having to dig.
        Assert.IsType<HttpRequestException>(decision.Error!.InnerException);
    }

    [Fact]
    public async Task An_untrusted_certificate_fails_open()
    {
        await using var server = await StubServer.StartAsync(StubServer.Reply(200, TestData.AllowBody), https: true);
        using var client = new ArgusClient(TestData.Options(server.Url), new ArgusClientDependencies { Logger = new LogRecorder() });
        var decision = await client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip });
        Assert.Equal(ArgusReasons.TransportError, decision.FailOpenReason);
        Assert.Equal(0, server.RequestCount);
    }

    [Fact]
    public async Task Https_works_and_prefers_http2()
    {
        await using var server = await StubServer.StartAsync(StubServer.Reply(200, TestData.AllowBody), https: true);
        using var http = new HttpClient(Trusting(server));
        await using var client = new ArgusClient(
            TestData.Options(server.Url), new ArgusClientDependencies { HttpClient = http, Logger = new LogRecorder() });
        var decisions = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip })));
        Assert.All(decisions, decision => Assert.False(decision.FailOpen, decision.Error?.Message));
#if TEST_NETSTANDARD
        Assert.Equal("HTTP/1.1", server.Last.Protocol);
#else
        Assert.Equal("HTTP/2", server.Last.Protocol);
        Assert.Equal(1, server.ConnectionCount);
#endif
    }

    [Fact]
    public async Task The_client_does_not_dispose_an_http_client_it_was_given()
    {
        await using var f = await Fixture.StartAsync(StubServer.Reply(200, "ok"));
        using var http = new HttpClient();
        var client = new ArgusClient(TestData.Options(f.Server.Url), new ArgusClientDependencies { HttpClient = http });
        client.Dispose();
        Assert.Equal("ok", await http.GetStringAsync(f.Server.Url));
    }

    [Fact]
    public async Task An_answer_without_content_is_survived()
    {
        using var http = new HttpClient(new DelegateHandler(_ => new HttpResponseMessage { Content = null }));
        using var client = new ArgusClient(TestData.Options(), new ArgusClientDependencies { HttpClient = http, Logger = new LogRecorder() });
        var decision = await client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip });
        Assert.Equal(ArgusReasons.InvalidResponse, decision.FailOpenReason);
    }

    /// <summary>
    /// A handler of the caller's that ignores its token must not hold an evaluation, the half-open probe
    /// slot or <see cref="ArgusClient.DisposeAsync"/> beyond the timeout.
    /// </summary>
    [Fact]
    public async Task A_handler_that_ignores_the_token_cannot_hold_a_call()
    {
        var never = new TaskCompletionSource<HttpResponseMessage>();
        var attempts = 0;
        using var http = new HttpClient(new DelegateHandler((_, _) =>
        {
            Interlocked.Increment(ref attempts);
            return never.Task;
        }));
        var clock = new TestClock();
        var options = TestData.Options();
        options.EvaluateTimeout = options.EventsTimeout = TimeSpan.FromMilliseconds(200);
        options.BreakerFailureThreshold = 1;
        var client = new ArgusClient(options, new ArgusClientDependencies { HttpClient = http, Logger = new LogRecorder(), Clock = () => clock.Now });

        var started = Stopwatch.StartNew();
        var decision = await client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip });
        Assert.Equal(ArgusReasons.TransportError, decision.FailOpenReason);
        Assert.IsType<TimeoutException>(decision.Error!.InnerException);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(3), $"the evaluation took {started.Elapsed}");

        // The probe slot is free again after each hung probe.
        for (var i = 0; i < 2; i++)
        {
            clock.Advance(ArgusClientOptions.DefaultBreakerOpenDuration);
            Assert.Equal(ArgusReasons.TransportError, (await client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip })).FailOpenReason);
        }
        Assert.Equal(3, Volatile.Read(ref attempts));

        clock.Advance(ArgusClientOptions.DefaultBreakerOpenDuration);
        Assert.True(client.TryQueueEvent(new OutcomeEvent(OutcomeType.OtpVerify, TestData.DecisionId)));
        var dispose = client.DisposeAsync().AsTask();
        Assert.Same(dispose, await Task.WhenAny(dispose, Task.Delay(5000)));
    }

    [Fact]
    public async Task A_handler_that_blocks_its_thread_cannot_hold_a_call()
    {
        using var gate = new ManualResetEventSlim();
        try
        {
            using var http = new HttpClient(new DelegateHandler(_ =>
            {
                gate.Wait(TimeSpan.FromSeconds(10));
                return DelegateHandler.Json(TestData.AllowBody);
            }));
            var options = TestData.Options();
            options.EvaluateTimeout = TimeSpan.FromMilliseconds(200);
            using var client = new ArgusClient(options, new ArgusClientDependencies { HttpClient = http, Logger = new LogRecorder() });
            var evaluation = client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip });
            Assert.Same(evaluation, await Task.WhenAny(evaluation, Task.Delay(5000)));
            Assert.Equal(ArgusReasons.TransportError, (await evaluation).FailOpenReason);
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public async Task A_body_that_never_ends_cannot_hold_a_call()
    {
        using var http = new HttpClient(new DelegateHandler(_ => new HttpResponseMessage { Content = new StreamContent(new StallingStream()) }));
        var options = TestData.Options();
        options.EvaluateTimeout = TimeSpan.FromMilliseconds(200);
        using var client = new ArgusClient(options, new ArgusClientDependencies { HttpClient = http, Logger = new LogRecorder() });
        var evaluation = client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip });
        Assert.Same(evaluation, await Task.WhenAny(evaluation, Task.Delay(5000)));
        Assert.Equal(ArgusReasons.TransportError, (await evaluation).FailOpenReason);
    }

    [Fact]
    public async Task An_answer_after_the_deadline_is_released()
    {
        var late = new TaskCompletionSource<HttpResponseMessage>();
        using var http = new HttpClient(new DelegateHandler((_, _) => late.Task));
        var options = TestData.Options();
        options.EvaluateTimeout = TimeSpan.FromMilliseconds(100);
        using var client = new ArgusClient(options, new ArgusClientDependencies { HttpClient = http, Logger = new LogRecorder() });
        Assert.Equal(ArgusReasons.TransportError, (await client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip })).FailOpenReason);

        var content = new TrackingContent();
        late.SetResult(new HttpResponseMessage { Content = content });
        var waited = Stopwatch.StartNew();
        while (!content.IsDisposed && waited.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(10);
        }
        Assert.True(content.IsDisposed, "the late response was not disposed");
    }

    [Theory]
    [InlineData("io", true)]
    [InlineData("io deeper", true)]
    [InlineData("keep-alive", true)]
    [InlineData("receive", true)]
    [InlineData("closed", true)]
    [InlineData("unknown", true)]
    [InlineData("socket", false)]
    [InlineData("connect", false)]
    [InlineData("dns", false)]
    [InlineData("trust", false)]
    [InlineData("none", false)]
    public void A_lost_connection_is_recognized_on_every_runtime(string cause, bool lost)
    {
        Exception? inner = cause switch
        {
            "io" => new IOException("The response ended prematurely."),
            "io deeper" => new InvalidOperationException("wrapped", new AggregateException(new IOException("reset"))),
            "keep-alive" => new WebException("The underlying connection was closed", WebExceptionStatus.KeepAliveFailure),
            "receive" => new WebException("An unexpected error occurred on a receive.", new IOException("reset"), WebExceptionStatus.ReceiveFailure, null),
            "closed" => new WebException("The connection was closed unexpectedly.", WebExceptionStatus.ConnectionClosed),
            "unknown" => new WebException("closed"),
            "socket" => new SocketException((int)SocketError.ConnectionRefused),
            "connect" => new WebException("Unable to connect to the remote server", new IOException("refused"), WebExceptionStatus.ConnectFailure, null),
            "dns" => new WebException("The remote name could not be resolved", WebExceptionStatus.NameResolutionFailure),
            "trust" => new WebException("Could not establish trust", WebExceptionStatus.TrustFailure),
            _ => null,
        };
        Assert.Equal(lost, ArgusTransport.IsConnectionLoss(new HttpRequestException("An error occurred while sending the request.", inner)));
    }

    /// <summary>.NET Framework reports a connection the server closed as a WebException.</summary>
    [Theory]
    [InlineData(WebExceptionStatus.KeepAliveFailure, 2, true)]
    [InlineData(WebExceptionStatus.ConnectFailure, 1, false)]
    public async Task An_event_is_repeated_after_a_lost_connection_on_net_framework(WebExceptionStatus status, int expectedAttempts, bool accepted)
    {
        var attempts = 0;
        using var http = new HttpClient(new DelegateHandler(_ => Interlocked.Increment(ref attempts) == 1
            ? throw new HttpRequestException("An error occurred while sending the request.", new WebException("closed", status))
            : DelegateHandler.Json(TestData.AcceptedBody, HttpStatusCode.Accepted)));
        using var client = new ArgusClient(TestData.Options(), new ArgusClientDependencies { HttpClient = http, Logger = new LogRecorder() });
        Assert.Equal(accepted, (await client.SendOtpVerifyAsync(TestData.DecisionId)).Accepted);
        Assert.Equal(expectedAttempts, attempts);
    }

    [Fact]
    public void Argus_gets_what_the_breaker_left_and_never_less_than_half()
    {
        var call = new ApiCall<EventAnswer>("events", HttpMethod.Post, "/v1/events", TimeSpan.FromSeconds(10), WireJson.Instance.EventAnswer, _ => true);
        Assert.InRange(call.Remaining(), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        var tiny = new ApiCall<EventAnswer>("events", HttpMethod.Post, "/v1/events", TimeSpan.FromMilliseconds(1), WireJson.Instance.EventAnswer, _ => true);
        Thread.Sleep(5);
        Assert.Equal(TimeSpan.FromTicks(TimeSpan.FromMilliseconds(1).Ticks / 2), tiny.Remaining());
    }

    [Fact]
    public async Task A_base_url_with_a_path_is_kept()
    {
        using var http = new HttpClient(new DelegateHandler(request =>
        {
            Assert.Equal("https://argus.example.com/edge/v1/evaluate", request.RequestUri!.AbsoluteUri);
            return DelegateHandler.Json(TestData.AllowBody);
        }));
        using var client = new ArgusClient(
            TestData.Options("https://argus.example.com/edge/"), new ArgusClientDependencies { HttpClient = http, Logger = new LogRecorder() });
        Assert.False((await client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip })).FailOpen);
    }

#if TEST_NETSTANDARD
    [Fact]
    public void The_handler_is_safe()
    {
        using var handler = Assert.IsType<HttpClientHandler>(ArgusHttpHandler.Create());
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Equal(int.MaxValue, handler.MaxConnectionsPerServer);
    }

    private static HttpClientHandler Trusting(StubServer server) => new()
    {
        AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = (_, certificate, _, _) => certificate!.Thumbprint == server.Certificate!.Thumbprint,
    };
#else
    [Fact]
    public void The_handler_is_safe_and_tuned()
    {
        using var handler = Assert.IsType<SocketsHttpHandler>(ArgusHttpHandler.Create());
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Equal(TimeSpan.FromMilliseconds(300), handler.ConnectTimeout);
        Assert.Equal(HttpKeepAlivePingPolicy.Always, handler.KeepAlivePingPolicy);
        Assert.True(handler.KeepAlivePingDelay + handler.KeepAlivePingTimeout < ArgusClientOptions.DefaultBreakerOpenDuration);
        Assert.Equal(
            System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
            handler.SslOptions.EnabledSslProtocols);

        using var custom = (SocketsHttpHandler)ArgusHttpHandler.Create(
            new ArgusClientOptions { ConnectTimeout = TimeSpan.FromMilliseconds(700), EvaluateTimeout = TimeSpan.FromSeconds(1) });
        Assert.Equal(TimeSpan.FromMilliseconds(700), custom.ConnectTimeout);
    }

    /// <summary>The handler gets the timeouts of the client, not the raw options.</summary>
    [Theory]
    [InlineData(700, 0, 500)] // never longer than an evaluation
    [InlineData(700, 1000, 700)]
    [InlineData(0, 0, 300)]
    [InlineData(-5, 0, 300)]
    [InlineData(1, 0, 20)]
    public void The_handler_clamps_its_connect_timeout(int connectMs, int evaluateMs, int expectedMs)
    {
        using var handler = (SocketsHttpHandler)ArgusHttpHandler.Create(new ArgusClientOptions
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(connectMs),
            EvaluateTimeout = TimeSpan.FromMilliseconds(evaluateMs),
        });
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), handler.ConnectTimeout);
    }

    /// <summary>"300" in a configuration file means 300 days, which SocketsHttpHandler refuses.</summary>
    [Fact]
    public void The_handler_survives_an_absurd_connect_timeout()
    {
        using var handler = (SocketsHttpHandler)ArgusHttpHandler.Create(new ArgusClientOptions { ConnectTimeout = TimeSpan.FromDays(300) });
        Assert.Equal(ArgusClientOptions.DefaultEvaluateTimeout, handler.ConnectTimeout);
    }

    private static SocketsHttpHandler Trusting(StubServer server)
    {
        var handler = (SocketsHttpHandler)ArgusHttpHandler.Create(TestData.Options());
        handler.SslOptions.RemoteCertificateValidationCallback =
            (_, certificate, _, _) => certificate!.GetCertHashString() == server.Certificate!.Thumbprint;
        return handler;
    }
#endif

    /// <summary>A response body that never delivers a byte and ignores cancellation.</summary>
    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            new TaskCompletionSource<int>().Task;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(new TaskCompletionSource<int>().Task);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Content that tells whether it was disposed.</summary>
    private sealed class TrackingContent : HttpContent
    {
        private volatile bool _disposed;

        public bool IsDisposed => _disposed;

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
}
