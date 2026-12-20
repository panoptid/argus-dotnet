using System;
using System.Net;
using System.Net.Sockets;

namespace Panoptid.Argus;

/// <summary>Reads IP addresses strictly.</summary>
internal static class IpAddresses
{
    /// <summary>
    /// Returns an address for the wire: in canonical form, with IPv4-mapped IPv6 addresses reduced to
    /// IPv4. Returns <see langword="null"/> for anything else, including a port, a zone or a netmask.
    /// </summary>
    /// <remarks>
    /// <see cref="IPAddress.TryParse(string, out IPAddress)"/> alone is too lenient: it accepts
    /// <c>1</c>, <c>0x7f.1</c>, octal numbers, <c>[2001:db8::1]:443</c> and zones.
    /// </remarks>
    public static string? Canonicalize(string? raw)
    {
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text) || text!.Length > 45)
        {
            return null;
        }
        if (text.IndexOf(':') < 0)
        {
            return IsDottedQuad(text) ? text : null;
        }

        foreach (var c in text)
        {
            if (!(Ascii.IsDigit(c) || c is (>= 'a' and <= 'f') or (>= 'A' and <= 'F') or ':' or '.'))
            {
                return null;
            }
        }
        if (text.IndexOf('.') >= 0 && !IsDottedQuad(text.Substring(text.LastIndexOf(':') + 1)))
        {
            return null;
        }
        if (!IPAddress.TryParse(text, out var address) || address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return null;
        }
        return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
    }

    /// <summary>
    /// Tells whether a text is the canonical form of an IPv4 address: four decimal numbers without
    /// leading zeros.
    /// </summary>
    private static bool IsDottedQuad(string text) =>
        IPAddress.TryParse(text, out var address)
        && address.AddressFamily == AddressFamily.InterNetwork
        && string.Equals(address.ToString(), text, StringComparison.Ordinal);
}
