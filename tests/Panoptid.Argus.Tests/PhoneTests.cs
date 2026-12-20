using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Panoptid.Argus.Tests;

/// <summary>Every phone number in this file is synthetic.</summary>
public sealed class PhoneTests
{
    private static readonly DefaultPhoneNormalizer Normalizer = new();

    [Theory]
    [InlineData("+6281200000123", "", "+6281200000123")]
    [InlineData("+62 812-0000-0123", "", "+6281200000123")]
    [InlineData("+62.812.0000.0123", "", "+6281200000123")]
    [InlineData("+6281200000123", "RU", "+6281200000123")] // international ignores the country
    [InlineData("0062 812 0000 0123", "", "+6281200000123")]
    [InlineData("0062 812 0000 0123", "RU", "+6281200000123")]
    [InlineData("+44 (0) 7700 900123", "", "+447700900123")] // bracketed trunk zero
    [InlineData("+44 ( 0\t) 7700 900123", "", "+447700900123")]
    [InlineData("0044 (0) 7700 900123", "", "+447700900123")]
    [InlineData("6281200000123", "", "+6281200000123")] // digits only are international
    [InlineData("+1 (202) 555-0100", "", "+12025550100")]
    [InlineData("8 (900) 000-01-23", "RU", "+79000000123")]
    [InlineData("8 700 000 01 23", "KZ", "+77000000123")]
    [InlineData("8 (900) 000-01-23", "ru", "+79000000123")]
    [InlineData("89000000123", "", "+89000000123")] // 8 without a country is left alone
    [InlineData("89000000123", "VN", null)] // nor read as a number of another country
    [InlineData("84912345678", "", "+84912345678")] // Vietnam is not rewritten to +7
    [InlineData("85512345678", "KH", "+85512345678")] // nor Cambodia
    [InlineData("8613800000123", "CN", "+8613800000123")] // nor China
    [InlineData("8900000012", "RU", "+78900000012")] // ten-digit national number without trunk prefix (e.g. 812 Saint Petersburg)
    [InlineData("916 123 45 67", "RU", "+79161234567")] // a national number without the trunk prefix
    [InlineData("701 123 45 67", "KZ", "+77011234567")]
    [InlineData("29 000 01 23", "BY", "+375290000123")]
    [InlineData("375 29 000 01 23", "BY", "+375290000123")]
    [InlineData("7011234567", "RU", "+77011234567")] // +7 is shared with Kazakhstan, as with the trunk prefix
    [InlineData("8 701 123 45 67", "RU", "+77011234567")]
    [InlineData("79000000", "RU", null)]
    [InlineData("79000000123", "RU", "+79000000123")]
    [InlineData("0812-0000-0123", "ID", "+6281200000123")]
    [InlineData("0912 345 678", "VN", "+84912345678")]
    [InlineData("012 345 678", "KH", "+85512345678")]
    [InlineData("0917 123 4567", "PH", "+639171234567")]
    [InlineData("01712-345678", "BD", "+8801712345678")]
    [InlineData("0912 000 0123", "IR", "+989120000123")]
    [InlineData("0803 000 0123", "NG", "+2348030000123")]
    [InlineData("07700 900123", "GB", "+447700900123")]
    [InlineData("8 029 000-01-23", "BY", "+375290000123")] // trunk 80
    [InlineData("08120000123", "", null)] // a national format needs a country
    [InlineData("2025550100", "US", "+12025550100")] // a national number of the North American plan
    [InlineData("(202) 555-0100", "US", "+12025550100")] // not Egypt (+20)
    [InlineData("1 (202) 555-0100", "US", "+12025550100")]
    [InlineData("416 555 0100", "CA", "+14165550100")]
    [InlineData("809 555 0100", "DO", "+18095550100")]
    [InlineData("1025550100", "US", null)] // area codes start with 2 to 9
    [InlineData("2021550100", "US", null)] // and so do exchange codes
    [InlineData("11025550100", "US", null)] // with calling code and invalid area code
    [InlineData("202555010", "US", null)]
    [InlineData("12025550100", "", "+12025550100")]
    [InlineData("2025550100", "", "+2025550100")] // without a country, digits are international
    [InlineData("8123456789", "ID", null)] // not Japan (+81)
    [InlineData("84912345678", "ID", null)] // foreign number without plus is not guessed
    [InlineData("6281200000123", "ID", "+6281200000123")] // the country's own calling code
    [InlineData("9876543210", "IN", "+919876543210")] // India fixed 10-digit national number, not Iran (+98)
    [InlineData("9123456789", "IN", "+919123456789")] // India national number starting with 91
    [InlineData("919876543210", "IN", "+919876543210")]
    [InlineData("9981234567", "IR", "+989981234567")] // Iran fixed 10-digit national number
    [InlineData("5320000123", "TR", "+905320000123")] // Turkey fixed 10-digit national number
    [InlineData("612 345 678", "ES", "+34612345678")] // Spain fixed 9-digit national number, not Australia (+61)
    [InlineData("6123 4567", "ES", null)] // Spain wrong length
    [InlineData("3123456789", "IT", null)] // a country without a rule: not the Netherlands (+31)
    [InlineData("393123456789", "IT", "+393123456789")]
    [InlineData("2471234", "SH", "+2471234")] // a country with two calling codes
    [InlineData("2901234", "SH", "+2901234")]
    [InlineData("07781 123456", "GG", null)]
    [InlineData("2025550100", "AQ", "+2025550100")] // country without calling code counts as none
    [InlineData("2025550100", "ZZ", "+2025550100")] // a code that names no known country counts as none
    [InlineData("\u06f0\u06f9\u06f1\u06f2 \u06f0\u06f0\u06f0 \u06f0\u06f1\u06f2\u06f3", "IR", "+989120000123")] // Persian
    [InlineData("+\u0662\u0660\u0661\u0660\u0660\u0660\u0660\u0660\u0661\u0662\u0663\u0664", "", "+201000001234")] // Arabic
    [InlineData("\u09e6\u09e7\u09ed\u09e7\u09e8-\u09e9\u09ea\u09eb\u09ec\u09ed\u09ee", "BD", "+8801712345678")] // Bengali
    [InlineData("\u0e50\u0e58\u0e51 \u0e50\u0e50\u0e50 \u0e50\u0e51\u0e52\u0e53", "TH", "+66810000123")] // Thai
    [InlineData("\u1040\u1049 \u1041\u1042\u1043\u1044 \u1045\u1046\u1047\u1048", "MM", "+95912345678")] // Myanmar
    [InlineData("\u17e0\u17e1\u17e2 \u17e3\u17e4\u17e5 \u17e6\u17e7\u17e8", "KH", "+85512345678")] // Khmer
    [InlineData("\u0ed0\u0ed2\u0ed0 \u0ed5\u0ed5\u0ed5\u0ed5 \u0ed0\u0ed1\u0ed2\u0ed3", "LA", "+8562055550123")] // Lao
    [InlineData("\u0966\u096f\u096e\u096d\u096c\u096b \u096a\u0969\u0968\u0967\u0966", "IN", "+919876543210")] // Devanagari
    [InlineData("\uff0b\uff11\uff12\uff10\uff12\uff15\uff15\uff15\uff10\uff11\uff10\uff10", "", "+12025550100")] // full-width
    [InlineData("", "", null)]
    [InlineData(null, "", null)]
    [InlineData("  \t ", "RU", null)]
    [InlineData("not a phone", "RU", null)]
    [InlineData("+12345", "", null)]
    [InlineData("+1234567890123456", "", null)]
    [InlineData("+0812000012", "", null)]
    [InlineData("+", "", null)]
    [InlineData("00", "", null)]
    [InlineData("++6281200000123", "", null)]
    [InlineData("+62+81200000123", "", null)]
    public void Numbers_are_normalized(string? raw, string country, string? expected) =>
        Assert.Equal(expected, Normalizer.Normalize(raw!, country));

