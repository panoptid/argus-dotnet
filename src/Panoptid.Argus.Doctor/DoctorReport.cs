using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace Panoptid.Argus.Doctor;

/// <summary>The result of a check.</summary>
internal static class CheckStatus
{
    public const string Ok = "ok";
    public const string Info = "info";
    public const string Warn = "warn";
    public const string Fail = "fail";
}

/// <summary>One check.</summary>
internal sealed record Check(string Id, string Status, string Message);

/// <summary>95th percentiles in milliseconds.</summary>
internal sealed record Latency(long ColdConnectP95, long ColdTotalP95, long KeepAliveP95);

/// <summary>Timeouts in milliseconds.</summary>
internal sealed record Recommendation(
    long ConnectTimeout,
    [property: JsonPropertyName("eval_timeout")] long EvaluateTimeout,
    long EventsTimeout);

/// <summary>Everything argus-doctor found out.</summary>
internal sealed class DoctorReport
{
    public const int CurrentSchemaVersion = 2;

    public const string SdkName = "argus-dotnet";

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public string Sdk { get; init; } = SdkName;

    public string Version { get; init; } = ArgusSdk.Version;

    public string BaseUrl { get; set; } = string.Empty;

    public bool Ok => Checks.TrueForAll(check => check.Status != CheckStatus.Fail);

    public List<Check> Checks { get; init; } = new();

    [JsonPropertyName("latency_ms")]
    public Latency? Latency { get; set; }

    [JsonPropertyName("recommended_timeouts_ms")]
    public Recommendation? Recommendation { get; set; }

    public void Add(string id, string status, string message) =>
        Checks.Add(new Check(id, status, Redactor.Sanitize(message)));

    public async Task PrintAsync(TextWriter output)
    {
        await output.WriteLineAsync($"PanoptID Argus doctor ({Sdk} {Version})");
        await output.WriteLineAsync($"Endpoint: {Redactor.Sanitize(BaseUrl)}");
        await output.WriteLineAsync();
        foreach (var check in Checks)
        {
            var label = check.Status switch
            {
                CheckStatus.Ok => "[ OK ]",
                CheckStatus.Info => "[INFO]",
                CheckStatus.Warn => "[WARN]",
                _ => "[FAIL]",
            };
            await output.WriteLineAsync($"{label} {check.Id,-12} {Redactor.Sanitize(check.Message)}");
        }
        if (Recommendation is { } timeouts)
        {
            await output.WriteLineAsync(
                $$"""

                Recommended timeouts for this host:

                    new ArgusClientOptions
                    {
                        ConnectTimeout = TimeSpan.FromMilliseconds({{timeouts.ConnectTimeout}}),
                        EvaluateTimeout = TimeSpan.FromMilliseconds({{timeouts.EvaluateTimeout}}),
                        EventsTimeout = TimeSpan.FromMilliseconds({{timeouts.EventsTimeout}}),
                    }
                """);
        }
        await output.WriteLineAsync();
        await output.WriteLineAsync(
            $"Result: {(Ok ? "OK" : "FAILED")} ({Count(CheckStatus.Fail)} failed, {Count(CheckStatus.Warn)} warnings)");
    }

    private int Count(string status) => Checks.Count(check => check.Status == status);
}

/// <summary>Writes the report as JSON.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DoctorReport))]
internal sealed partial class ReportJson : JsonSerializerContext
{
    /// <summary>Leaves characters such as <c>+</c> alone: the report is not embedded in HTML.</summary>
    public static ReportJson CreateReadable() => new(new JsonSerializerOptions(Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}
