using System.Buffers.Binary;
using System.IO.Compression;

namespace NorthStar.Core;

/// <summary>Bounded PNG integrity checks shared by downloads, local skins and migration.</summary>
public static class TexturePng
{
    public const int MaximumBytes = 1024 * 1024;
    public static void Validate(ReadOnlySpan<byte> bytes, bool cape = false, bool slim = false)
    {
        if (bytes.Length > MaximumBytes || bytes.Length < 33 || !bytes[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw new InvalidDataException("纹理必须是有效的 PNG，且不超过 1 MiB。");
        if (BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]) != 13 || !bytes.Slice(12, 4).SequenceEqual("IHDR"u8)) throw Invalid();
        var width = BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]);
        var height = BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]);
        if (cape ? width is < 64 or > 1024 || height is < 32 or > 512 || width % 64 != 0 || height * 2 != width : width != 64 || height is not (32 or 64))
            throw new InvalidDataException(cape ? "披风尺寸必须为 64×32 的整数倍，最大 1024×512。" : "皮肤必须为 64×64 或 64×32 PNG。");
        if (!cape && slim && height == 32) throw new InvalidDataException("传统皮肤不支持纤细手臂。");
        int depth = bytes[24], color = bytes[25], interlace = bytes[28];
        var channels = color switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw Invalid() };
        if (!(color switch { 0 => depth is 1 or 2 or 4 or 8 or 16, 3 => depth is 1 or 2 or 4 or 8, _ => depth is 8 or 16 }) || bytes[26] != 0 || bytes[27] != 0 || interlace > 1) throw Invalid();
        using var compressed = new MemoryStream();
        var offset = 8; var sawData = false; var endedData = false; var palette = false; var ended = false;
        while (offset < bytes.Length)
        {
            if (bytes.Length - offset < 12) throw Invalid();
            var size = BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
            if (size > bytes.Length - offset - 12) throw Invalid();
            var length = (int)size; var type = bytes.Slice(offset + 4, 4); var payload = bytes.Slice(offset + 8, length);
            uint crc = uint.MaxValue;
            foreach (var value in bytes.Slice(offset + 4, length + 4))
            {
                crc ^= value;
                for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0);
            }
            if (~crc != BinaryPrimitives.ReadUInt32BigEndian(bytes[(offset + length + 8)..])) throw Invalid();
            if (type.SequenceEqual("IHDR"u8)) { if (offset != 8) throw Invalid(); }
            else if (type.SequenceEqual("PLTE"u8))
            {
                if (sawData || palette || length == 0 || length % 3 != 0 || length > 768 || color is 0 or 4 || color == 3 && length / 3 > 1 << depth) throw Invalid();
                palette = true;
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (endedData || color == 3 && !palette) throw Invalid();
                sawData = true; compressed.Write(payload);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                if (!sawData || length != 0 || offset + 12 != bytes.Length) throw Invalid();
                ended = true; break;
            }
            else
            {
                if (sawData) endedData = true;
                // Unknown critical chunks cannot be safely decoded as a PNG.
                if ((type[0] & 32) == 0) throw Invalid();
            }
            offset += length + 12;
        }
        if (!ended) throw Invalid();
        compressed.Position = 0;
        using var decoded = new ZLibStream(compressed, CompressionMode.Decompress);
        var row = new byte[(int)width * channels * depth / 8 + 1];
        var passes = interlace == 0 ? new[] { (0, 0, 1, 1) } : new[] { (0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2) };
        try
        {
            foreach (var (x, y, dx, dy) in passes)
            {
                var columns = ((int)width - x + dx - 1) / dx; var rows = ((int)height - y + dy - 1) / dy;
                if (columns <= 0 || rows <= 0) continue;
                var rowBytes = (columns * channels * depth + 7) / 8;
                for (var i = 0; i < rows; i++)
                {
                    var filter = decoded.ReadByte(); if (filter is < 0 or > 4) throw Invalid();
                    decoded.ReadExactly(row.AsSpan(0, rowBytes));
                }
            }
            if (decoded.ReadByte() != -1) throw Invalid();
        }
        catch (EndOfStreamException) { throw Invalid(); }
    }
    private static InvalidDataException Invalid() => new("PNG 纹理损坏或格式无效。");
}
