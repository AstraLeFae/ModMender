using System.Buffers.Binary;
using System.Text;

namespace ModMender.Core;

/// <summary>
/// The binary Havok tagfile inside of animation files. It is parsed completely, but never written again as a whole:
/// <see cref="Extend"/> copies the existing bytes, so data that is not understood can not get lost.
/// </summary>
internal sealed class HavokTagfile
{
    private const ulong Magic = 0xD011FACECAB00D1E;

    // Tags in front of each item of the file.
    private const int FileInfo = 1, Metadata = 2, ObjectRemember = 3, Object = 4, EndOfFile = 7;

    // The lower four bits of a member type, and its two flags.
    public const int Raw = 1, Int = 2, Real = 3, Vec16 = 7, Reference = 8, Struct = 9, String = 10;
    private const int Kind = 0x0F, Array = 0x10, Tuple = 0x20;

    public sealed record Member(string Name, int Type, int Count, string? Class);

    public sealed record HavokType(string Name, Member[] Members);

    /// <summary> Values are in the order of the members of the type, null if they are not stored. </summary>
    public sealed record HavokObject(HavokType Type, object?[] Values, int Tag, int TypeIndex, int Start, int End)
    {
        public object? this[string member]
            => System.Array.FindIndex(Type.Members, m => m.Name == member) is >= 0 and var i ? Values[i] : null;
    }

    private sealed record Ints(long Size, long[] Values);

    /// <summary> Arrays of structs are stored by member. </summary>
    private sealed record Structs(int Count, object?[] Columns);

    private readonly byte[]                         _data;
    private readonly List<string>                   _strings   = ["string", string.Empty];
    private readonly List<HavokType>                _typeList  = [new("object", [])];
    private readonly Dictionary<string, HavokType>  _types     = [];
    private          int                            _pos       = 8;
    private readonly int                            _end;

    public long Version { get; private set; }

    /// <summary> The first entry is null, because references use 0 for nothing. </summary>
    public List<HavokObject?> Objects { get; } = [];

    public HavokTagfile(byte[] data)
    {
        _data = data;
        if (data.Length < 9 || BinaryPrimitives.ReadUInt64LittleEndian(data) != Magic)
            throw new InvalidDataException("The animation data is not in the expected format.");

        while (true)
        {
            var start = _pos;
            switch (ReadInt())
            {
                case FileInfo:
                    Version = ReadInt();
                    if (Version is < 1 or > 5)
                        throw new InvalidDataException($"The animation data has the unknown version {Version}.");
                    Objects.Add(null);
                    if (Version >= 4)
                        ReadString();
                    if (Version >= 5)
                        Take(6);
                    break;
                case Metadata: ReadType(); break;
                case ObjectRemember: ReadObject(ObjectRemember, start); break;
                case Object: ReadObject(Object, start); break;
                case EndOfFile: _end = start; return;
                default: throw new InvalidDataException("The animation data has an unknown item.");
            }
        }
    }

    public HavokObject Resolve(long reference)
        => reference > 0 && reference < Objects.Count
            ? Objects[(int)reference]!
            : throw new InvalidDataException("The animation data has an invalid reference.");

    public (HavokObject Object, long[] Animations, long[] Bindings) Container
    {
        get
        {
            var containers = Objects.Where(o => o?.Type.Name is "hkaAnimationContainer").ToArray();
            if (containers is not [{ } container])
                throw new InvalidDataException("The animation data does not have exactly one container.");
            return (container, container["animations"] as long[] ?? [], container["bindings"] as long[] ?? []);
        }
    }

    /// <summary> Add animations of another file. The bytes of this file stay as they are, except for the lists in the container. </summary>
    /// <param name="source"> The file to copy from. </param>
    /// <param name="bindings"> The bindings to copy. Each one comes with its animation. </param>
    public byte[] Extend(HavokTagfile source, IReadOnlyList<HavokObject> bindings)
    {
        var (container, animations, oldBindings) = Container;
        var newAnimations = animations.ToList();
        var newBindings   = oldBindings.ToList();
        var next          = Objects.Count;
        var added         = new Writer(this);
        foreach (var binding in bindings)
        {
            var animation = source.Resolve((long)(binding["animation"] ?? 0L));
            newAnimations.Add(next);
            added.WriteObject(animation, source, null);
            newBindings.Add(next + 1);
            added.WriteObject(binding, source, next);
            next += 2;
        }

        var values = container.Values.ToArray();
        Set("animations", newAnimations);
        Set("bindings", newBindings);
        var list = new Writer(this);
        list.WriteExisting(container with { Values = values });

        return
        [
            .. _data.AsSpan(0, container.Start), .. list.ToArray(), .. _data.AsSpan(container.End, _end - container.End),
            .. added.ToArray(), .. _data.AsSpan(_end),
        ];

        void Set(string name, List<long> references)
            => values[System.Array.FindIndex(container.Type.Members, m => m.Name == name)] = references.ToArray();
    }

