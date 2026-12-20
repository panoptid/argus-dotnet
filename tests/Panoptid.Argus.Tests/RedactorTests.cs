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
    }
}
