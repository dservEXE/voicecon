using System.Buffers.Binary;
namespace Voicecon;
public static class H264Packet
{
    public const int Header = 14, Limit = 2 * 1024 * 1024;
    public static bool IsH264(byte[] p) => p.Length > Header && p[5] == (byte)'H' && p[6] == (byte)'2' && p[7] == (byte)'6' && p[8] == (byte)'4';
    public static bool Valid(byte[] p) => IsH264(p) && p.Length <= Limit && p[0] is 1 or 2 && p[13] <= 1 && Width(p) is >= 2 and <= 7680 && Height(p) is >= 2 and <= 4320 && (long)Width(p) * Height(p) <= 33_177_600;
    public static int Width(byte[] p) => BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(9));
    public static int Height(byte[] p) => BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(11));
    public static byte[] Wrap(byte[] data, byte kind, uint sequence, Size size, bool key)
    {
        var p = new byte[data.Length + Header]; p[0] = kind; BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(1), sequence); "H264"u8.CopyTo(p.AsSpan(5));
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(9), (ushort)size.Width); BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(11), (ushort)size.Height); p[13] = key ? (byte)1 : (byte)0; data.CopyTo(p, Header); return p;
    }
}

public sealed class VideoAssembler
{
    private readonly Dictionary<byte, Assembly> active = [];
    public byte[]? Add(byte[] part)
    {
        if (part.Length < 15 || part.Length > 16_015 || part[0] != 0x81 || part[1] is not (1 or 2)) return null;
        var seq = BinaryPrimitives.ReadUInt32LittleEndian(part.AsSpan(2)); var index = BinaryPrimitives.ReadUInt16LittleEndian(part.AsSpan(6)); var count = BinaryPrimitives.ReadUInt16LittleEndian(part.AsSpan(8)); var size = BinaryPrimitives.ReadInt32LittleEndian(part.AsSpan(10));
        if (size is < 15 or > H264Packet.Limit || count != (size + 15999) / 16000 || index >= count) return null;
        var offset = index * 16000; if (part.Length - 14 != Math.Min(16000, size - offset)) return null;
        if (index == 0) active[part[1]] = new(seq, new byte[size]);
        if (!active.TryGetValue(part[1], out var a) || a.Sequence != seq || a.Data.Length != size || a.Next != index) return null;
        part.AsSpan(14).CopyTo(a.Data.AsSpan(offset)); a.Next++;
        if (a.Next != count) return null; active.Remove(part[1]); return a.Data;
    }
    public static IEnumerable<byte[]> Split(byte[] frame)
    {
        var count = (frame.Length + 15999) / 16000;
        for (var i = 0; i < count; i++)
        {
            var length = Math.Min(16000, frame.Length - i * 16000); var p = new byte[14 + length]; p[0] = 0x81; p[1] = frame[0]; frame.AsSpan(1, 4).CopyTo(p.AsSpan(2));
            BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(6), (ushort)i); BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(8), (ushort)count); BinaryPrimitives.WriteInt32LittleEndian(p.AsSpan(10), frame.Length); frame.AsSpan(i * 16000, length).CopyTo(p.AsSpan(14)); yield return p;
        }
    }
    private sealed class Assembly(uint seq, byte[] data) { public uint Sequence = seq; public byte[] Data = data; public int Next; }
}

public static partial class VideoCodec
{
    internal static bool ValidJpeg(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8 || data[0] != 0xFF || data[1] != 0xD8) return false;
        var at = 2;
        while (at + 8 < data.Length)
        {
            if (data[at++] != 0xFF) return false; while (at < data.Length && data[at] == 0xFF) at++;
            if (at >= data.Length) return false; var marker = data[at++]; if (marker is 0xD9 or 0xDA) return false;
            if (at + 2 > data.Length) return false; var length = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(at, 2)); if (length < 2 || at + length > data.Length) return false;
            if (marker is 0xC0 or 0xC2)
            {
                if (length < 8) return false; var h = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(at + 3, 2)); var w = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(at + 5, 2)); return w is > 0 and <= 1280 && h is > 0 and <= 720;
            }
            at += length;
        }
        return false;
    }
}
