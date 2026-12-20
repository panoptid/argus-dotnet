using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Panoptid.Argus.DependencyInjection;

/// <summary>
/// Builds the client when the host starts, so that a mistake in its configuration or its dependencies,
/// such as a missing <c>IDistributedCache</c>, stops the start instead of failing the first request.
/// </summary>
internal sealed class ArgusStartupCheck : IHostedService
{
    private readonly IServiceProvider _services;

    public ArgusStartupCheck(IServiceProvider services) => _services = services;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = _services.GetRequiredService<IArgusClient>();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
