using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Panoptid.Argus;

/// <summary>Reads a secret as it is and writes it masked.</summary>
internal sealed class SecretJsonConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString();

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(ArgusSdk.Mask(value));
}
