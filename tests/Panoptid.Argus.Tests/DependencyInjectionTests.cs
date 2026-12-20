using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Panoptid.Argus.DependencyInjection;
using Panoptid.Argus.Tests.Support;
using Xunit;

namespace Panoptid.Argus.Tests;

public sealed class DependencyInjectionTests
{
    [Fact]
    public async Task The_client_is_a_singleton_that_works()
    {
        await using var server = await StubServer.StartAsync(StubServer.Reply(200, TestData.AllowBody));
        await using var provider = Provider(services => services.AddArgusClient(Configure(server)));

        var client = provider.GetRequiredService<IArgusClient>();
        using (var scope = provider.CreateScope())
        {
            Assert.Same(client, scope.ServiceProvider.GetRequiredService<IArgusClient>());
        }
        for (var i = 0; i < 5; i++)
        {
            Assert.False((await client.EvaluateOtpSendAsync(TestData.FullRequest())).FailOpen);
        }
        Assert.Equal("Bearer " + TestData.ApiKey, server.Last.Header("Authorization"));
        Assert.Equal(1, server.ConnectionCount);
    }

    [Fact]
    public async Task Stopping_the_application_delivers_queued_events()
    {
        await using var server = await StubServer.StartAsync(async context =>
        {
            await Task.Delay(100);
            await StubServer.Reply(202, TestData.AcceptedBody)(context);
        });
        await using (var provider = Provider(services => services.AddArgusClient(Configure(server))))
        {
            var client = provider.GetRequiredService<IArgusClient>();
            for (var i = 0; i < 3; i++)
            {
                Assert.True(client.TryQueueEvent(new OutcomeEvent(OutcomeType.OtpVerify, TestData.DecisionId)));
            }
        }
        Assert.Equal(3, server.RequestCount);
    }

    [Fact]
    public async Task Redirects_are_not_followed()
    {
        await using var elsewhere = await StubServer.StartAsync(StubServer.Reply(200, TestData.AllowBody));
        await using var server = await StubServer.StartAsync(StubServer.Reply(307, "", ("Location", elsewhere.Url)));
        await using var provider = Provider(services => services.AddArgusClient(Configure(server)));
        var decision = await provider.GetRequiredService<IArgusClient>().EvaluateOtpSendAsync(TestData.FullRequest());
        Assert.Equal("http_307", decision.FailOpenReason);
        Assert.Equal(0, elsewhere.RequestCount);
    }

    [Fact]
    public async Task The_http_client_is_configured()
    {
        await using var provider = Provider(services => services.AddArgusClient(o =>
        {
            Fill(o);
            o.ConnectTimeout = TimeSpan.FromMilliseconds(700);
            o.EvaluateTimeout = TimeSpan.FromSeconds(1);
        }));
        var factory = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get(ArgusServiceCollectionExtensions.HttpClientName);
        Assert.Equal(Timeout.InfiniteTimeSpan, factory.HandlerLifetime);
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(ArgusServiceCollectionExtensions.HttpClientName);
        Assert.Equal(Timeout.InfiniteTimeSpan, http.Timeout);

        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(ArgusServiceCollectionExtensions.HttpClientName);
        while (handler is DelegatingHandler outer)
        {
            handler = outer.InnerHandler!;
        }
#if TEST_NETSTANDARD
        Assert.False(Assert.IsType<HttpClientHandler>(handler).AllowAutoRedirect);
#else
        var sockets = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(sockets.AllowAutoRedirect);
        Assert.Equal(TimeSpan.FromMilliseconds(700), sockets.ConnectTimeout);
#endif
    }

    [Fact]
    public async Task The_returned_builder_customizes_the_http_client()
    {
        await using var provider = Provider(services => services
            .AddArgusClient(Fill)
            .ConfigurePrimaryHttpMessageHandler(() => new DelegateHandler(_ => DelegateHandler.Json(TestData.AllowBody))));
        Assert.False((await provider.GetRequiredService<IArgusClient>().EvaluateOtpSendAsync(TestData.FullRequest())).FailOpen);
    }

