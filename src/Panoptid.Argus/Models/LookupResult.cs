using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Panoptid.Argus;

/// <summary>Adjusts an <see cref="IArgusClient.LookupAsync"/> call.</summary>
public sealed class LookupOptions
{
    /// <summary>
    /// The language of country and continent names: <c>en</c> (the default), <c>de</c>, <c>es</c>,
    /// <c>fr</c>, <c>ja</c>, <c>pt-BR</c>, <c>ru</c> or <c>zh-CN</c>.
    /// </summary>
    public string? Locale { get; set; }

    /// <summary>
    /// Also returns the full served record in <see cref="LookupResult.Extended"/>.
    /// </summary>
    public bool Extended { get; set; }
}

/// <summary>
/// The public geolocation record of an address. Absent data is <see langword="null"/> or empty.
/// </summary>
public sealed class LookupResult
{
    /// <summary>The address, in canonical form.</summary>
    [JsonPropertyName("ip")]
    public string Ip { get; set; } = string.Empty;

    /// <summary>The country.</summary>
    [JsonPropertyName("country")]
    public LookupCountry? Country { get; set; }

    /// <summary>The continent.</summary>
    [JsonPropertyName("continent")]
    public LookupContinent? Continent { get; set; }

    /// <summary>The city.</summary>
    [JsonPropertyName("city")]
    public LookupCity? City { get; set; }

    /// <summary>The regions, from large to small.</summary>
    [JsonPropertyName("subdivisions")]
    public IReadOnlyList<LookupSubdivision> Subdivisions { get; set; } = Array.Empty<LookupSubdivision>();

    /// <summary>The postal code.</summary>
    [JsonPropertyName("postal")]
    public LookupPostal? Postal { get; set; }

    /// <summary>The coordinates.</summary>
    [JsonPropertyName("location")]
    public LookupLocation? Location { get; set; }

    /// <summary>The autonomous system.</summary>
    [JsonPropertyName("network")]
    public LookupNetwork? Network { get; set; }

    /// <summary>The full served record, only with <see cref="LookupOptions.Extended"/>.</summary>
    [JsonPropertyName("extended")]
    public IReadOnlyDictionary<string, JsonElement>? Extended { get; set; }
}

/// <summary>A country.</summary>
public sealed class LookupCountry
{
    /// <summary>The ISO 3166-1 alpha-2 code.</summary>
    [JsonPropertyName("iso_code")]
    public string? IsoCode { get; set; }

    /// <summary>The name in the requested language.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }
}

/// <summary>A continent.</summary>
public sealed class LookupContinent
{
    /// <summary>The two-letter code.</summary>
    [JsonPropertyName("code")]
    public string? Code { get; set; }

    /// <summary>The name in the requested language.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }
}

/// <summary>A city.</summary>
public sealed class LookupCity
{
    /// <summary>The name, always in English.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }
}

/// <summary>A region.</summary>
public sealed class LookupSubdivision
{
    /// <summary>The code within the country.</summary>
    [JsonPropertyName("iso_code")]
    public string? IsoCode { get; set; }

    /// <summary>The name, always in English.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }
}

/// <summary>A postal code.</summary>
public sealed class LookupPostal
{
    /// <summary>The code.</summary>
    [JsonPropertyName("code")]
    public string? Code { get; set; }
}

/// <summary>Coordinates.</summary>
public sealed class LookupLocation
{
    /// <summary>The latitude in degrees.</summary>
    [JsonPropertyName("latitude")]
    public double Latitude { get; set; }

    /// <summary>The longitude in degrees.</summary>
    [JsonPropertyName("longitude")]
    public double Longitude { get; set; }

    /// <summary>The radius of uncertainty in kilometres.</summary>
    [JsonPropertyName("accuracy_radius_km")]
    public int? AccuracyRadiusKm { get; set; }

    /// <summary>The IANA time zone.</summary>
    [JsonPropertyName("time_zone")]
    public string? TimeZone { get; set; }
}

/// <summary>The autonomous system of an address.</summary>
public sealed class LookupNetwork
{
    /// <summary>The AS number.</summary>
    [JsonPropertyName("asn")]
    public long Asn { get; set; }

    /// <summary>The name of the AS.</summary>
    [JsonPropertyName("as_name")]
    public string? AsName { get; set; }

    /// <summary>The ISO 3166-1 alpha-2 country where the AS is registered.</summary>
    [JsonPropertyName("as_country")]
    public string? AsCountry { get; set; }

    /// <summary>
    /// <see langword="false"/> when the range is not routed on the public internet.
    /// </summary>
    [JsonPropertyName("routed")]
    public bool Routed { get; set; }
}
