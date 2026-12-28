using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Panoptid.Argus.Doctor;

/// <summary>Reads the options, runs the checks and prints the report.</summary>
internal static class CommandLine
{
    private const int ExitOk = 0;
    private const int ExitFailed = 1;
    private const int ExitUsage = 2;

    private const string Usage = $"""
        Usage: argus-doctor [options]

        Checks reachability, latency, API key, hashing and clock skew, and recommends timeouts.
        Run it on the host that will run your application. It only reads, and prints no secret.

        Options:
          --base-url <url>   Argus endpoint (environment ARGUS_BASE_URL, default {ArgusClientOptions.DefaultBaseUrl})
          --api-key <key>    API key; prefer the environment variable ARGUS_API_KEY,
                             command lines are visible to other users of the host
          --probe-ip <ip>    address to look up, default {DoctorOptions.DefaultProbeIp}, which is reserved for documentation
          --samples <n>      measured requests per connection mode, 3 to 100, default 20
          --no-network       skip network, latency, API key and clock checks
          --json             print the report as JSON
          --version          print the version and exit
          --help             print this text and exit

        The environment variable ARGUS_HMAC_SECRET, if set, is checked for its length only.
        Exit status: 0 when no check failed, 1 when one did, 2 on a usage error.
        """;

    public static async Task<int> RunAsync(
        string[] args,
        Func<string, string?> environment,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        var options = new DoctorOptions
        {
            BaseUrl = NullIfEmpty(environment("ARGUS_BASE_URL")) ?? ArgusClientOptions.DefaultBaseUrl,
            ApiKey = environment("ARGUS_API_KEY") ?? string.Empty,
            HmacSecret = environment("ARGUS_HMAC_SECRET") ?? string.Empty,
        };
        var json = false;

        for (var i = 0; i < args.Length; i++)
        {
            // Both "--name value" and "--name=value" work.
            var split = args[i].StartsWith("--", StringComparison.Ordinal) ? args[i].IndexOf('=') : -1;
            var name = split < 0 ? args[i] : args[i][..split];
            var value = split < 0 ? null : args[i][(split + 1)..];
            switch (name)
            {
                case "--help" or "-h":
                    await output.WriteLineAsync(Usage);
                    return ExitOk;
                case "--version":
                    await output.WriteLineAsync("argus-doctor " + ArgusSdk.Version);
                    return ExitOk;
                case "--json":
                    json = true;
                    continue;
                case "--no-network":
                    options.NoNetwork = true;
                    continue;
                case "--base-url" or "--api-key" or "--probe-ip" or "--samples":
                    value ??= i + 1 < args.Length ? args[++i] : null;
                    break;
                default:
                    // The argument is not repeated: it could be a misplaced API key.
                    await error.WriteLineAsync($"argus-doctor: argument {i + 1} is not an option; see --help");
                    return ExitUsage;
            }
            if (string.IsNullOrEmpty(value))
            {
                await error.WriteLineAsync($"argus-doctor: {name} needs a value");
                return ExitUsage;
            }
            switch (name)
            {
                case "--base-url":
                    options.BaseUrl = value;
                    break;
                case "--api-key":
                    options.ApiKey = value;
                    break;
                case "--probe-ip":
                    if (IpAddresses.Canonicalize(value) is not { } ip)
                    {
                        await error.WriteLineAsync("argus-doctor: --probe-ip needs an IPv4 or IPv6 address");
                        return ExitUsage;
                    }
                    options.ProbeIp = ip;
                    break;
                default:
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var samples))
                    {
                        await error.WriteLineAsync("argus-doctor: --samples needs a number");
                        return ExitUsage;
                    }
                    options.Samples = Math.Clamp(samples, 3, 100);
                    break;
            }
        }

        DoctorReport report;
        try
        {
            report = await new ArgusDoctor(options).RunAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("argus-doctor: interrupted");
            return ExitFailed;
        }
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(report, ReportJson.CreateReadable().DoctorReport));
        }
        else
        {
            await report.PrintAsync(output);
        }
        return report.Ok ? ExitOk : ExitFailed;
    }

    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;
}