    [Fact]
    public async Task Options_come_from_configuration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Argus:ApiKey"] = TestData.ApiKey,
            ["Argus:HmacSecret"] = TestData.HmacSecret,
            ["Argus:EvaluateTimeout"] = "00:00:01",
            ["Argus:DefaultCountryIso"] = "ID",
            ["Argus:BreakerFailureThreshold"] = "9",
        }).Build();
        await using var provider = Provider(services =>
        {
            services.AddSingleton<IConfiguration>(configuration);
            services.AddOptions<ArgusClientOptions>().BindConfiguration("Argus");
            services.AddArgusClient();
        });
        var options = ((ArgusClient)provider.GetRequiredService<IArgusClient>()).EffectiveOptions;
        Assert.Equal((TimeSpan.FromSeconds(1), "ID", 9), (options.EvaluateTimeout, options.DefaultCountryIso, options.BreakerFailureThreshold));
    }

    [Fact]
    public async Task Invalid_options_stop_the_application_at_start()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddArgusClient(o =>
        {
            Fill(o);
            o.BaseUrl = "http://api.panoptid.online";
        });
        using var host = builder.Build();
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains("PanoptID Argus", error.Message, StringComparison.Ordinal);
        TestData.AssertNoLeaks(error.ToString());
    }

    [Fact]
    public async Task A_disabled_client_needs_no_secrets()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddArgusClient(o => o.Disabled = true);
        using var host = builder.Build();
        await host.StartAsync();
        var decision = await host.Services.GetRequiredService<IArgusClient>().EvaluateOtpSendAsync(TestData.FullRequest());
        Assert.Equal(ArgusReasons.Disabled, decision.FailOpenReason);
        await host.StopAsync();
    }

    [Fact]
    public async Task Logs_go_to_the_application_without_secrets()
    {
        await using var server = await StubServer.StartAsync(StubServer.Reply(500));
        var sink = new SinkProvider();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(sink));
        // Even when somebody turns the request logging of IHttpClientFactory on again.
        services.AddArgusClient(Configure(server)).AddDefaultLogger();
        await using (var provider = services.BuildServiceProvider())
        {
            await provider.GetRequiredService<IArgusClient>().EvaluateOtpSendAsync(TestData.FullRequest());
        }
        var records = sink.Records.ToArray();
        var warning = Assert.Single(records, r => r.Level == LogLevel.Warning);
        Assert.Equal("Panoptid.Argus", warning.Category);
        Assert.Contains("http_500", warning.Text, StringComparison.Ordinal);
        Assert.Contains(warning.Properties, p => p is { Key: "reason", Value: "http_500" });
        Assert.Contains(warning.Properties, p => p.Key == "{OriginalFormat}");
        Assert.Contains(records, r => r.Text.Contains("Authorization", StringComparison.Ordinal)); // the header is logged ...
        Assert.All(records, r => TestData.AssertNoLeaks(r.Text)); // ... but not its value
        Assert.All(records, r => Assert.DoesNotContain("otp-1", r.Text, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Collaborators_are_taken_from_the_container()
    {
        await using var server = await StubServer.StartAsync(StubServer.Reply(200, TestData.AllowBody));
        await using var provider = Provider(services =>
        {
            services.AddArgusClient(Configure(server));
            services.AddSingleton<IPhoneNormalizer, FixedNormalizer>();
            services.AddSingleton<ICircuitBreaker, ClosedForBusiness>();
        });
        var client = provider.GetRequiredService<IArgusClient>();
        Assert.Equal("+6281200000123", client.NormalizePhone("anything"));
        Assert.Equal(ArgusReasons.BreakerOpen, (await client.EvaluateOtpSendAsync(TestData.FullRequest())).FailOpenReason);
    }

    [Fact]
    public async Task A_client_registered_earlier_is_kept()
    {
        await using var fake = new ArgusClient(new ArgusClientOptions { Disabled = true });
        await using var provider = Provider(services =>
        {
            services.AddSingleton<IArgusClient>(fake);
            services.AddArgusClient(Fill);
            services.AddArgusClient();
        });
        Assert.Same(fake, Assert.Single(provider.GetServices<IArgusClient>()));
    }

    [Fact]
    public async Task The_circuit_breaker_can_be_shared_through_a_distributed_cache()
    {
        await using var server = await StubServer.StartAsync(StubServer.Reply(503));
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        ServiceProvider Process() => Provider(services =>
        {
            services.AddSingleton<IDistributedCache>(cache);
            services.AddArgusDistributedCircuitBreaker();
            services.AddArgusClient(Configure(server));
        });
        await using var first = Process();
        await using var second = Process();
        for (var i = 0; i < 5; i++)
        {
            await first.GetRequiredService<IArgusClient>().EvaluateOtpSendAsync(TestData.FullRequest());
        }
        var decision = await second.GetRequiredService<IArgusClient>().EvaluateOtpSendAsync(TestData.FullRequest());
        Assert.Equal(ArgusReasons.BreakerOpen, decision.FailOpenReason);
        Assert.Equal(5, server.RequestCount);
    }

    [Fact]
    public async Task The_distributed_store_keeps_the_rules_of_the_contract()
    {
        var clock = new TestClock();
        // The cache keeps real time, which barely passes during the test; the store checks the expiry itself.
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        await CircuitBreakerTests.CheckStoreAsync(new DistributedCacheCircuitBreakerStore(cache, () => clock.Now), clock);

        // A foreign or damaged entry counts as none.
        foreach (var value in new[] { "", "x", "1|2", "a|b|c", "-1|0|0", "1|99999999999999999999|1", "1|2|3|4", "\u0661|2|3" })
        {
            await cache.SetStringAsync("k", value);
            var store = new DistributedCacheCircuitBreakerStore(cache, () => clock.Now);
            Assert.Equal(default, await store.LoadAsync("k", default));
            Assert.Equal(1, await store.AddFailureAsync("k", TimeSpan.FromMinutes(1), default));
        }
    }

    [Fact]
    public void Arguments_are_checked()
    {
        Assert.Throws<ArgumentNullException>(() => ((IServiceCollection)null!).AddArgusClient());
        Assert.Throws<ArgumentNullException>(() => ((IServiceCollection)null!).AddArgusClient(Fill));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddArgusClient(null!));
        Assert.Throws<ArgumentNullException>(() => ((IServiceCollection)null!).AddArgusDistributedCircuitBreaker());
    }

    private static ServiceProvider Provider(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        configure(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    private static void Fill(ArgusClientOptions options)
    {
        options.ApiKey = TestData.ApiKey;
        options.HmacSecret = TestData.HmacSecret;
    }

    private static Action<ArgusClientOptions> Configure(StubServer server) => options =>
    {
        Fill(options);
        options.BaseUrl = server.Url;
        options.EvaluateTimeout = options.ConnectTimeout = TimeSpan.FromSeconds(10);
    };

    private sealed class FixedNormalizer : IPhoneNormalizer
    {
        public string Normalize(string phoneNumber, string? countryIso) => "+6281200000123";
    }

    private sealed class ClosedForBusiness : ICircuitBreaker
    {
        public ValueTask<CircuitBreakerPermit> AcquireAsync(CancellationToken cancellationToken) => new(CircuitBreakerPermit.Denied);

        public ValueTask ReportAsync(CircuitBreakerPermit permit, CircuitBreakerOutcome outcome) => default;
    }

    private sealed record Entry(string Category, LogLevel Level, string Text, IReadOnlyList<KeyValuePair<string, object?>> Properties);

    private sealed class SinkProvider : ILoggerProvider
    {
        private readonly List<Entry> _records = new();

        public Entry[] Records
        {
            get
            {
                lock (_records)
                {
                    return _records.ToArray();
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Sink : ILogger
        {
            private readonly SinkProvider _owner;
            private readonly string _category;

            public Sink(SinkProvider owner, string category) => (_owner, _category) = (owner, category);

            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var properties = state as IReadOnlyList<KeyValuePair<string, object?>> ?? Array.Empty<KeyValuePair<string, object?>>();
                lock (_owner._records)
                {
                    _owner._records.Add(new Entry(_category, logLevel, formatter(state, exception) + exception, properties));
                }
            }
        }
    }
}
