using System;
using System.Net.Http;

namespace Panoptid.Argus.Doctor;

/// <summary>What to check.</summary>
internal sealed class DoctorOptions
{
    /// <summary>An address reserved for documentation, so that nobody real is looked up.</summary>
    public const string DefaultProbeIp = "203.0.113.42";

    public string BaseUrl { get; set; } = ArgusClientOptions.DefaultBaseUrl;

    public string ApiKey { get; set; } = string.Empty;

    public string HmacSecret { get; set; } = string.Empty;

    public string ProbeIp { get; set; } = DefaultProbeIp;

    public int Samples { get; set; } = 20;

    public bool NoNetwork { get; set; }

    /// <summary>Adjusts the HTTP handler, for tests.</summary>
    public Action<SocketsHttpHandler>? ConfigureHandler { get; set; }
}
