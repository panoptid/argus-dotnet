using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Panoptid.Argus;

/// <summary>
/// What Argus knows about an IP address. A section is <see langword="null"/> when its data set has no
/// record for the address or is not available.
/// </summary>
public sealed class NetIntel
{
    /// <summary>The address, in canonical form.</summary>
    [JsonPropertyName("ip")]
    public string Ip { get; set; } = string.Empty;

    /// <summary>The location of the address.</summary>
    [JsonPropertyName("geo")]
    public NetIntelGeo? Geo { get; set; }

    /// <summary>The autonomous system that announces the address.</summary>
    [JsonPropertyName("network")]
    public NetIntelNetwork? Network { get; set; }

    /// <summary>The kind of network the address belongs to.</summary>
    [JsonPropertyName("net_type")]
    public NetIntelNetType? NetType { get; set; }

    /// <summary>
    /// Names missing or stale data sets, for example <c>geo_stale</c>. It is <c>private_ip</c> for an
    /// address that is not publicly routable.
    /// </summary>
    [JsonPropertyName("degraded_signals")]
    public IReadOnlyList<string> DegradedSignals { get; set; } = Array.Empty<string>();
}

/// <summary>The location of an address.</summary>
public sealed class NetIntelGeo
{
    /// <summary>The ISO 3166-1 alpha-2 country.</summary>
    [JsonPropertyName("country_iso")]
    public string? CountryIso { get; set; }

    /// <summary>The city, in English.</summary>
    [JsonPropertyName("city")]
    public string? City { get; set; }

    /// <summary>The latitude in degrees.</summary>
    [JsonPropertyName("latitude")]
    public double? Latitude { get; set; }

    /// <summary>The longitude in degrees.</summary>
    [JsonPropertyName("longitude")]
    public double? Longitude { get; set; }
}

/// <summary>The autonomous system that announces an address.</summary>
public sealed class NetIntelNetwork
{
    /// <summary>
    /// The AS number. 0 means that the range is not routed on the public internet.
    /// </summary>
    [JsonPropertyName("asn")]
    public long Asn { get; set; }

    /// <summary>The name of the organization.</summary>
    [JsonPropertyName("organization")]
    public string? Organization { get; set; }

    /// <summary>The ISO 3166-1 alpha-2 country where the AS is registered.</summary>
    [JsonPropertyName("registered_country")]
    public string? RegisteredCountry { get; set; }
}

/// <summary>Classifies the network an address belongs to.</summary>
public sealed class NetIntelNetType
{
    /// <summary>
    /// <c>hosting</c>, <c>residential</c>, <c>mobile</c>, <c>vpn</c>, <c>corp</c>, <c>edu</c> or
    /// <c>unknown</c>.
    /// </summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    /// <summary>The address is a Tor exit.</summary>
    [JsonPropertyName("is_tor")]
    public bool IsTor { get; set; }

    /// <summary>The address belongs to a cloud provider.</summary>
    [JsonPropertyName("is_cloud")]
    public bool IsCloud { get; set; }

    /// <summary>The cloud provider, or an empty text.</summary>
    [JsonPropertyName("cloud_provider")]
    public string? CloudProvider { get; set; }

    /// <summary>The type of the network in peering databases, or an empty text.</summary>
    [JsonPropertyName("peering_type")]
    public string? PeeringType { get; set; }
}
