using System.Buffers.Binary;
using System.Text;

namespace ModMender.Core;

/// <summary> A minimal, loss-less reader and writer for .mtrl files. </summary>
/// <remarks> Unknown data (UV sets, additional data, shader keys) is kept as it is. </remarks>
public sealed class MtrlDocument
{
    public const uint NormalSampler   = 0x0C5EC1F1;
    public const uint IndexSampler    = 0x565F8FD8;
    public const uint SpecularSampler = 0x2B99E025;
    public const uint MaskSampler     = 0x8A4E82B6;

    public const int LegacyTableSize = 16 * 32;
    public const int LegacyDyeSize   = 16 * 2;
    public const int TableSize       = 32 * 64;
    public const int DyeSize         = 32 * 4;

    private const uint HasTableFlag = 0x4;
    private const uint HasDyeFlag   = 0x8;

    public sealed record Texture(string Path, ushort Flags);

    public readonly record struct Named(ushort StringOffset, ushort Index);

    public readonly record struct Key(uint Id, uint Value);

    public sealed record Constant(uint Id, byte[] Value);

    public readonly record struct Sampler(uint Id, uint Flags, byte Texture);

    public uint           Version;
    public string         Shader = string.Empty;
    public List<Texture>  Textures  = [];
    public List<(string Name, ushort Index)> UvSets    = [];
    public List<(string Name, ushort Index)> ColorSets = [];
    public byte[]         AdditionalData = [];
    public byte[]         DataSet        = [];
    public List<Key>      Keys      = [];
    public List<Constant> Constants = [];
    public List<Sampler>  Samplers  = [];
    public uint           ShaderFlags;

    public uint TableFlags
        => AdditionalData.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(AdditionalData) : 0;

    public bool HasTable
        => DataSet.Length >= LegacyTableSize && (TableFlags & HasTableFlag) != 0;

    public bool HasLegacyTable
        => HasTable && DataSet.Length < TableSize;

    public string? TextureOf(uint sampler)
    {
        foreach (var s in Samplers)
            if (s.Id == sampler && s.Texture < Textures.Count)
                return Textures[s.Texture].Path;
        return null;
    }

    public bool HasConstant(uint id)
        => Constants.Any(c => c.Id == id);

    public static MtrlDocument Parse(ReadOnlySpan<byte> data)
    {
        var r       = new Reader(data);
        var ret     = new MtrlDocument { Version = r.U32() };
        var size    = r.U16();
        var dataSet = r.U16();
        var strings = r.U16();
        var shader  = r.U16();
        int tex     = r.U8(), uv = r.U8(), cs = r.U8(), add = r.U8();
        if (size != data.Length)
            throw new InvalidDataException($"Material header states {size} bytes, but the file has {data.Length}.");

        var texRaw = r.Pairs(tex);
        var uvRaw  = r.Pairs(uv);
        var csRaw  = r.Pairs(cs);
        var table  = r.Bytes(strings);

        ret.Shader    = ReadString(table, shader);
        ret.Textures  = texRaw.Select(t => new Texture(ReadString(table, t.StringOffset), t.Index)).ToList();
        ret.UvSets    = uvRaw.Select(t => (ReadString(table, t.StringOffset), t.Index)).ToList();
        ret.ColorSets = csRaw.Select(t => (ReadString(table, t.StringOffset), t.Index)).ToList();

        ret.AdditionalData = r.Bytes(add);
        ret.DataSet        = r.Bytes(dataSet);

        int valueSize = r.U16(), keys = r.U16(), constants = r.U16(), samplers = r.U16();
        ret.ShaderFlags = r.U32();
        for (var i = 0; i < keys; ++i)
            ret.Keys.Add(new Key(r.U32(), r.U32()));

        var constantRaw = new (uint Id, ushort Offset, ushort Size)[constants];
        for (var i = 0; i < constants; ++i)
            constantRaw[i] = (r.U32(), r.U16(), r.U16());
        for (var i = 0; i < samplers; ++i)
        {
            ret.Samplers.Add(new Sampler(r.U32(), r.U32(), r.U8()));
            r.Bytes(3);
        }

        var values = r.Bytes(valueSize);
        foreach (var (id, offset, length) in constantRaw)
        {
            // Some tools wrote constants without values. The game accepts those, so treat the missing part as zero.
            var value = new byte[length];
            if (offset < values.Length)
                values.AsSpan(offset, Math.Min(length, values.Length - offset)).CopyTo(value);
            ret.Constants.Add(new Constant(id, value));
        }

        return ret;
    }