    /// <summary> Whether two objects of different files have the same content. References are only compared by whether they exist. </summary>
    public static bool ContentEquals(HavokTagfile fileA, HavokObject a, HavokTagfile fileB, HavokObject b)
        => a.Type.Name == b.Type.Name && MembersEqual(fileA, a.Type, a.Values, fileB, b.Type, b.Values);

    private static bool MembersEqual(HavokTagfile fileA, HavokType typeA, object?[] a, HavokTagfile fileB, HavokType typeB, object?[] b)
    {
        var other = new Dictionary<string, (Member Member, object Value)>();
        for (var i = 0; i < b.Length; ++i)
            if (b[i] is { } value)
                other[typeB.Members[i].Name] = (typeB.Members[i], value);

        for (var i = 0; i < a.Length; ++i)
        {
            if (a[i] is not { } value)
                continue;
            if (!other.Remove(typeA.Members[i].Name, out var match) || match.Member != typeA.Members[i])
                return false;
            if (!ValueEquals(fileA, typeA.Members[i], value, fileB, match.Value))
                return false;
        }

        return other.Count is 0;
    }

    private static bool ValueEquals(HavokTagfile fileA, Member member, object a, HavokTagfile fileB, object b)
        => (a, b) switch
        {
            (long x, long y) => (member.Type & Kind) is Reference ? x is 0 == y is 0 : x == y,
            (long[] x, long[] y) => x.Length == y.Length && x.Zip(y).All(p => p.First is 0 == p.Second is 0),
            (Ints x, Ints y) => x.Values.AsSpan().SequenceEqual(y.Values),
            (byte[] x, byte[] y) => x.AsSpan().SequenceEqual(y),
            (string x, string y) => x == y,
            (string[] x, string[] y) => x.AsSpan().SequenceEqual(y),
            (object?[] x, object?[] y) => MembersEqual(fileA, fileA.TypeOf(member), x, fileB, fileB.TypeOf(member), y),
            (Structs x, Structs y) => x.Count == y.Count
             && MembersEqual(fileA, fileA.TypeOf(member), x.Columns, fileB, fileB.TypeOf(member), y.Columns),
            _ => false,
        };

    private HavokType TypeOf(Member member)
        => _types.GetValueOrDefault(member.Class ?? string.Empty)
         ?? throw new InvalidDataException($"The animation data has no type {member.Class}.");

    private void ReadType()
    {
        var name = ReadString();
        ReadInt();
        var members = At(_typeList, ReadInt()).Members.ToList();
        for (var count = Length(ReadInt()); count > 0; --count)
        {
            var member = ReadString();
            var type   = checked((int)ReadInt());
            var tuple  = (type & Tuple) != 0 ? Length(ReadInt()) : 0;
            members.Add(new Member(member, type, tuple, (type & Kind) is Reference or Struct ? ReadString() : null));
        }

        var ret = new HavokType(name, members.ToArray());
        _typeList.Add(ret);
        _types[name] = ret;
    }

    private void ReadObject(int tag, int start)
    {
        var index  = checked((int)ReadInt());
        var type   = At(_typeList, index);
        var values = ReadStruct(type);
        Objects.Add(new HavokObject(type, values, tag, index, start, _pos));
    }

    private object?[] ReadStruct(HavokType type)
    {
        var stored = ReadBits(type.Members.Length);
        var values = new object?[type.Members.Length];
        for (var i = 0; i < values.Length; ++i)
            if (stored[i])
                values[i] = ReadValue(type.Members[i]);
        return values;
    }

    private object ReadValue(Member member)
    {
        if ((member.Type & Array) != 0)
            return ReadArray(member, Length(ReadInt()));
        if ((member.Type & Tuple) != 0)
            return ReadArray(member, member.Count);

