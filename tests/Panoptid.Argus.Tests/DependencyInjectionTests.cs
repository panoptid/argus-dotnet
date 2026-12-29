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

#if !TEST_NETSTANDARD
    [Fact]
    public async Task The_connect_timeout_never_exceeds_the_evaluation_timeout()
    {
        await using var provider = Provider(services => services.AddArgusClient(o =>
        {
            Fill(o);
            o.ConnectTimeout = TimeSpan.FromSeconds(2);
            o.EvaluateTimeout = TimeSpan.FromSeconds(1);
        }));
        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(ArgusServiceCollectionExtensions.HttpClientName);
        while (handler is DelegatingHandler outer)
        {
            handler = outer.InnerHandler!;
        }
        Assert.Equal(TimeSpan.FromSeconds(1), Assert.IsType<SocketsHttpHandler>(handler).ConnectTimeout);
    }
#endif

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
            ["Argus:BreakerMisconfigurationThreshold"] = "3",
            ["Argus:BreakerMaxRetryAfter"] = "00:01:00",
        }).Build();
        await using var provider = Provider(services =>
        {
            services.AddSingleton<IConfiguration>(configuration);
            services.AddOptions<ArgusClientOptions>().BindConfiguration("Argus");
            services.AddArgusClient();
        });
        var options = ((ArgusClient)provider.GetRequiredService<IArgusClient>()).EffectiveOptions;
        Assert.Equal(
            (TimeSpan.FromSeconds(1), "ID", 9, 3, TimeSpan.FromMinutes(1)),
            (options.EvaluateTimeout, options.DefaultCountryIso, options.BreakerFailureThreshold, options.BreakerMisconfigurationThreshold, options.BreakerMaxRetryAfter));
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

    /// <summary>
    /// A bare number in a configuration file is a number of days. The client would clamp it quietly;
    /// the host refuses to start instead.
    /// </summary>
    [Theory]
    [InlineData("ConnectTimeout", "300")]
    [InlineData("EvaluateTimeout", "500")]
    [InlineData("EventsTimeout", "00:00:00.005")]
    [InlineData("NetIntelTimeout", "00:01:00")]
    [InlineData("BreakerOpenDuration", "15")]
    [InlineData("BreakerOpenDuration", "00:00:00.100")]
    [InlineData("BreakerMaxRetryAfter", "30")]
    [InlineData("BreakerMaxRetryAfter", "00:00:00.100")]
    [InlineData("BreakerMaxRetryAfter", "00:05:01")]
    public async Task Absurd_time_spans_stop_the_application_at_start(string name, string value)
    {
        using var host = HostWith(new() { [name] = value });
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains("PanoptID Argus: " + name + " is ", error.Message, StringComparison.Ordinal);
        Assert.Contains("means days", error.Message, StringComparison.Ordinal);
        TestData.AssertNoLeaks(error.ToString());
    }

    [Theory]
    [InlineData("0", "00:00:00", "00:00:00")]
    [InlineData("00:00:00.500", "00:00:05", "00:00:30")]
    [InlineData("00:00:10", "01:00:00", "00:05:00")]
    public async Task Sensible_time_spans_start(string timeout, string openDuration, string maxRetryAfter)
    {
        using var host = HostWith(new()
        {
            ["ConnectTimeout"] = timeout,
            ["EvaluateTimeout"] = timeout,
            ["EventsTimeout"] = timeout,
            ["NetIntelTimeout"] = timeout,
            ["BreakerOpenDuration"] = openDuration,
            ["BreakerMaxRetryAfter"] = maxRetryAfter,
        });
        await host.StartAsync();
        await host.StopAsync();
    }

    [Fact]
    public async Task A_disabled_client_does_not_check_its_time_spans()
    {
        using var host = HostWith(new() { ["Disabled"] = "true", ["EvaluateTimeout"] = "300" });
        await host.StartAsync();
        await host.StopAsync();
    }

    [Fact]
    public async Task The_client_is_built_at_start()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddArgusDistributedCircuitBreaker();
        builder.Services.AddArgusClient(Fill);
        using var host = builder.Build();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
        Assert.Contains("IDistributedCache", error.Message, StringComparison.Ordinal);

        builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddDistributedMemoryCache();
        builder.Services.AddArgusDistributedCircuitBreaker();
        builder.Services.AddArgusClient(Fill);
        builder.Services.AddArgusClient(Fill);
        using var working = builder.Build();
        Assert.Single(working.Services.GetServices<IHostedService>(), s => s is ArgusStartupCheck);
        await working.StartAsync();
        await working.StopAsync();
    }

    [Fact]
    public void The_validator_knows_the_ranges_of_the_client()
    {
        Assert.Equal(ArgusClientOptions.MinBreakerOpenDuration, ArgusClientOptionsValidator.MinBreakerOpenDuration);
        Assert.Equal(ArgusClientOptions.MaxBreakerOpenDuration, ArgusClientOptionsValidator.MaxBreakerOpenDuration);
        Assert.Equal(ArgusClientOptions.MinBreakerMaxRetryAfter, ArgusClientOptionsValidator.MinBreakerMaxRetryAfter);
        Assert.Equal(ArgusClientOptions.MaxBreakerMaxRetryAfter, ArgusClientOptionsValidator.MaxBreakerMaxRetryAfter);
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
        var client = first.GetRequiredService<IArgusClient>();
        for (var i = 0; i < 5; i++)
        {
            await client.EvaluateOtpSendAsync(TestData.FullRequest());
            await client.FlushAsync(); // the failure reaches the cache in the background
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
    public async Task The_distributed_store_clamps_far_future_timestamps_without_sliding_and_saturates_failures()
    {
        var clock = new TestClock();
        var cache = new RecordingDistributedCache();
        var store = new DistributedCacheCircuitBreakerStore(cache, () => clock.Now);

        // 1. Legitimate peer openUntil / expires within skew slack (1h + 1m / 1h + 2m) are preserved verbatim.
        var skewOpen = clock.Now + TimeSpan.FromMinutes(60) + TimeSpan.FromSeconds(30);
        var skewExpires = clock.Now + TimeSpan.FromMinutes(61) + TimeSpan.FromSeconds(30);
        await cache.SetStringAsync("skew", $"5|{skewOpen.ToUnixTimeMilliseconds()}|{skewExpires.ToUnixTimeMilliseconds()}");
        var skewLoaded = await store.LoadAsync("skew", default);
        Assert.Equal(5, skewLoaded.Failures);
        Assert.Equal(skewOpen, skewLoaded.OpenUntil);

        // 2. Corrupt far-future openUntil & expires (+10 years) are clamped on read to MaxOpenDuration / MaxEntryLifetime
        //    and do NOT slide forward on subsequent reads as time advances.
        var t0 = clock.Now;
        var farFuture = t0.AddYears(10).ToUnixTimeMilliseconds();
        await cache.SetStringAsync("corrupt", $"5|{farFuture}|{farFuture}");

        var first = await store.LoadAsync("corrupt", default);
        var expectedOpen = t0 + DistributedCacheCircuitBreakerStore.MaxOpenDuration;
        Assert.Equal(5, first.Failures);
        Assert.Equal(expectedOpen, first.OpenUntil);

        clock.Advance(TimeSpan.FromMinutes(30));
        var second = await store.LoadAsync("corrupt", default);
        Assert.Equal(expectedOpen, second.OpenUntil);

        // After MaxOpenDuration (1h01m), openUntil is in the past; after MaxEntryLifetime (1h02m), entry expires to default.
        clock.Advance(TimeSpan.FromMinutes(31));
        var atOpenEnd = await store.LoadAsync("corrupt", default);
        Assert.Equal(5, atOpenEnd.Failures);
        Assert.Equal(expectedOpen, atOpenEnd.OpenUntil);

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(default, await store.LoadAsync("corrupt", default));

        // 3. OpenAsync / AddFailureAsync with absurd timestamps or TTLs clamp persisted values and cache TTL.
        var writeStart = clock.Now;
        await store.OpenAsync("huge", new CircuitBreakerState(5, DateTimeOffset.MaxValue), TimeSpan.MaxValue, default);
        Assert.NotNull(cache.LastOptions);
        Assert.Equal(DistributedCacheCircuitBreakerStore.MaxEntryLifetime, cache.LastOptions!.AbsoluteExpirationRelativeToNow);
        var hugeLoaded = await store.LoadAsync("huge", default);
        Assert.Equal(5, hugeLoaded.Failures);
        Assert.Equal(writeStart + DistributedCacheCircuitBreakerStore.MaxOpenDuration, hugeLoaded.OpenUntil);

        // 4. int.MaxValue failure count saturates instead of overflowing to a negative integer.
        var validExpires = (clock.Now + TimeSpan.FromMinutes(5)).ToUnixTimeMilliseconds();
        await cache.SetStringAsync("max", $"{int.MaxValue}|0|{validExpires}");
        Assert.Equal(int.MaxValue, await store.AddFailureAsync("max", TimeSpan.FromMinutes(1), default));
        Assert.Equal(int.MaxValue, (await store.LoadAsync("max", default)).Failures);
    }

    [Fact]
    public async Task Distributed_store_corrupt_far_future_entry_clamps_to_one_hour_end_to_end()
    {
        var clock = new TestClock();
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var distributed = new DistributedCacheCircuitBreakerStore(cache, () => clock.Now);
        await using var server = await StubServer.StartAsync(StubServer.Reply(200, TestData.AllowBody));
        await using var f = Fixture.Attach(server, clock, o => o.BreakerFailureThreshold = 3, d =>
        {
            d.CircuitBreakerStore = distributed;
            d.CircuitBreakerStoreTimeout = TimeSpan.FromSeconds(5);
        });

        var key = StoreCircuitBreaker.KeyFor(server.Url, TestData.ApiKey, "evaluate");
        var farFuture = clock.Now.AddYears(10).ToUnixTimeMilliseconds();
        await cache.SetStringAsync(key, $"3|{farFuture}|{farFuture}");

        // First observation clamps to 1h (matching Go/TS) and does not slide forward at t+30m or t+59m.
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        clock.Advance(TimeSpan.FromMinutes(30));
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);
        clock.Advance(TimeSpan.FromMinutes(29) + TimeSpan.FromSeconds(59));
        await f.ExpectAsync(ArgusReasons.BreakerOpen, reached: false);

        // At t+1h, half-open probe succeeds and closes cleanly.
        clock.Advance(TimeSpan.FromSeconds(1));
        await f.ExpectAsync(null, reached: true);
        await f.Client.FlushAsync();
        Assert.Equal(1, f.Logs.Count(ArgusLogLevel.Information, "recovered"));
        await f.ExpectAsync(null, reached: true);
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

    /// <summary>A host whose options come from an <c>Argus</c> configuration section.</summary>
    private static IHost HostWith(Dictionary<string, string?> section)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(section
            .Select(p => new KeyValuePair<string, string?>("Argus:" + p.Key, p.Value))
            .Append(new("Argus:ApiKey", TestData.ApiKey))
            .Append(new("Argus:HmacSecret", TestData.HmacSecret)));
        builder.Services.AddOptions<ArgusClientOptions>().BindConfiguration("Argus");
        builder.Services.AddArgusClient();
        return builder.Build();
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

    private sealed class RecordingDistributedCache : IDistributedCache
    {
        private readonly Dictionary<string, byte[]> _entries = new(StringComparer.Ordinal);

        public DistributedCacheEntryOptions? LastOptions { get; private set; }

        public byte[]? Get(string key) => _entries.TryGetValue(key, out var value) ? value : null;

        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult(Get(key));

        public void Refresh(string key)
        {
        }

        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

        public void Remove(string key) => _entries.Remove(key);

        public Task RemoveAsync(string key, CancellationToken token = default)
        {
            Remove(key);
            return Task.CompletedTask;
        }

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
        {
            _entries[key] = value;
            LastOptions = options;
        }

        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            Set(key, value, options);
            return Task.CompletedTask;
        }
    }
}