    public byte[] Write()
    {
        var strings = new MemoryStream();
        var offsets = new Dictionary<string, ushort>(StringComparer.Ordinal);

        ushort Add(string text)
        {
            if (offsets.TryGetValue(text, out var existing))
                return existing;
            var offset = checked((ushort)strings.Position);
            strings.Write(Encoding.UTF8.GetBytes(text));
            strings.WriteByte(0);
            offsets.Add(text, offset);
            return offset;
        }

        using var ms = new MemoryStream();
        using var w  = new BinaryWriter(ms);
        var tex = Textures.Select(t => new Named(Add(t.Path), t.Flags)).ToArray();
        var uv  = UvSets.Select(t => new Named(Add(t.Name), t.Index)).ToArray();
        var cs  = ColorSets.Select(t => new Named(Add(t.Name), t.Index)).ToArray();
        var shader = Add(Shader);
        while (strings.Position % 4 != 0)
            strings.WriteByte(0);

        w.Write(Version);
        w.Write((ushort)0);
        w.Write(checked((ushort)DataSet.Length));
        w.Write(checked((ushort)strings.Length));
        w.Write(shader);
        w.Write(checked((byte)tex.Length));
        w.Write(checked((byte)uv.Length));
        w.Write(checked((byte)cs.Length));
        w.Write(checked((byte)AdditionalData.Length));
        foreach (var t in tex.Concat(uv).Concat(cs))
        {
            w.Write(t.StringOffset);
            w.Write(t.Index);
        }

        w.Write(strings.ToArray());
        w.Write(AdditionalData);
        w.Write(DataSet);
        w.Write(checked((ushort)Constants.Sum(c => c.Value.Length)));
        w.Write(checked((ushort)Keys.Count));
        w.Write(checked((ushort)Constants.Count));
        w.Write(checked((ushort)Samplers.Count));
        w.Write(ShaderFlags);
        foreach (var k in Keys)
        {
            w.Write(k.Id);
            w.Write(k.Value);
        }

        ushort valueOffset = 0;
        foreach (var c in Constants)
        {
            w.Write(c.Id);
            w.Write(valueOffset);
            w.Write(checked((ushort)c.Value.Length));
            valueOffset += (ushort)c.Value.Length;
        }

        foreach (var s in Samplers)
        {
            w.Write(s.Id);
            w.Write(s.Flags);
            w.Write((uint)s.Texture);
        }

        foreach (var c in Constants)
            w.Write(c.Value);

        w.Flush();
        var ret = ms.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(ret.AsSpan(4), checked((ushort)ret.Length));
        return ret;
    }

