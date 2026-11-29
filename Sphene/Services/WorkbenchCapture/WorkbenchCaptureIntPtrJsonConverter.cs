using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sphene.Services.WorkbenchCapture;

internal sealed class WorkbenchCaptureIntPtrJsonConverter : JsonConverter<nint>
{
    public override nint Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => nint.Zero;

    public override void Write(Utf8JsonWriter writer, nint value, JsonSerializerOptions options) => writer.WriteNumberValue(0);
}
