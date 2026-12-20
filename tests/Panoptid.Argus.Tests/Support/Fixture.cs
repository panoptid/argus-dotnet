using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Panoptid.Argus.Tests.Support;

/// <summary>A client, the server it talks to, its log and its clock.</summary>
internal sealed class Fixture : IAsyncDisposable
{
    private readonly bool _ownsServer;

    private Fixture(StubServer server, bool ownsServer, TestClock clock, Action<ArgusClientOptions>? configure, Action<ArgusClientDependencies>? replace)
    {
        _ownsServer = ownsServer;
        Server = server;
        Clock = clock;
        var options = TestData.Options(server.Url);
        configure?.Invoke(options);
        var dependencies = new ArgusClientDependencies { Logger = Logs, Clock = () => Clock.Now };
        replace?.Invoke(dependencies);
        Client = new ArgusClient(options, dependencies);
    }

    public StubServer Server { get; }

    public ArgusClient Client { get; }

    public TestClock Clock { get; }

    public LogRecorder Logs { get; } = new();

    public static async Task<Fixture> StartAsync(
        RequestDelegate handler,
        Action<ArgusClientOptions>? configure = null,
        Action<ArgusClientDependencies>? replace = null) =>
        new(await StubServer.StartAsync(handler), ownsServer: true, new TestClock(), configure, replace);

    /// <summary>Another client for a server that is already running.</summary>
    public static Fixture Attach(
        StubServer server,
        TestClock clock,
        Action<ArgusClientOptions>? configure = null,
        Action<ArgusClientDependencies>? replace = null) =>
        new(server, ownsServer: false, clock, configure, replace);

    public Task<ArgusDecision> EvaluateAsync() => Client.EvaluateOtpSendAsync(new EvaluateRequest { IpAddress = TestData.Ip });

    /// <summary>Evaluates once and checks the reason and whether the server was reached.</summary>
    public async Task ExpectAsync(string? reason, bool reached)
    {
        var before = Server.RequestCount;
        var decision = await EvaluateAsync();
        Assert.Equal(reason, decision.FailOpenReason);
        Assert.Equal(reason is not null, decision.FailOpen);
        Assert.Equal(reached, Server.RequestCount > before);
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        if (_ownsServer)
        {
            await Server.DisposeAsync();
        }
    }
}