    /// <summary> Convert a 16 row color table (and dye table) to the 32 row layout. The rows keep their positions. </summary>
    /// <param name="glass"> Glass uses the other layout of the new table, in which gloss and specular strength do not exist. </param>
    public void UpgradeTable(bool glass = false)
    {
        if (!HasLegacyTable)
            return;

        var hasDye = (TableFlags & HasDyeFlag) != 0 && DataSet.Length >= LegacyTableSize + LegacyDyeSize;
        var ret    = new byte[TableSize + (hasDye ? DyeSize : 0)];
        for (var row = 0; row < 32; ++row)
            WriteDefaultRow(ret.AsSpan(row * 64, 64), glass);

        for (var row = 0; row < 16; ++row)
        {
            var from = DataSet.AsSpan(row * 32, 32);
            var to   = ret.AsSpan(row * 64, 64);
            Half(from, 0, to, 0);   // Diffuse
            Half(from, 1, to, 1);
            Half(from, 2, to, 2);
            if (!glass)
            {
                Half(from, 7, to, 3); // Gloss
                Half(from, 4, to, 4); // Specular
                Half(from, 5, to, 5);
                Half(from, 6, to, 6);
                Half(from, 3, to, 7); // Specular strength
            }

            Half(from, 8, to, 8);   // Emissive
            Half(from, 9, to, 9);
            Half(from, 10, to, 10);
            Half(from, 11, to, 25); // Tile index
            Half(from, 12, to, 28); // Tile transform
            Half(from, 13, to, 29);
            Half(from, 14, to, 30);
            Half(from, 15, to, 31);
        }

        if (hasDye)
            for (var row = 0; row < 16; ++row)
            {
                var old = BinaryPrimitives.ReadUInt16LittleEndian(DataSet.AsSpan(LegacyTableSize + 2 * row));
                // The dye templates of the new shaders start at 1000.
                var now = ((uint)((old >> 5) + (glass ? 1000 : 0)) << 16) | (uint)(old & 0x1F);
                BinaryPrimitives.WriteUInt32LittleEndian(ret.AsSpan(TableSize + 4 * row), now);
            }

        DataSet = ret;
        // Bits 4 to 11 hold log2 of the table dimensions: 8 vectors by 32 rows.
        var flags = (TableFlags & ~0xFF8u) | 0x530u | (hasDye ? HasDyeFlag : 0);
        BinaryPrimitives.WriteUInt32LittleEndian(AdditionalData, flags);
        return;

        static void Half(ReadOnlySpan<byte> from, int f, Span<byte> to, int t)
            => from.Slice(2 * f, 2).CopyTo(to[(2 * t)..]);
    }

    private static void WriteDefaultRow(Span<byte> row, bool glass)
    {
        ReadOnlySpan<(int Index, float Value)> values = glass
            ?
            [
                (0, 1), (1, 1), (2, 1), (3, 1), (4, 0.8100586f), (5, 0.8100586f), (6, 0.8100586f), (11, 1), (12, 1), (14, 2.5f), (16, 0.5f), (21, 1),
                (26, 1), (27, 5), (28, 16), (31, 16),
            ]
            :
            [
                (0, 1), (1, 1), (2, 1), (3, 20), (4, 1), (5, 1), (6, 1), (7, 1), (25, 0.5f / 64), (26, 1), (28, 16), (31, 16),
            ];
        row.Clear();
        foreach (var (index, value) in values)
            BinaryPrimitives.WriteHalfLittleEndian(row[(2 * index)..], (Half)value);
    }

    private static string ReadString(byte[] table, int offset)
    {
        if (offset >= table.Length)
            throw new InvalidDataException("String offset is out of bounds.");
        var end = Array.IndexOf(table, (byte)0, offset);
        return Encoding.UTF8.GetString(table, offset, (end < 0 ? table.Length : end) - offset);
    }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private          int                _pos;

        private ReadOnlySpan<byte> Take(int count)
        {
            if (count > _data.Length - _pos)
                throw new InvalidDataException("Unexpected end of material file.");
            _pos += count;
            return _data.Slice(_pos - count, count);
        }

        public byte   U8()             => Take(1)[0];
        public ushort U16()            => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public uint   U32()            => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public byte[] Bytes(int count) => Take(count).ToArray();

        public Named[] Pairs(int count)
        {
            var ret = new Named[count];
            for (var i = 0; i < count; ++i)
                ret[i] = new Named(U16(), U16());
            return ret;
        }
    }
}
