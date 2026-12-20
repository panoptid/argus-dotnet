using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Panoptid.Argus.Tests.Support;
using Xunit;

namespace Panoptid.Argus.Tests;

public sealed class EntityHasherTests
{
    private static readonly EntityHasher Hasher = new(TestData.HmacSecret, "v1");

    /// <summary>
    /// The vectors of the integration guide, shared by every PanoptID SDK. Changing one resets the history
    /// Argus has accumulated for every identifier.
    /// </summary>
    [Fact]
    public void Golden_vectors_match()
    {
        Assert.Equal(TestData.PhoneHash, Hasher.HashPhone("+12025550100"));
        Assert.Equal(TestData.AccountHash, Hasher.HashAccount("user_42@example.com"));
        Assert.Equal(TestData.DeviceHash, Hasher.HashDevice("dev-9f8e7d6c"));
    }

    [Fact]
    public void Identifiers_are_trimmed_and_accounts_lower_cased()
    {
        Assert.Equal(TestData.AccountHash, Hasher.HashAccount(" \t\r\n\0\vUser_42@Example.COM\n "));
        Assert.Equal(TestData.DeviceHash, Hasher.HashDevice("\n dev-9f8e7d6c\t\v\0"));
        Assert.NotEqual(Hasher.HashDevice("ABC"), Hasher.HashDevice("abc"));
    }

    [Theory]
    [InlineData("\u00a0")] // no-break space
    [InlineData("\u3000")] // ideographic space
    [InlineData("\u0085")] // next line
    [InlineData("\u200b")] // zero width space
    [InlineData("\ufeff")] // byte order mark
    [InlineData("\f")] // form feed is ASCII, but not part of the specification
    public void Other_whitespace_is_part_of_the_identifier(string space)
    {
        Assert.Equal(space + "a" + space, EntityHasher.CanonicalAccount(space + "A" + space));
        Assert.Equal(space + "A" + space, EntityHasher.CanonicalDevice(space + "A" + space));
    }

    [Theory]
    [InlineData("\u00c0\u0130I", "\u00c0\u0130i")] // neither A-grave nor the dotted capital I change
    [InlineData("\u212a", "\u212a")] // the Kelvin sign lower-cases to k in Unicode
    [InlineData("[\\]^_`{|}~@", "[\\]^_`{|}~@")] // the neighbours of A-Z
    [InlineData("AZ", "az")]
    public void Only_ascii_letters_are_lower_cased(string input, string expected) =>
        Assert.Equal(expected, EntityHasher.CanonicalAccount(input));

    [Fact]
    public void The_culture_does_not_matter()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            // "I".ToLower() is a dotless i in Turkish.
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            Assert.Equal("title", EntityHasher.CanonicalAccount("TITLE"));
            Assert.Equal(TestData.AccountHash, Hasher.HashAccount("USER_42@EXAMPLE.COM"));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void Text_is_hashed_as_utf8() =>
        // printf 'account:\xc3\xa9' | openssl dgst -sha256 -hmac key
        Assert.Equal(
            "v1:" + OpenSslStyleHmac("key", "account:\u00e9"),
            new EntityHasher("key").HashAccount("\u00e9"));

    [Fact]
    public void Kinds_do_not_collide() =>
        Assert.Equal(3, new[] { Hasher.HashPhone("42"), Hasher.HashAccount("42"), Hasher.HashDevice("42") }.Distinct().Count());

    [Fact]
    public void The_key_version_is_only_a_label() =>
        Assert.Equal("v27" + TestData.PhoneHash[2..], new EntityHasher(TestData.HmacSecret, "v27").HashPhone(TestData.Phone));

    [Fact]
    public void The_secret_is_used_byte_for_byte() =>
        Assert.NotEqual(Hasher.HashPhone("42"), new EntityHasher(TestData.HmacSecret + "\n").HashPhone("42"));

    [Theory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("v")]
    [InlineData("v0")]
    [InlineData("v01")]
    [InlineData("V1")]
    [InlineData("v1\n")]
    [InlineData("v1a")]
    [InlineData("v\u0661")] // an Arabic digit
    [InlineData(null)]
    public void Bad_key_versions_are_refused(string? version) =>
        Assert.Throws<ArgusConfigurationException>(() => new EntityHasher("secret", version!));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void An_empty_secret_is_refused(string? secret) =>
        Assert.Throws<ArgusConfigurationException>(() => new EntityHasher(secret!));

    [Fact]
    public void The_secret_is_never_printed()
    {
        Assert.Equal("EntityHasher { KeyVersion = v1 }", Hasher.ToString());
        TestData.AssertNoLeaks(JsonSerializer.Serialize(Hasher));
    }

    [Fact]
    public void Concurrent_use_gives_the_same_hashes() =>
        Assert.All(
            Enumerable.Range(0, 2000).AsParallel().WithDegreeOfParallelism(16).Select(_ => Hasher.HashPhone(TestData.Phone)).ToArray(),
            hash => Assert.Equal(TestData.PhoneHash, hash));

    private static string OpenSslStyleHmac(string key, string message)
    {
        // Written out from RFC 2104, so that the test does not repeat the implementation.
        var block = new byte[64];
        System.Text.Encoding.ASCII.GetBytes(key).CopyTo(block, 0);
        var inner = block.Select(b => (byte)(b ^ 0x36)).Concat(System.Text.Encoding.UTF8.GetBytes(message)).ToArray();
        var outer = block.Select(b => (byte)(b ^ 0x5c)).Concat(System.Security.Cryptography.SHA256.HashData(inner)).ToArray();
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(outer)).ToLowerInvariant();
    }
}