    [Fact]
    public void Random_input_gives_strict_e164_or_nothing()
    {
        const string alphabet = "0123456789008 +()-.\t\v\u06f0\u0665\uff0b\uff11x\ud83d";
        var random = new Random(20261220);
        var countries = new[] { null, "", "ID", "RU", "BY", "gb", "??" };
        for (var i = 0; i < 20_000; i++)
        {
            var raw = new string(Enumerable.Range(0, random.Next(20)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
            var country = countries[random.Next(countries.Length)];
            var e164 = Normalizer.Normalize(raw, country);
            if (e164 is null)
            {
                continue;
            }
            Assert.Matches(@"\A\+[1-9][0-9]{6,14}\z", e164);
            Assert.Equal(e164, Normalizer.Normalize(e164, country)); // idempotent
            for (var digits = -1; digits <= 20; digits++)
            {
                var prefix = PhoneNumbers.GetSafePrefix(e164, digits)!;
                Assert.Matches(@"\A\+[1-9][0-9]{1,6}\z", prefix);
                Assert.True(e164.Length - prefix.Length >= 4, $"{prefix} reveals too much of {e164}");
                Assert.StartsWith(prefix, e164, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData(-3, "+62")]
    [InlineData(0, "+62")]
    [InlineData(2, "+62")]
    [InlineData(5, "+62812")]
    [InlineData(7, "+6281200")]
    [InlineData(8, "+6281200")]
    [InlineData(99, "+6281200")]
    public void The_prefix_has_two_to_seven_digits(int digits, string expected) =>
        Assert.Equal(expected, PhoneNumbers.GetSafePrefix("+6281200000123", digits));

    /// <summary>A short number must never be sent whole, nor with only a digit or two hidden.</summary>
    [Theory]
    [InlineData("+6831234", 7, "+683")]
    [InlineData("+6831234", 5, "+683")]
    [InlineData("+6831234", 3, "+683")]
    [InlineData("+6831234", 2, "+68")]
    [InlineData("+68312345", 7, "+6831")]
    [InlineData("+683123456", 7, "+68312")]
    [InlineData("+6831234567", 7, "+683123")]
    [InlineData("+68312345678", 7, "+6831234")]
    [InlineData("+683123456789", 7, "+6831234")]
    [InlineData("+123456789012345", 99, "+1234567")]
    public void At_least_four_digits_stay_hidden(string e164, int digits, string expected) =>
        Assert.Equal(expected, PhoneNumbers.GetSafePrefix(e164, digits));

    [Fact]
    public void Calling_codes_come_from_the_country_tables()
    {
        Assert.Equal(new[] { "1" }, DefaultPhoneNormalizer.CallingCodesOf("US"));
        Assert.Equal(new[] { "1" }, DefaultPhoneNormalizer.CallingCodesOf("CA"));
        Assert.Equal(new[] { "7" }, DefaultPhoneNormalizer.CallingCodesOf("RU"));
        Assert.Equal(new[] { "7" }, DefaultPhoneNormalizer.CallingCodesOf("KZ"));
        Assert.Equal(new[] { "44" }, DefaultPhoneNormalizer.CallingCodesOf("GB"));
        Assert.Equal(new[] { "44" }, DefaultPhoneNormalizer.CallingCodesOf("JE"));
        Assert.Equal(new[] { "62" }, DefaultPhoneNormalizer.CallingCodesOf("ID"));
        Assert.Equal(new[] { "247", "290" }, DefaultPhoneNormalizer.CallingCodesOf("SH"));
        Assert.Empty(DefaultPhoneNormalizer.CallingCodesOf("ZZ"));
    }

    /// <summary>
    /// With a default country, digits without "+" or "00" are never read with another country's code.
    /// </summary>
    [Fact]
    public void A_default_country_never_yields_a_foreign_number()
    {
        var random = new Random(20261221);
        var countries = new[] { "US", "CA", "RU", "KZ", "BY", "ID", "IN", "GB", "DE", "IT", "VN", "KH", "SH", "JE" };
        for (var i = 0; i < 20_000; i++)
        {
            var digits = new string(Enumerable.Range(0, random.Next(6, 16)).Select(_ => (char)('0' + random.Next(10))).ToArray());
            if (digits.StartsWith("00", StringComparison.Ordinal))
            {
                continue;
            }
            var country = countries[random.Next(countries.Length)];
            if (Normalizer.Normalize(digits, country) is { } e164)
            {
                Assert.Contains(DefaultPhoneNormalizer.CallingCodesOf(country), code => e164.StartsWith("+" + code, StringComparison.Ordinal));
            }
        }
    }

    [Theory]
    [InlineData("+1234567", true)]
    [InlineData("+123456789012345", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("+", false)]
    [InlineData("6281200000123", false)]
    [InlineData("+0812000012", false)]
    [InlineData("+62812", false)]
    [InlineData("+62812000001234567", false)]
    [InlineData("+12025550100\n", false)]
    [InlineData("+1202555010\u0660", false)]
    public void Strict_e164_is_recognized(string? value, bool expected)
    {
        Assert.Equal(expected, PhoneNumbers.IsE164(value));
        Assert.Equal(expected, PhoneNumbers.GetSafePrefix(value, 5) is not null);
    }

    /// <summary>The test cases of the Argus server.</summary>
    [Theory]
    [InlineData("+62812", "ID")]
    [InlineData("+35988", "BG")]
    [InlineData("+60123", "MY")]
    [InlineData("+99450", "AZ")]
    [InlineData("+99559", "GE")]
    [InlineData("+99290", "TJ")]
    [InlineData("+66812", "TH")]
    [InlineData("+37491", "AM")]
    [InlineData("+63917", "PH")]
    [InlineData("+51987", "PE")]
    [InlineData("+57300", "CO")]
    [InlineData("+54911", "AR")]
    [InlineData("+55119", "BR")]
    [InlineData("+88017", "BD")]
    [InlineData("+90532", "TR")]
    [InlineData("+84912", "VN")]
    [InlineData("+99655", "KG")]
    [InlineData("+27821", "ZA")]
    [InlineData("+37529", "BY")]
    [InlineData("+85512", "KH")]
    [InlineData("+85620", "LA")]
    [InlineData("+25571", "TZ")]
    [InlineData("+67855", "VU")]
    [InlineData("+99890", "UZ")]
    [InlineData("+95979", "MM")]
    [InlineData("+67077", "TL")]
    [InlineData("+98912", "IR")]
    [InlineData("+49151", "DE")]
    [InlineData("+33612", "FR")]
    [InlineData("+23480", "NG")]
    [InlineData("+38050", "UA")]
    [InlineData("+24712", "SH")]
    // +7 is split between Kazakhstan and Russia.
    [InlineData("+77086", "KZ")]
    [InlineData("+76012", "KZ")]
    [InlineData("+79165", "RU")]
    [InlineData("+74951", "RU")]
    // +1 is split between some twenty-five countries.
    [InlineData("+12125", "US")]
    [InlineData("+14155", "US")]
    [InlineData("+14165", "CA")]
    [InlineData("+16045", "CA")]
    [InlineData("+12575", "CA")]
    [InlineData("+13875", "CA")]
    [InlineData("+18515", "CA")]
    [InlineData("+18765", "JM")]
    [InlineData("+17875", "PR")]
    [InlineData("+18095", "DO")]
    [InlineData("+18295", "DO")]
    [InlineData("+18495", "DO")]
    [InlineData("+14", null)]
    [InlineData("+180", null)]
    [InlineData("+10125", null)]
    // +44 covers the Crown Dependencies.
    [InlineData("+44770", "GB")]
    [InlineData("+441481", "GG")]
    [InlineData("+447781", "GG")]
    [InlineData("+441534", "JE")]
    [InlineData("+447797", "JE")]
    [InlineData("+441624", "IM")]
    [InlineData("+447624", "IM")]
    // Not valid or not assigned.
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("62812", null)]
    [InlineData("+62abc", null)]
    [InlineData("+7", null)]
    [InlineData("+99912", null)]
    public void The_country_follows_from_the_prefix(string? prefix, string? expected) =>
        Assert.Equal(expected, PhoneNumbers.GetCountryIso(prefix));

    /// <summary>
    /// The fixture is a second copy of the server's tables, so an accidental edit of either one is found.
    /// </summary>
    [Theory]
    [InlineData("two_digit", 54)]
    [InlineData("three_digit", 161)]
    [InlineData("crown_dependency", 11)]
    [InlineData("nanp_outside_us", 84)]
    public void Country_tables_match_the_fixture(string name, int size)
    {
        using var stream = typeof(PhoneTests).Assembly.GetManifestResourceStream("phone-country-tables.json")!;
        var expected = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(stream)![name];
        Assert.Equal(size, expected.Count);
        Assert.Equal(expected.OrderBy(p => p.Key, StringComparer.Ordinal), Table(name).OrderBy(p => p.Key, StringComparer.Ordinal));
    }

    /// <summary>
    /// For maintainers with access to the server: set ARGUS_PHONE_COUNTRY_GO to the path of its
    /// phone_country.go to compare the tables with their source.
    /// </summary>
    [Fact]
    public void Country_tables_match_the_server()
    {
        var path = Environment.GetEnvironmentVariable("ARGUS_PHONE_COUNTRY_GO");
        if (string.IsNullOrEmpty(path))
        {
            return;
        }
        var source = File.ReadAllText(path);
        foreach (var (go, name) in new[]
        {
            ("e164TwoDigit", "two_digit"),
            ("e164ThreeDigit", "three_digit"),
            ("ukCrownDependency", "crown_dependency"),
            ("nanpNonUS", "nanp_outside_us"),
        })
        {
            var table = Regex.Match(source, $@"var {go} = map\[string\]string\{{\n(.*?)\n\}}", RegexOptions.Singleline).Groups[1].Value;
            var expected = Regex.Matches(table, "\"([0-9]+)\":\\s*\"([A-Z]{2})\"").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
            Assert.NotEmpty(expected);
            Assert.Equal(expected.OrderBy(p => p.Key, StringComparer.Ordinal), Table(name).OrderBy(p => p.Key, StringComparer.Ordinal));
        }
    }

    [Fact]
    public void The_trunk_table_is_complete() => Assert.Equal(65, DefaultPhoneNormalizer.TrunkRuleCount);

    private static Dictionary<string, string> Table(string name) => name switch
    {
        "two_digit" => PhoneCountryTables.TwoDigit,
        "three_digit" => PhoneCountryTables.ThreeDigit,
        "crown_dependency" => PhoneCountryTables.CrownDependency,
        _ => PhoneCountryTables.NanpOutsideUs,
    };
}
