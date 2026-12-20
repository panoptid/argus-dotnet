using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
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

        using var custom = (SocketsHttpHandler)ArgusHttpHandler.Create(new ArgusClientOptions { ConnectTimeout = TimeSpan.FromMilliseconds(700) });
        Assert.Equal(TimeSpan.FromMilliseconds(700), custom.ConnectTimeout);
    }

    private static SocketsHttpHandler Trusting(StubServer server)
    {
        var handler = (SocketsHttpHandler)ArgusHttpHandler.Create(TestData.Options());
        handler.SslOptions.RemoteCertificateValidationCallback =
            (_, certificate, _, _) => certificate!.GetCertHashString() == server.Certificate!.Thumbprint;
        return handler;
    }
#endif

    private static int FreePort()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
}