        return (member.Type & Kind) switch
        {
            Raw                               => Take(1).ToArray(),
            Int or Reference                  => ReadInt(),
            >= Real and <= Vec16 and var kind => Take(FloatBytes(kind)).ToArray(),
            Struct                            => ReadStruct(TypeOf(member)),
            String                            => ReadString(),
            _                                 => throw new InvalidDataException("The animation data has an unknown value."),
        };
    }

    private object ReadArray(Member member, int count)
    {
        switch (member.Type & Kind)
        {
            case Raw: return Take(count).ToArray();
            case Int:
                var size = Version >= 3 ? ReadInt() : 4;
                return new Ints(size, ReadInts(count));
            case Reference: return ReadInts(count);
            case >= Real and <= Vec16 and var kind: return Take(checked(count * FloatBytes(kind))).ToArray();
            case String:
                var strings = new string[count];
                for (var i = 0; i < count; ++i)
                    strings[i] = ReadString();
                return strings;
            case Struct:
                var type    = TypeOf(member);
                var stored  = ReadBits(type.Members.Length);
                var columns = new object?[type.Members.Length];
                for (var i = 0; i < columns.Length; ++i)
                    if (stored[i])
                        columns[i] = ReadArray(type.Members[i], count);
                return new Structs(count, columns);
            default: throw new InvalidDataException("The animation data has an unknown list.");
        }
    }

    private long[] ReadInts(int count)
    {
        var ret = new long[count];
        for (var i = 0; i < count; ++i)
            ret[i] = ReadInt();
        return ret;
    }

    private static int FloatBytes(int kind)
        => kind is Real ? 4 : (kind - Real) * 16;

    // Integers use one bit for the sign and one in each byte to continue.
    private long ReadInt()
    {
        var b        = Take(1)[0];
        var negative = (b & 1) != 0;
        var value    = (long)(b & 0x7F) >> 1;
        for (var shift = 6; (b & 0x80) != 0; shift += 7)
        {
            if (shift > 55)
                throw new InvalidDataException("The animation data has a damaged number.");
            b     =  Take(1)[0];
            value |= (long)(b & 0x7F) << shift;
        }

        return negative ? -value : value;
    }

    // Latin1 maps every byte to one character, so names in other encodings stay intact.
    private string ReadString()
    {
        var length = ReadInt();
        if (length < 0)
            return At(_strings, -length);

        var ret = Encoding.Latin1.GetString(Take(Length(length)));
        _strings.Add(ret);
        return ret;
    }

    private bool[] ReadBits(int count)
    {
        var bytes = Take((count + 7) / 8);
        var ret   = new bool[count];
        for (var i = 0; i < count; ++i)
            ret[i] = (bytes[i >> 3] >> (i & 7) & 1) != 0;
        return ret;
    }

