using System.Buffers.Binary;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;

namespace ModMender.Core;

/// <summary> Creates the index (_id) textures that Dawntrail uses to select color table rows. </summary>
public static class IndexTexture
{
    private const int  HeaderSize = 80;
    private const uint Bgra8      = 0x1450;
    private const uint Bgrx8      = 0x1451;
    private const uint Bc1        = 0x3420;
    private const uint Bc3        = 0x3431;
    private const uint Bc7        = 0x6432;

    /// <summary> Build an index texture from the alpha channel of an old normal map, which used to select the row. </summary>
    public static byte[] FromNormal(ReadOnlySpan<byte> normal)
    {
        var (width, height, alpha) = ReadAlpha(normal);
        Span<uint> lookup = stackalloc uint[256];
        for (var i = 0; i < 256; ++i)
        {
            var (pair, blend) = Convert((byte)i);
            // Stored as BGRA. Red selects the row pair, green blends from the second to the first row of the pair.
            lookup[i] = 0xFF000000u | ((uint)(pair * 17) << 16) | ((uint)blend << 8);
        }

        var ret = new byte[HeaderSize + 4 * width * height];
        BinaryPrimitives.WriteUInt32LittleEndian(ret, 0x00800000);
        BinaryPrimitives.WriteUInt32LittleEndian(ret.AsSpan(4), Bgra8);
        BinaryPrimitives.WriteUInt16LittleEndian(ret.AsSpan(8), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(ret.AsSpan(10), (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(ret.AsSpan(12), 1);
        ret[14] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(ret.AsSpan(28), HeaderSize);
        for (var i = 0; i < alpha.Length; ++i)
            BinaryPrimitives.WriteUInt32LittleEndian(ret.AsSpan(HeaderSize + 4 * i), lookup[alpha[i]]);
        return ret;
    }

    /// <summary> Split an old row value (17 per row) into a row pair and the blend inside of that pair. </summary>
    /// <remarks> Blending between two pairs is no longer possible, those values are clamped to the closer row. </remarks>
    public static (int Pair, byte Blend) Convert(byte alpha)
    {
        var row    = alpha / 17f;
        var pair   = Math.Min(7, (int)((row + 0.5f) / 2));
        var second = Math.Clamp(row - 2 * pair, 0, 1);
        return (pair, (byte)MathF.Round(255 * (1 - second)));
    }

    public static (int Width, int Height, byte[] Alpha) ReadAlpha(ReadOnlySpan<byte> tex)
    {
        if (tex.Length < HeaderSize)
            throw new InvalidDataException("Texture is too small.");

        var format = BinaryPrimitives.ReadUInt32LittleEndian(tex[4..]);
        int width  = BinaryPrimitives.ReadUInt16LittleEndian(tex[8..]);
        int height = BinaryPrimitives.ReadUInt16LittleEndian(tex[10..]);
        var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(tex[28..]);
        var data   = tex[(offset is 0 ? HeaderSize : offset)..];
        return (width, height, format switch
        {
            Bgra8 or Bgrx8 => ReadBgra(data, width, height),
            Bc1            => ReadBc1(data, width, height),
            Bc3            => ReadBc3(data, width, height),
            Bc7            => ReadBc7(data, width, height),
            _              => throw new NotSupportedException($"Normal map format 0x{format:X} has no usable row data."),
        });
    }

    private static byte[] ReadBgra(ReadOnlySpan<byte> data, int width, int height)
    {
        var ret = new byte[width * height];
        for (var i = 0; i < ret.Length; ++i)
            ret[i] = data[4 * i + 3];
        return ret;
    }

    /// <summary> BC1 only knows opaque and transparent, so these normal maps use the last and the first row. </summary>
    private static byte[] ReadBc1(ReadOnlySpan<byte> data, int width, int height)
    {
        var ret = new byte[width * height];
        var pos = 0;
        for (var blockY = 0; blockY < height; blockY += 4)
        for (var blockX = 0; blockX < width; blockX += 4, pos += 8)
        {
            var punchThrough = BinaryPrimitives.ReadUInt16LittleEndian(data[pos..]) <= BinaryPrimitives.ReadUInt16LittleEndian(data[(pos + 2)..]);
            var bits         = BinaryPrimitives.ReadUInt32LittleEndian(data[(pos + 4)..]);
            for (var y = 0; y < 4; ++y)
            for (var x = 0; x < 4; ++x, bits >>= 2)
                if (blockY + y < height && blockX + x < width)
                    ret[(blockY + y) * width + blockX + x] = punchThrough && (bits & 3) == 3 ? (byte)0 : (byte)255;
        }

        return ret;
    }

    private static byte[] ReadBc3(ReadOnlySpan<byte> data, int width, int height)
    {
        var        ret     = new byte[width * height];
        var        pos     = 0;
        Span<byte> palette = stackalloc byte[8];
        for (var blockY = 0; blockY < height; blockY += 4)
        for (var blockX = 0; blockX < width; blockX += 4, pos += 16)
        {
            int a = data[pos], b = data[pos + 1];
            palette[0] = (byte)a;
            palette[1] = (byte)b;
            if (a > b)
            {
                for (var i = 1; i < 7; ++i)
                    palette[i + 1] = (byte)(((7 - i) * a + i * b) / 7);
            }
            else
            {
                for (var i = 1; i < 5; ++i)
                    palette[i + 1] = (byte)(((5 - i) * a + i * b) / 5);
                palette[6] = 0;
                palette[7] = 255;
            }

            var bits = BinaryPrimitives.ReadUInt64LittleEndian(data[pos..]) >> 16;
            for (var y = 0; y < 4; ++y)
            for (var x = 0; x < 4; ++x, bits >>= 3)
                if (blockY + y < height && blockX + x < width)
                    ret[(blockY + y) * width + blockX + x] = palette[(int)(bits & 7)];
        }

        return ret;
    }

    private static byte[] ReadBc7(ReadOnlySpan<byte> data, int width, int height)
    {
        var size   = (width + 3) / 4 * ((height + 3) / 4) * 16;
        var pixels = new BcDecoder().DecodeRaw(data[..size].ToArray(), width, height, CompressionFormat.Bc7);
        var ret    = new byte[width * height];
        for (var i = 0; i < ret.Length; ++i)
            ret[i] = pixels[i].a;
        return ret;
    }
}
