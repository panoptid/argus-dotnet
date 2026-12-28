using System;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Panoptid.Argus;

/// <summary>Reads a secret as it is and writes it masked.</summary>
/// <remarks>
/// Public only so that source-generated <see cref="JsonSerializerContext"/>s of other assemblies can
/// use it.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SecretJsonConverter : JsonConverter<string>
{
    /// <inheritdoc/>
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString();

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(ArgusSdk.Mask(value));
}