    private ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || count > _data.Length - _pos)
            throw new InvalidDataException("The animation data ends too early.");
        _pos += count;
        return _data.AsSpan(_pos - count, count);
    }

    private int Length(long value)
        => value >= 0 && value <= _data.Length ? (int)value : throw new InvalidDataException("The animation data has an invalid length.");

    private static T At<T>(List<T> list, long index)
        => index >= 0 && index < list.Count ? list[(int)index] : throw new InvalidDataException("The animation data has an invalid index.");

    /// <summary> Writes objects that go into <paramref name="target"/>, using its types and strings. </summary>
    private sealed class Writer(HavokTagfile target)
    {
        private readonly MemoryStream             _out     = new();
        private readonly Dictionary<string, long> _strings = Index(target._strings);
        private          long                     _nextString = target._strings.Count;

        public byte[] ToArray()
            => _out.ToArray();

        /// <summary> An object that belongs to the target already. </summary>
        public void WriteExisting(HavokObject obj)
        {
            WriteInt(obj.Tag);
            WriteInt(obj.TypeIndex);
            WriteStruct(obj.Type, obj.Values, obj.Type, null);
        }

        /// <param name="obj"> The object to copy. </param>
        /// <param name="source"> The file it comes from. </param>
        /// <param name="animation"> The new index of the animation of a binding. </param>
        public void WriteObject(HavokObject obj, HavokTagfile source, long? animation)
        {
            var index = target._typeList.FindLastIndex(t => t.Name == obj.Type.Name);
            if (index < 0)
                throw new InvalidDataException($"The mod's file has no type {obj.Type.Name}.");

            var values = obj.Values.ToArray();
            for (var i = 0; i < values.Length; ++i)
                if (animation is { } a && obj.Type.Members[i].Name is "animation")
                    values[i] = a;
                else if ((obj.Type.Members[i].Type & Kind) is Reference && values[i] is not (null or 0L or long[] { Length: 0 }))
                    throw new InvalidDataException($"Animations with {obj.Type.Members[i].Name} can not be copied yet.");

            WriteInt(Object);
            WriteInt(index);
            WriteStruct(obj.Type, values, target._typeList[index], source);
        }

        private void WriteStruct(HavokType type, object?[] values, HavokType targetType, HavokTagfile? source)
        {
            var mapped = Map(type, values, targetType);
            WriteBits(mapped);
            for (var i = 0; i < mapped.Length; ++i)
                if (mapped[i] is { } value)
                    WriteValue(targetType.Members[i], value, source);
        }

        // The two files can come from different versions of Havok, whose types have other members.
        private static object?[] Map(HavokType type, object?[] values, HavokType targetType)
        {
            if (type == targetType)
                return values;

            var ret = new object?[targetType.Members.Length];
            for (var i = 0; i < values.Length; ++i)
            {
                if (values[i] is null)
                    continue;

                var index = System.Array.IndexOf(targetType.Members, type.Members[i]);
                if (index < 0)
                    throw new InvalidDataException($"The mod's file can not store {type.Name}.{type.Members[i].Name}.");
                ret[index] = values[i];
            }

            return ret;
        }

        private void WriteValue(Member member, object value, HavokTagfile? source)
        {
            if ((member.Type & Array) != 0)
                WriteInt(value switch
                {
                    byte[] b when (member.Type & Kind) is Raw => b.Length,
                    byte[] b                                   => b.Length / FloatBytes(member.Type & Kind),
                    Ints i                                     => i.Values.Length,
                    long[] r                                   => r.Length,
                    string[] s                                 => s.Length,
                    Structs s                                  => s.Count,
                    _                                          => throw new InvalidDataException("Unknown list."),
                });
            WriteContent(member, value, source);
        }

        private void WriteContent(Member member, object value, HavokTagfile? source)
        {
            switch (value)
            {
                case byte[] bytes: _out.Write(bytes); break;
                case long number: WriteInt(number); break;
                case string text: WriteString(text); break;
                case long[] references:
                    foreach (var reference in references)
                        WriteInt(reference);
                    break;
                case Ints ints:
                    if (target.Version >= 3)
                        WriteInt(ints.Size);
                    foreach (var number in ints.Values)
                        WriteInt(number);
                    break;
                case string[] strings:
                    foreach (var text in strings)
                        WriteString(text);
                    break;
                case object?[] values: WriteStruct((source ?? target).TypeOf(member), values, target.TypeOf(member), source); break;
                case Structs structs:
                    var type    = target.TypeOf(member);
                    var columns = Map((source ?? target).TypeOf(member), structs.Columns, type);
                    WriteBits(columns);
                    for (var i = 0; i < columns.Length; ++i)
                        if (columns[i] is { } column)
                            WriteContent(type.Members[i], column, source);
                    break;
                default: throw new InvalidDataException("Unknown value.");
            }
        }

        private void WriteInt(long value)
        {
            var rest = (ulong)Math.Abs(value);
            var b    = (byte)((rest & 0x3F) << 1 | (value < 0 ? 1u : 0u));
            for (rest >>= 6; rest != 0; rest >>= 7)
            {
                _out.WriteByte((byte)(b | 0x80));
                b = (byte)(rest & 0x7F);
            }

            _out.WriteByte(b);
        }

        private void WriteString(string text)
        {
            if (_strings.TryGetValue(text, out var index))
            {
                WriteInt(-index);
                return;
            }

            _strings[text] = _nextString++;
            var bytes = Encoding.Latin1.GetBytes(text);
            WriteInt(bytes.Length);
            _out.Write(bytes);
        }

        private void WriteBits(object?[] values)
        {
            var bytes = new byte[(values.Length + 7) / 8];
            for (var i = 0; i < values.Length; ++i)
                if (values[i] is not null)
                    bytes[i >> 3] |= (byte)(1 << (i & 7));
            _out.Write(bytes);
        }

        private static Dictionary<string, long> Index(List<string> strings)
        {
            var ret = new Dictionary<string, long>(StringComparer.Ordinal);
            // The first entry has no negative index, so it can not be referred to.
            for (var i = 1; i < strings.Count; ++i)
                ret.TryAdd(strings[i], i);
            return ret;
        }
    }
}
