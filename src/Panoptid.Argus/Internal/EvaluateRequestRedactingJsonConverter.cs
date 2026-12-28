using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Panoptid.Argus;

/// <summary>
/// Writes an <see cref="EvaluateRequest"/> with sensitive fields redacted so accidental structured
/// <c>System.Text.Json</c> logging cannot expose end-user PII, IP addresses, or context values.
/// Deserialization is refused because redacted output cannot be round-tripped.
/// </summary>
/// <remarks>
/// Public only so that source-generated <see cref="JsonSerializerContext"/>s of other assemblies can
/// use it.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class EvaluateRequestRedactingJsonConverter : JsonConverter<EvaluateRequest>
{
    /// <inheritdoc/>
    public override EvaluateRequest Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException(
            "EvaluateRequest serializes with sensitive fields redacted for safe logging and cannot be deserialized from JSON.");

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, EvaluateRequest value, JsonSerializerOptions options)
    {
        var ignoreNull = options.DefaultIgnoreCondition is JsonIgnoreCondition.WhenWritingNull or JsonIgnoreCondition.WhenWritingDefault;

        writer.WriteStartObject();
        WriteMasked(writer, nameof(EvaluateRequest.IpAddress), value.IpAddress, options, ignoreNull);
        WriteMasked(writer, nameof(EvaluateRequest.PhoneNumber), value.PhoneNumber, options, ignoreNull);
        WriteString(writer, nameof(EvaluateRequest.PhoneCountryIso), value.PhoneCountryIso, options, ignoreNull);
        WriteString(writer, nameof(EvaluateRequest.MarketCountryIso), value.MarketCountryIso, options, ignoreNull);
        WriteMasked(writer, nameof(EvaluateRequest.AccountId), value.AccountId, options, ignoreNull);
        WriteMasked(writer, nameof(EvaluateRequest.DeviceId), value.DeviceId, options, ignoreNull);
        WriteChannel(writer, nameof(EvaluateRequest.Channel), value.Channel, options, ignoreNull);
        WriteString(writer, nameof(EvaluateRequest.CustomChannel), SafeCustomChannel(value.CustomChannel), options, ignoreNull);
        WriteString(writer, nameof(EvaluateRequest.Ja4), value.Ja4, options, ignoreNull);
        WriteContext(writer, value.Context, options, ignoreNull);
        WriteAttestation(writer, value.Attestation, options, ignoreNull);
        WriteString(writer, nameof(EvaluateRequest.EventId), value.EventId, options, ignoreNull);
        WriteMasked(writer, nameof(EvaluateRequest.IdempotencyKey), value.IdempotencyKey, options, ignoreNull);
        if (value.OccurredAt is { } occurredAt)
        {
            writer.WriteString(PropertyName(nameof(EvaluateRequest.OccurredAt), options), occurredAt);
        }
        else if (!ignoreNull)
        {
            writer.WriteNull(PropertyName(nameof(EvaluateRequest.OccurredAt), options));
        }
        writer.WriteEndObject();
    }

    private static string PropertyName(string name, JsonSerializerOptions options) =>
        options.PropertyNamingPolicy?.ConvertName(name) ?? name;

    private static void WriteMasked(Utf8JsonWriter writer, string propertyName, string? value, JsonSerializerOptions options, bool ignoreNull)
    {
        if (value is null)
        {
            if (!ignoreNull)
            {
                writer.WriteNull(PropertyName(propertyName, options));
            }
            return;
        }
        writer.WriteString(PropertyName(propertyName, options), ArgusSdk.Mask(value));
    }

    private static void WriteString(Utf8JsonWriter writer, string propertyName, string? value, JsonSerializerOptions options, bool ignoreNull)
    {
        if (value is null)
        {
            if (!ignoreNull)
            {
                writer.WriteNull(PropertyName(propertyName, options));
            }
            return;
        }
        writer.WriteString(PropertyName(propertyName, options), value);
    }

    private static void WriteChannel(Utf8JsonWriter writer, string propertyName, ArgusChannel? channel, JsonSerializerOptions options, bool ignoreNull)
    {
        if (channel is not { } value)
        {
            if (!ignoreNull)
            {
                writer.WriteNull(PropertyName(propertyName, options));
            }
            return;
        }
        var name = PropertyName(propertyName, options);
        if (WireNames.Of(value) is { } wire)
        {
            writer.WriteString(name, wire);
        }
        else
        {
            writer.WriteNumber(name, (int)value);
        }
    }

    private static void WriteContext(
        Utf8JsonWriter writer,
        IDictionary<string, string?>? context,
        JsonSerializerOptions options,
        bool ignoreNull)
    {
        var name = PropertyName(nameof(EvaluateRequest.Context), options);
        if (context is null)
        {
            if (!ignoreNull)
            {
                writer.WriteNull(name);
            }
            return;
        }
        writer.WritePropertyName(name);
        writer.WriteStartObject();
        foreach (var entry in context)
        {
            var key = options.DictionaryKeyPolicy?.ConvertName(entry.Key) ?? entry.Key;
            if (entry.Value is null)
            {
                writer.WriteNull(key);
            }
            else
            {
                writer.WriteString(key, ArgusSdk.Mask(entry.Value));
            }
        }
        writer.WriteEndObject();
    }

    private static void WriteAttestation(
        Utf8JsonWriter writer,
        ArgusAttestation? attestation,
        JsonSerializerOptions options,
        bool ignoreNull)
    {
        var name = PropertyName(nameof(EvaluateRequest.Attestation), options);
        if (attestation is null)
        {
            if (!ignoreNull)
            {
                writer.WriteNull(name);
            }
            return;
        }
        writer.WritePropertyName(name);
        writer.WriteStartObject();
        var statusName = PropertyName(nameof(ArgusAttestation.Status), options);
        if (WireNames.Of(attestation.Status) is { } statusWire)
        {
            writer.WriteString(statusName, statusWire);
        }
        else
        {
            writer.WriteNumber(statusName, (int)attestation.Status);
        }
        var providerName = PropertyName(nameof(ArgusAttestation.Provider), options);
        if (attestation.Provider is { } provider)
        {
            if (WireNames.Of(provider) is { } providerWire)
            {
                writer.WriteString(providerName, providerWire);
            }
            else
            {
                writer.WriteNumber(providerName, (int)provider);
            }
        }
        else if (!ignoreNull)
        {
            writer.WriteNull(providerName);
        }
        var verifiedAtName = PropertyName(nameof(ArgusAttestation.VerifiedAt), options);
        if (attestation.VerifiedAt is { } verifiedAt)
        {
            writer.WriteString(verifiedAtName, verifiedAt);
        }
        else if (!ignoreNull)
        {
            writer.WriteNull(verifiedAtName);
        }
        writer.WriteEndObject();
    }

    private static string? SafeCustomChannel(string? value) =>
        value is null ? null : string.IsNullOrWhiteSpace(value) ? string.Empty : WireNames.ParseChannelSlug(value) ?? ArgusSdk.Redacted;
}
