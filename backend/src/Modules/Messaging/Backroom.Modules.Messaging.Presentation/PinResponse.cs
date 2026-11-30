using System.Text.Json;
using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// Who pinned a message and when (<c>pinned: { by, at }</c>, docs/contracts/phase-2.md, owner decision of 2026-11-30). A message that is not pinned
/// (and a tombstone) is <see cref="NotPinned"/>, which is written as JSON <c>null</c>; a property that is C# <c>null</c> is left out, which is how a read
/// answers while the pins flag is off.
/// </summary>
[JsonConverter(typeof(PinResponseConverter))]
public sealed record PinResponse(Guid By, DateTimeOffset At)
{
    /// <summary>Written as <c>null</c>: the flag is on and the message is not pinned.</summary>
    public static PinResponse NotPinned { get; } = new(Guid.Empty, default);
}

internal sealed class PinResponseConverter : JsonConverter<PinResponse>
{
    public override PinResponse Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException("A pin is only written.");

    public override void Write(Utf8JsonWriter writer, PinResponse value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        if (ReferenceEquals(value, PinResponse.NotPinned))
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("by", value.By);
        writer.WriteString("at", value.At);
        writer.WriteEndObject();
    }
}
