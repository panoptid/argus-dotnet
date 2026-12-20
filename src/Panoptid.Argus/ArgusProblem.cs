using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Panoptid.Argus;

/// <summary>An RFC 9457 error document returned by Argus.</summary>
public sealed class ArgusProblem
{
    private IReadOnlyList<ArgusFieldError>? _errors;

    /// <summary>The URI that identifies the kind of problem.</summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    /// <summary>A short summary of the kind of problem.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>The HTTP status.</summary>
    [JsonPropertyName("status")]
    public int Status { get; set; }

    /// <summary>An explanation of this occurrence. It may quote the request: do not log it.</summary>
    [JsonPropertyName("detail")]
    public string? Detail { get; set; }

    /// <summary>The request id, useful when you contact support.</summary>
    [JsonPropertyName("instance")]
    public string? Instance { get; set; }

    /// <summary>The validation failures of a 422 response, empty otherwise.</summary>
    [JsonPropertyName("errors")]
    public IReadOnlyList<ArgusFieldError> Errors
    {
        get => _errors ?? Array.Empty<ArgusFieldError>();
        set => _errors = value;
    }

    /// <summary>
    /// Returns the title and the <c>field:code</c> pairs. Free text is left out, because it may
    /// quote the request.
    /// </summary>
    /// <returns>A summary.</returns>
    public override string ToString()
    {
        if (Errors.Count == 0)
        {
            return Title ?? string.Empty;
        }
        var fields = string.Join(", ", Errors.Where(e => e is not null).Take(5).Select(e => e.ToString()));
        return $"{Title} [{fields}]".TrimStart();
    }

    internal bool Has(string field, string code) =>
        Errors.Any(e => e is not null
            && string.Equals(e.Field, field, StringComparison.Ordinal)
            && string.Equals(e.Code, code, StringComparison.Ordinal));
}

/// <summary>One validation failure inside an <see cref="ArgusProblem"/>.</summary>
public sealed class ArgusFieldError
{
    /// <summary>The name of the rejected field, for example <c>occurred_at</c>.</summary>
    [JsonPropertyName("field")]
    public string? Field { get; set; }

    /// <summary>
    /// <c>invalid_format</c>, <c>required</c>, <c>out_of_range</c> or <c>pii_rejected</c>.
    /// </summary>
    [JsonPropertyName("code")]
    public string? Code { get; set; }

    /// <summary>An explanation for people.</summary>
    [JsonPropertyName("message")]
    public string? Message { get; set; }

    /// <summary>Returns the field and the code.</summary>
    /// <returns><c>field:code</c>.</returns>
    public override string ToString() => $"{Field}:{Code}";
}
