using System;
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
    [InlineData("call +12025550100 now", "call ***REDACTED*** now")]
    [InlineData("line\r\nbreak", "line  break")]
    [InlineData("status 503", "status 503")]
    // Phone numbers as people write them.
    [InlineData("call +62 812-0000-0123 now", "call ***REDACTED*** now")]
    [InlineData("call +62.812.0000.0123 now", "call ***REDACTED*** now")]
    [InlineData("call +1 (202) 555-0100 now", "call ***REDACTED*** now")]
    [InlineData("call (202) 555-0100 now", "call ***REDACTED*** now")]
    [InlineData("call 8 (900) 000-01-23 now", "call ***REDACTED*** now")]
    [InlineData("call 0812 0000 0123 now", "call ***REDACTED*** now")]
    [InlineData("call +683 1234 now", "call ***REDACTED*** now")]
    [InlineData("call 0812\t0000\t0123 now", "call ***REDACTED*** now")]
    [InlineData("call 0812\u20130000\u20130123 now", "call ***REDACTED*** now")]
    [InlineData("%2B6281200000123", "%2B***REDACTED***")]
    // What diagnostics need stays.
    [InlineData("Connection refused (127.0.0.1:41234)", "Connection refused (127.0.0.1:41234)")]
    [InlineData("no route to 203.0.113.42:443", "no route to 203.0.113.42:443")]
    [InlineData("occurred_at 2026-12-20T12:00:00.000Z is out of range", "occurred_at 2026-12-20T12:00:00.000Z is out of range")]
    [InlineData("at 2026-12-20 12:00:00 UTC", "at 2026-12-20 12:00:00 UTC")]
    [InlineData("1048576 bytes in 00:00:10.5", "1048576 bytes in 00:00:10.5")]
    [InlineData("argus-dotnet/1.0.0 on .NET 10.0.1", "argus-dotnet/1.0.0 on .NET 10.0.1")]
    [InlineData("decision 019b8a14-c210-7d3e-8b1a-4f9e2c1108ab", "decision 019b8a14-c210-7d3e-8b1a-4f9e2c1108ab")]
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
        Assert.Null(Redactor.Vet(new InvalidOperationException("outer", new TimeoutException("+12025550100"))));
        Assert.Null(Redactor.Vet(new InvalidOperationException("outer", new TimeoutException("dialing (202) 555-0100"))));
        Assert.Null(Redactor.Vet(new InvalidOperationException("number +62 812\n0000 0123")));
        var connection = new System.Net.Http.HttpRequestException("Connection refused (127.0.0.1:41234)");
        Assert.Same(connection, Redactor.Vet(connection));
    }
}
