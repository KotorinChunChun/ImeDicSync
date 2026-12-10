using System.IO;
using System.Text;

namespace ImeSync;

// The raw encoding of every untouched protobuf field survives a round trip.
internal readonly record struct GoogleProtoField(int Number, int Wire, ReadOnlyMemory<byte> Raw,
    ReadOnlyMemory<byte> Payload, ulong Integer, int Offset = 0, int PayloadOffset = 0)
{
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    internal static List<GoogleProtoField> Parse(ReadOnlyMemory<byte> data,
        GoogleDictionaryFormatLocation location = default)
    {
        List<GoogleProtoField> fields = new();
        var bytes = data.Span;
        int offset = 0;
        while (offset < bytes.Length)
        {
            int start = offset;
            var (number, wire) = Tag(bytes, ref offset, location);
            int content = offset;
            ulong integer = SkipValue(bytes, ref offset, number, wire, 0, ref content, location, start);
            fields.Add(new(number, wire, data[start..offset], data[content..offset], integer, start, content));
        }
        return fields;
    }

    private static (int Number, int Wire) Tag(ReadOnlySpan<byte> bytes, ref int offset,
        GoogleDictionaryFormatLocation location)
    {
        int start = offset;
        ulong tag = Varint(bytes, ref offset, location);
        if (tag < 8 || tag > uint.MaxValue) throw location.Corrupt("invalid-tag", start);
        return ((int)(tag >> 3), (int)(tag & 7));
    }

    private static ulong SkipValue(ReadOnlySpan<byte> bytes, ref int offset, int number, int wire,
        int depth, ref int content, GoogleDictionaryFormatLocation location, int tagOffset)
    {
        switch (wire)
        {
            case 0: return Varint(bytes, ref offset, location, number, wire);
            case 1: Advance(bytes, ref offset, 8, location, number, wire); break;
            case 2:
                ulong size = Varint(bytes, ref offset, location, number, wire);
                content = offset;
                Advance(bytes, ref offset, size, location, number, wire);
                break;
            case 3:
                if (depth >= 64) throw location.Corrupt("group-depth-limit", tagOffset, number, wire);
                while (true)
                {
                    int nestedOffset = offset;
                    var (nested, nestedWire) = Tag(bytes, ref offset, location);
                    if (nestedWire == 4)
                    {
                        if (nested != number) throw location.Corrupt("mismatched-group-end", nestedOffset, nested, nestedWire);
                        break;
                    }
                    int unused = offset;
                    SkipValue(bytes, ref offset, nested, nestedWire, depth + 1, ref unused, location, nestedOffset);
                }
                break;
            case 5: Advance(bytes, ref offset, 4, location, number, wire); break;
            default: throw location.Corrupt("invalid-wire-type", tagOffset, number, wire);
        }
        return 0;
    }

    private static void Advance(ReadOnlySpan<byte> bytes, ref int offset, ulong count,
        GoogleDictionaryFormatLocation location, int number, int wire)
    {
        if (count > (ulong)(bytes.Length - offset)) throw location.Corrupt("truncated-value", offset, number, wire);
        offset += (int)count;
    }

    private static ulong Varint(ReadOnlySpan<byte> bytes, ref int offset, GoogleDictionaryFormatLocation location,
        int? number = null, int? wire = null)
    {
        int start = offset;
        ulong value = 0;
        for (int shift = 0; shift < 64 && offset < bytes.Length; shift += 7)
        {
            byte part = bytes[offset++];
            if (shift == 63 && part > 1) throw location.Corrupt("varint-overflow", start, number, wire);
            value |= (ulong)(part & 127) << shift;
            if ((part & 128) == 0) return value;
        }
        throw location.Corrupt("truncated-varint", start, number, wire);
    }

    private static void WriteVarint(Stream stream, ulong value)
    {
        while (value > 127)
        {
            stream.WriteByte((byte)((value & 127) | 128));
            value >>= 7;
        }
        stream.WriteByte((byte)value);
    }

    internal static GoogleProtoField Bytes(int number, ReadOnlyMemory<byte> content)
    {
        using var stream = new MemoryStream();
        WriteVarint(stream, ((ulong)number << 3) | 2);
        WriteVarint(stream, (ulong)content.Length);
        stream.Write(content.Span);
        return new(number, 2, stream.ToArray(), content, 0);
    }

    internal static GoogleProtoField Text(int number, string value) => Bytes(number, Utf8.GetBytes(value));

    internal static GoogleProtoField UInt(int number, ulong value)
    {
        using var stream = new MemoryStream();
        WriteVarint(stream, (ulong)number << 3);
        WriteVarint(stream, value);
        return new(number, 0, stream.ToArray(), default, value);
    }

    internal static byte[] Encode(IEnumerable<GoogleProtoField> fields)
    {
        using var stream = new MemoryStream();
        foreach (var field in fields) stream.Write(field.Raw.Span);
        return stream.ToArray();
    }

    internal static GoogleProtoField? Single(List<GoogleProtoField> fields, int number, int wire,
        GoogleDictionaryFormatLocation location = default)
    {
        GoogleProtoField? found = null;
        foreach (var field in fields)
        {
            if (field.Number != number) continue;
            if (found.HasValue) throw location.Corrupt("duplicate-field", field.Offset, field.Number, field.Wire);
            if (field.Wire != wire) throw location.Corrupt("unexpected-wire-type", field.Offset, field.Number, field.Wire);
            found = field;
        }
        return found;
    }

    internal static string ReadText(List<GoogleProtoField> fields, int number,
        GoogleDictionaryFormatLocation location = default)
    {
        if (Single(fields, number, 2, location) is not { } field) return "";
        try
        {
            return Utf8.GetString(field.Payload.Span);
        }
        catch (DecoderFallbackException error)
        {
            throw location.Corrupt("invalid-utf8", field.PayloadOffset + Math.Max(error.Index, 0), field.Number, field.Wire);
        }
    }
}
