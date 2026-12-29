using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Xunit;

namespace Panoptid.Argus.Tests;

public sealed class RedactorTests
{
    private static readonly Redactor Redactor = new("s3cret", "", null, "s3cret-and-more");

    [Theory]
    [InlineData("connection refused", "connection refused")]
    [InlineData("bad s3cret", "bad ***REDACTED***")]
    [InlineData("bad s3cret-and-more", "bad ***REDACTED***")]
    [InlineData("Authorization: bearer abc.def", "Authorization: Bearer ***REDACTED***")]
    [InlineData("Authorization: Bearer arg_test_01234567", "Authorization: Bearer ***REDACTED***")]
    [InlineData("token arg_12345678 leaked", "token ***REDACTED*** leaked")]
    [InlineData("key=arg_test_AbCdEf01-23_45", "key=***REDACTED***")]
    [InlineData("https://argus.example.com/arg_test_secret01/v1", "https://argus.example.com/***REDACTED***/v1")]
    [InlineData("prefix_arg_test_secret01", "prefix_***REDACTED***")]
    [InlineData("call +12025550100 now", "call ***REDACTED*** now")]
    [InlineData("line\r\nbreak", "line  break")]
    [InlineData("status 503", "status 503")]
    // Phone numbers as people write them.
    [InlineData("call +62 812-0000-0123 now", "call ***REDACTED*** now")]
    [InlineData("call +62.812.0000.0123 now", "call ***REDACTED*** now")]
    [InlineData("call +1 (202) 555-0100 now", "call ***REDACTED*** now")]
    [InlineData("call +(202) 555-0100 now", "call ***REDACTED*** now")]
    [InlineData("call (202) 555-0100 now", "call ***REDACTED*** now")]
    [InlineData("call 8 (900) 000-01-23 now", "call ***REDACTED*** now")]
    [InlineData("call 0812 0000 0123 now", "call ***REDACTED*** now")]
    [InlineData("call +683 1234 now", "call ***REDACTED*** now")]
    [InlineData("call 0812\t0000\t0123 now", "call ***REDACTED*** now")]
    [InlineData("call 0812\u20130000\u20130123 now", "call ***REDACTED*** now")]
    [InlineData("%2B6281200000123", "%2B***REDACTED***")]
    [InlineData("id=abc123-45678901", "id=abc123-***REDACTED***")]
    [InlineData("a(202) 555-0100", "a(***REDACTED***")]
    [InlineData("2026-12-20 0812-0000-0123", "2026-12-20 ***REDACTED***")]
    [InlineData("2026-12-201", "***REDACTED***")]
    [InlineData("ruleset_2026-12-201", "ruleset_***REDACTED***")]
    [InlineData("2026-12-20T12:00:00+12345678", "2026-12-20T12:00:00***REDACTED***")]
    // Invalid ISO dates (bad month/day) are NOT kept and still get masked as phone-like runs.
    [InlineData("2026-13-01", "***REDACTED***")]
    [InlineData("2026-00-15", "***REDACTED***")]
    [InlineData("2026-12-32", "***REDACTED***")]
    [InlineData("1234-56-78", "***REDACTED***")]
    [InlineData("(2026-99-99)", "***REDACTED***)")]
    // ANSI/CSI/OSC escapes, non-whitespace controls, and Unicode Format (Cf) Bidi overrides are stripped.
    [InlineData("\x1b[31merror\x1b[0m", "error")]
    [InlineData("\x1b]0;spoofed title\x07safe", "safe")]
    [InlineData("\x1b]8;;https://example.com\x1b\\link\x1b]8;;\x1b\\", "link")]
    [InlineData("\u009b31m8-bit csi\u009b0m", "8-bit csi")]
    [InlineData("evil\u202ecorp", "evilcorp")]
    [InlineData("a\u202ab\u202bc\u202cd\u202de\u202ef\u2066g\u2067h\u2068i\u2069j\u200ek\u200fl\u061cm", "abcdefghijklm")]
    [InlineData("null\0bell\x07ok", "nullbellok")]
    [InlineData("split s3\x1b[31mcret and +1202\u202e5550100", "split ***REDACTED*** and ***REDACTED***")]
    [InlineData("split arg_\u202etest_secret01 and arg_1234\x1b[31m5678\x1b[0m", "split ***REDACTED*** and ***REDACTED***")]
    // What diagnostics need stays.
    [InlineData("Connection refused (127.0.0.1:41234)", "Connection refused (127.0.0.1:41234)")]
    [InlineData("no route to 203.0.113.42:443", "no route to 203.0.113.42:443")]
    [InlineData("203.0.113.42 and 2001:db8::1", "203.0.113.42 and 2001:db8::1")]
    [InlineData("connect host:8080 took 1500ms", "connect host:8080 took 1500ms")]
    [InlineData("ruleset 2026-12-11.1", "ruleset 2026-12-11.1")]
    [InlineData("ruleset_2026-12-11.1", "ruleset_2026-12-11.1")]
    [InlineData("wrapped (2026-12-11.1)", "wrapped (2026-12-11.1)")]
    [InlineData("occurred_at 2026-12-20T12:00:00.000Z is out of range", "occurred_at 2026-12-20T12:00:00.000Z is out of range")]
    [InlineData("ts 2026-12-20T12:00:00.123456789Z", "ts 2026-12-20T12:00:00.123456789Z")]
    [InlineData("ts 2026-12-20T12:00:00.123456789+05:30", "ts 2026-12-20T12:00:00.123456789+05:30")]
    [InlineData("wrapped (2026-12-20T12:00:00.123456789Z)", "wrapped (2026-12-20T12:00:00.123456789Z)")]
    [InlineData("snapshot_2026-12-20T12:00:00Z", "snapshot_2026-12-20T12:00:00Z")]
    [InlineData("at 2026-12-20 12:00:00 UTC", "at 2026-12-20 12:00:00 UTC")]
    [InlineData("1048576 bytes in 00:00:10.5", "1048576 bytes in 00:00:10.5")]
    [InlineData("argus-dotnet/1.0.0 on .NET 10.0.1", "argus-dotnet/1.0.0 on .NET 10.0.1")]
    [InlineData("decision 019b8a14-c210-7d3e-8b1a-4f9e2c1108ab", "decision 019b8a14-c210-7d3e-8b1a-4f9e2c1108ab")]
    [InlineData("decision 019b1234-5678-7abc-8def-012345678901", "decision 019b1234-5678-7abc-8def-012345678901")]
    [InlineData("decision_019b1234-5678-7abc-8def-012345678901", "decision_019b1234-5678-7abc-8def-012345678901")]
    [InlineData("numeric uuid (01912345-6789-7123-8456-123456789012)", "numeric uuid (01912345-6789-7123-8456-123456789012)")]
    [InlineData("upper 019B1234-5678-7ABC-8DEF-012345678901", "upper 019B1234-5678-7ABC-8DEF-012345678901")]
    [InlineData("hash v1:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "hash v1:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("hash_v12:0123456789012345678901234567890123456789012345678901234567890123_ok", "hash_v12:0123456789012345678901234567890123456789012345678901234567890123_ok")]
    [InlineData("region arg_ba and short arg_1234567 and ARG_BASE_URL", "region arg_ba and short arg_1234567 and ARG_BASE_URL")]
    [InlineData("UTC+05:30", "UTC+05:30")]
    public void Secrets_tokens_and_long_numbers_are_masked(string text, string expected) =>
        Assert.Equal(expected, Redactor.Redact(text));

    [Fact]
    public void The_length_is_bounded()
    {
        Assert.Equal(Redactor.MaxLength + 3, Redactor.Redact(new string('x', 1000)).Length);
        // A surrogate pair is not cut in half.
        var text = Redactor.Redact(new string('x', Redactor.MaxLength - 1) + "\ud83d\ude00\ud83d\ude00");
        Assert.DoesNotContain('\ud83d', text);
    }

    [Fact]
    public void An_exception_is_kept_only_when_it_prints_nothing_private()
    {
        var harmless = new InvalidOperationException("no route", new TimeoutException("late"));
        Assert.Same(harmless, Redactor.Vet(harmless));
        Assert.Null(Redactor.Vet(new InvalidOperationException("outer", new TimeoutException("key s3cret"))));
        Assert.Null(Redactor.Vet(new InvalidOperationException("Authorization: Bearer abc")));
        Assert.Null(Redactor.Vet(new InvalidOperationException("token arg_test_01234567")));
        Assert.Null(Redactor.Vet(new InvalidOperationException("outer", new TimeoutException("split arg_\u202etest_01234567"))));
        Assert.Null(Redactor.Vet(new InvalidOperationException("outer", new TimeoutException("+12025550100"))));
        Assert.Null(Redactor.Vet(new InvalidOperationException("outer", new TimeoutException("dialing (202) 555-0100"))));
        Assert.Null(Redactor.Vet(new InvalidOperationException("number +62 812\n0000 0123")));
        Assert.Null(Redactor.Vet(new InvalidOperationException("ansi \x1b[31mred\x1b[0m")));
        Assert.Null(Redactor.Vet(new InvalidOperationException("bidi \u202espoof")));
        var connection = new System.Net.Http.HttpRequestException("Connection refused (127.0.0.1:41234)");
        Assert.Same(connection, Redactor.Vet(connection));
        var structured = new InvalidOperationException(
            "decision 019b1234-5678-7abc-8def-012345678901 ruleset (2026-12-11.1) at 2026-12-20T12:00:00.123456789Z "
            + "hash v1:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");
        Assert.Same(structured, Redactor.Vet(structured));
    }

    [Fact]
    public void Redacting_hostile_text_takes_linear_time()
    {
        var watch = Stopwatch.StartNew();
        foreach (var unit in new[] { "\u009d", "\u009b", "\x1b]", "\x1b[", "\x1bP", "arg_", "arg_1234567 " })
        {
            Redactor.Redact(string.Concat(Enumerable.Repeat(unit, 30_000)));
        }
        foreach (var unit in new[]
        {
            "-1 ",
            "1 -",
            "1-",
            "1 ",
            "(2026-12-11 ",
            "(01912345-6789-7123-8456-123456789012) ",
            "v1:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde ",
        })
        {
            var payload = "a" + string.Concat(Enumerable.Repeat(unit, 24_576 / unit.Length));
            Redactor.RedactPhoneLike(payload);
            Redactor.Redact(payload);
        }
        Redactor.RedactPhoneLike("v" + new string('1', 50_000));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
        Assert.Equal("safe", Redactor.Redact("\u009d0;title\u009csafe"));
    }

    [Fact]
    public void Randomized_uuids_and_hashes_have_zero_false_redactions_while_real_phones_are_always_masked()
    {
        const string hex = "0123456789abcdef";
        var rng = new Random(20261229);
        var buffer = new char[64];

        string RandomHex(int length)
        {
            for (var i = 0; i < length; i++)
            {
                buffer[i] = hex[rng.Next(16)];
            }
            return new string(buffer, 0, length);
        }

        var watch = Stopwatch.StartNew();

        // 5,000 random UUIDv7s (previously ~5.8% were partially redacted).
        for (var i = 0; i < 5_000; i++)
        {
            var uuid = $"019{RandomHex(5)}-{RandomHex(4)}-7{RandomHex(3)}-{hex[8 + rng.Next(4)]}{RandomHex(3)}-{RandomHex(12)}";
            var line = $"decision={uuid} ok";
            Assert.Equal(line, Redactor.Redact(line));
            var wrapped = $"({uuid})";
            Assert.Equal(wrapped, Redactor.Redact(wrapped));
        }

        // 5,000 random v1:<64-hex> entity hashes (previously ~42.5% were partially redacted).
        for (var i = 0; i < 5_000; i++)
        {
            var hash = $"v{1 + rng.Next(9)}:{RandomHex(64)}";
            var line = $"entity={hash} ok";
            Assert.Equal(line, Redactor.Redact(line));
        }

        // 1,000 random real phone numbers across E.164, dashed, spaced, parenthesized, and bare digit formats.
        for (var i = 0; i < 1_000; i++)
        {
            var a = rng.Next(100, 1000);
            var b = rng.Next(100, 1000);
            var c = rng.Next(1000, 10000);
            var formatted = (i % 5) switch
            {
                0 => $"+{1 + rng.Next(99)}{a}{b}{c}",
                1 => $"+{1 + rng.Next(99)} ({a}) {b}-{c}",
                2 => $"({a}) {b}-{c}",
                3 => $"{a} {b} {c}",
                _ => $"0{a}{b}{c}",
            };
            var redacted = Redactor.Redact($"dial {formatted} now");
            Assert.Equal("dial ***REDACTED*** now", redacted);
        }

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"property test took {watch.Elapsed}");
    }

