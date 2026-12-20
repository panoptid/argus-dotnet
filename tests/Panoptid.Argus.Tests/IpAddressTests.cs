using Xunit;

namespace Panoptid.Argus.Tests;

public sealed class IpAddressTests
{
    [Theory]
    [InlineData("203.0.113.42", "203.0.113.42")]
    [InlineData(" 203.0.113.42\n", "203.0.113.42")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("2001:db8::1", "2001:db8::1")]
    [InlineData("2001:DB8:0:0::1", "2001:db8::1")]
    [InlineData("2001:0DB8:0000:0000:0000:0000:0000:0001", "2001:db8::1")]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2:3:4:5:6")]
    [InlineData("::1", "::1")]
    [InlineData("::ffff:198.51.100.10", "198.51.100.10")] // IPv4-mapped, as dual-stack sockets report it
    [InlineData("::FFFF:c633:640a", "198.51.100.10")]
    public void Addresses_are_canonicalized(string raw, string expected) => Assert.Equal(expected, IpAddresses.Canonicalize(raw));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("203.0.113.42:51234")]
    [InlineData("203.0.113")]
    [InlineData("203.0.113.42/24")]
    [InlineData("203.0.113.42/../x")]
    [InlineData("203.0.113.42?x=1")]
    [InlineData("203.0.113.042")] // octal for some parsers
    [InlineData("203.0.113.256")]
    [InlineData("1")]
    [InlineData("3405803818")]
    [InlineData("0x7f.1")]
    [InlineData("0xCB.0x00.0x71.0x2A")]
    [InlineData("[2001:db8::1]")]
    [InlineData("[2001:db8::1]:443")]
    [InlineData("2001:db8::1/64")]
    [InlineData("fe80::1%eth0")]
    [InlineData("fe80::1%1")]
    [InlineData("::ffff:198.51.100")]
    [InlineData("::ffff:198.51.100.010")]
    [InlineData("2001:db8::1::2")]
    [InlineData("example.com")]
    [InlineData("../../admin")]
    public void Anything_else_is_refused(string? raw) => Assert.Null(IpAddresses.Canonicalize(raw));
}
