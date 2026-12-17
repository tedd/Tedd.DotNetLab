using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tedd.DotNetLab.Contracts;

public sealed class LabException(string code, string message, string? recovery = null) : Exception(message)
{
    public string Code { get; } = code;
    public string Recovery { get; } = recovery ?? RecoveryHints.ForCode(code);
}

public static class Wire
{
    public const string Version = "1.0";
    public static JsonSerializerOptions Json { get; } = Create();
    [ThreadStatic] private static ArrayBufferWriter<byte>? s_rawBuffer;
    [ThreadStatic] private static ArrayBufferWriter<byte>? s_canonicalBuffer;
    [ThreadStatic] private static Utf8JsonWriter? s_rawWriter;
    [ThreadStatic] private static Utf8JsonWriter? s_canonicalWriter;
    [ThreadStatic] private static bool s_hashInUse;

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowOutOfOrderMetadataProperties = true,
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
            MaxDepth = 32
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, false));
        options.Converters.Add(new ExactInt64Converter());
        options.Converters.Add(new ExactUInt64Converter());
        return options;
    }
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
    public static T Deserialize<T>(string value) => JsonSerializer.Deserialize<T>(value, Json)
        ?? throw new LabException("invalid_request", "Null document.");
    public static string Id(string prefix) => prefix + "-" + Guid.NewGuid().ToString("N");
    public static string Hash<T>(T value)
    {
        if (s_hashInUse)
            return HashSlow(value);

        s_hashInUse = true;
        try
        {
            var raw = s_rawBuffer ??= new ArrayBufferWriter<byte>(1024);
            var canon = s_canonicalBuffer ??= new ArrayBufferWriter<byte>(1024);
            raw.ResetWrittenCount();
            canon.ResetWrittenCount();

            var rawWriter = s_rawWriter;
            if (rawWriter is null) s_rawWriter = rawWriter = new Utf8JsonWriter(raw);
            else rawWriter.Reset(raw);
            JsonSerializer.Serialize(rawWriter, value, Json);
            rawWriter.Flush();

            using var document = JsonDocument.Parse(raw.WrittenMemory);
            var canonWriter = s_canonicalWriter;
            if (canonWriter is null) s_canonicalWriter = canonWriter = new Utf8JsonWriter(canon);
            else canonWriter.Reset(canon);
            Canonical(canonWriter, document.RootElement);
            canonWriter.Flush();

            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(canon.WrittenSpan, hash);
            return Convert.ToHexStringLower(hash);
        }
        finally
        {
            if (s_rawBuffer is { Capacity: > 262144 }) s_rawBuffer = null;
            if (s_canonicalBuffer is { Capacity: > 262144 }) s_canonicalBuffer = null;
            s_hashInUse = false;
        }
    }
    private static string HashSlow<T>(T value)
    {
        var raw = new ArrayBufferWriter<byte>(1024);
        using (var rawWriter = new Utf8JsonWriter(raw))
            JsonSerializer.Serialize(rawWriter, value, Json);
        using var document = JsonDocument.Parse(raw.WrittenMemory);
        var canon = new ArrayBufferWriter<byte>(1024);
        using (var canonWriter = new Utf8JsonWriter(canon))
            Canonical(canonWriter, document.RootElement);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(canon.WrittenSpan, hash);
        return Convert.ToHexStringLower(hash);
    }
    private static void Canonical(Utf8JsonWriter writer, JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            int count = 0;
            foreach (var _ in element.EnumerateObject()) count++;
            if (count == 1)
            {
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    Canonical(writer, property.Value);
                }
            }
            else if (count > 1)
            {
                var props = ArrayPool<JsonProperty>.Shared.Rent(count);
                try
                {
                    int idx = 0;
                    foreach (var property in element.EnumerateObject()) props[idx++] = property;
                    Array.Sort(props, 0, count, JsonPropertyNameComparer.Instance);
                    for (int i = 0; i < count; i++)
                    {
                        writer.WritePropertyName(props[i].Name);
                        Canonical(writer, props[i].Value);
                    }
                }
                finally
                {
                    ArrayPool<JsonProperty>.Shared.Return(props, clearArray: true);
                }
            }
            writer.WriteEndObject();
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in element.EnumerateArray()) Canonical(writer, item);
            writer.WriteEndArray();
        }
        else element.WriteTo(writer);
    }
    private sealed class JsonPropertyNameComparer : IComparer<JsonProperty>
    {
        public static readonly JsonPropertyNameComparer Instance = new();
        public int Compare(JsonProperty x, JsonProperty y) => string.CompareOrdinal(x.Name, y.Name);
    }
}

public sealed class ExactInt64Converter : JsonConverter<long>
{
    public override long Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if(reader.TokenType==JsonTokenType.String)
        {
            string text=reader.GetString()!;
            if(long.TryParse(text,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out long exact)&&
                exact.ToString(CultureInfo.InvariantCulture)==text) return exact;
            throw new JsonException("Expected a canonical decimal Int64 string.");
        }
        if(reader.TokenType==JsonTokenType.Number&&reader.TryGetInt64(out long value)&&value is >=-9007199254740991 and <=9007199254740991)
            return value;
        throw new JsonException("Int64 values outside the exact JSON number range require decimal strings.");
    }
    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options)
    {
        Span<byte> buf = stackalloc byte[24];
        Utf8Formatter.TryFormat(value, buf, out int written);
        writer.WriteStringValue(buf[..written]);
    }
}

public sealed class ExactUInt64Converter : JsonConverter<ulong>
{
    public override ulong Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)
    {
        if(reader.TokenType==JsonTokenType.String)
        {
            string text=reader.GetString()!;
            if(ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out ulong exact)&&
                exact.ToString(CultureInfo.InvariantCulture)==text) return exact;
            throw new JsonException("Expected a canonical decimal UInt64 string.");
        }
        if(reader.TokenType==JsonTokenType.Number&&reader.TryGetUInt64(out ulong value)&&value<=9007199254740991) return value;
        throw new JsonException("UInt64 values outside the exact JSON number range require decimal strings.");
    }
    public override void Write(Utf8JsonWriter writer,ulong value,JsonSerializerOptions options)
    {
        Span<byte> buf = stackalloc byte[24];
        Utf8Formatter.TryFormat(value, buf, out int written);
        writer.WriteStringValue(buf[..written]);
    }
}