    [Fact]
    public void Vet_rejects_cyclic_exception_graphs_without_stack_overflow()
    {
        var innerField = typeof(Exception).GetField("_innerException", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(innerField);

        // Self-cycle: self -> self.
        var self = new InvalidOperationException("self");
        innerField!.SetValue(self, self);
        Assert.Null(Redactor.Vet(self));

        // Direct cycle: a -> b -> a.
        var a = new InvalidOperationException("a");
        var b = new InvalidOperationException("b", a);
        innerField.SetValue(a, b);
        Assert.Null(Redactor.Vet(a));

        // Cycle through AggregateException.InnerExceptions: outer -> leaf -> outer.
        var leaf = new InvalidOperationException("leaf");
        var cyclicAggregate = new AggregateException("outer", leaf);
        innerField.SetValue(leaf, cyclicAggregate);
        Assert.Null(Redactor.Vet(cyclicAggregate));
    }

    [Fact]
    public void Vet_walks_aggregate_inner_exceptions_with_depth_and_cycle_guards()
    {
        var safeAggregate = new AggregateException(
            "outer",
            new TimeoutException("first"),
            new InvalidOperationException("second"));
        Assert.Same(safeAggregate, Redactor.Vet(safeAggregate));

        // Shared inner exception references (DAG) are handled via the visited set.
        var sharedInner = new TimeoutException("shared");
        var diamond = new AggregateException("outer", sharedInner, sharedInner);
        Assert.Same(diamond, Redactor.Vet(diamond));

        var secretInSecond = new AggregateException(
            "outer",
            new TimeoutException("first"),
            new InvalidOperationException("leaked s3cret"));
        Assert.Null(Redactor.Vet(secretInSecond));

        var phoneInSecond = new AggregateException(
            "outer",
            new TimeoutException("first"),
            new InvalidOperationException("dialed +1 (202) 555-0100"));
        Assert.Null(Redactor.Vet(phoneInSecond));

        var nestedPhone = new AggregateException(
            "outer",
            new TimeoutException("first"),
            new AggregateException("nested", new TimeoutException("ok"), new InvalidOperationException("call +62 812\u202e0000 0123")));
        Assert.Null(Redactor.Vet(nestedPhone));

        // Deeper than the traversal guard fails closed (null) instead of risking a stack overflow.
        Exception deep = new InvalidOperationException("leaf");
        for (var i = 0; i < 40; i++)
        {
            deep = new InvalidOperationException("layer", deep);
        }
        Assert.Null(Redactor.Vet(deep));

        // Extra case-insensitive tokens (such as a target IPv6 address) are masked in Redact and vetted in Vet.
        var withIp = Redactor.WithIgnoreCase("2001:db8::1", "2001%3Adb8%3A%3A1");
        Assert.Equal("GET /lookup/***REDACTED*** failed", withIp.Redact("GET /lookup/2001:DB8::1 failed"));
        Assert.Equal("GET /lookup/***REDACTED*** failed", withIp.Redact("GET /lookup/2001%3adb8%3a%3a1 failed"));
        Assert.Null(withIp.Vet(new AggregateException("outer", new TimeoutException("ok"), new InvalidOperationException("for 2001:DB8::1"))));
    }
}
