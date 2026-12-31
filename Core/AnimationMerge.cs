using System.Buffers.Binary;

namespace ModMender.Core;

/// <summary> Adds animations of the game to a mod's older copy of the same pack. The animations of the mod are not touched. </summary>
public static class AnimationMerge
{
    /// <summary> An animation file, split into its sections. </summary>
    private sealed class Pack
    {
        public const int HeaderSize = 26;
        public const int EntrySize  = 40;
        public const int NameSize   = 32;
        public const int IndexAt    = 34;

        public readonly byte[]       Header;
        public readonly List<byte[]> Entries   = [];
        public readonly List<byte[]> Timelines = [];
        public readonly byte[]       HavokData;
        public readonly HavokTagfile Havok;
        public readonly long[]       Bindings;

        public Pack(byte[] data)
        {
            Names = AnimationPack.ReadNames(new MemoryStream(data));
            Header = data[..HeaderSize];
            var entries = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(14));
            var havok   = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(18));
            var footer  = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(22));
            if (entries != HeaderSize || havok != HeaderSize + Names.Count * EntrySize || footer < havok || footer > data.Length)
                throw new InvalidDataException("The sections of the animation file are not where they should be.");
            if (Names.Distinct(StringComparer.Ordinal).Count() != Names.Count)
                throw new InvalidDataException("The animation file uses a name twice.");

            for (var i = 0; i < Names.Count; ++i)
                Entries.Add(data.AsSpan(HeaderSize + i * EntrySize, EntrySize).ToArray());

            // One timeline for each animation, with up to three bytes between them.
            var pos = footer;
            for (var i = 0; i < Names.Count; ++i)
            {
                for (var skip = 0; i > 0 && skip < 3 && !StartsTimeline(pos); ++skip)
                    ++pos;
                if (!StartsTimeline(pos))
                    throw new InvalidDataException("The timelines of the animation file are damaged.");
                var size = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos + 4));
                if (size < 8 || size > data.Length - pos)
                    throw new InvalidDataException("The timelines of the animation file are damaged.");
                Timelines.Add(data.AsSpan(pos, size).ToArray());
                pos += size;
            }

            if (data.Length - pos > 3)
                throw new InvalidDataException("The animation file has unknown data at its end.");

            HavokData = data[havok..footer];
            Havok     = new HavokTagfile(HavokData);
            Bindings  = Havok.Container.Bindings;
            return;

            bool StartsTimeline(int at)
                => at + 8 <= data.Length && data.AsSpan(at, 4).SequenceEqual("TMLB"u8);
        }

        public IReadOnlyList<string> Names { get; }

        public HavokTagfile.HavokObject Binding(int entry)
        {
            var index = BinaryPrimitives.ReadInt16LittleEndian(Entries[entry].AsSpan(IndexAt));
            return index >= 0 && index < Bindings.Length
                ? Havok.Resolve(Bindings[index])
                : throw new InvalidDataException($"The animation {Names[entry]} has no data.");
        }

        public HavokTagfile.HavokObject Animation(int entry)
            => Havok.Resolve((long)(Binding(entry)["animation"] ?? 0L));
    }

    /// <returns> The new file and the names of the added animations. </returns>
    /// <exception cref="InvalidDataException"> The files can not be combined safely. </exception>
    public static (byte[] Data, IReadOnlyList<string> Added) AddMissing(byte[] modData, byte[] gameData)
    {
        var mod   = new Pack(modData);
        var game  = new Pack(gameData);
        var known = mod.Names.ToHashSet(StringComparer.Ordinal);
        var add   = Enumerable.Range(0, game.Names.Count).Where(i => !known.Contains(game.Names[i])).ToArray();
        if (add.Length is 0)
            return (modData, []);
        if (mod.Entries.Count + add.Length > short.MaxValue || mod.Bindings.Length + add.Length > short.MaxValue)
            throw new InvalidDataException("The animation file would have too many animations.");
        if (!mod.Header.AsSpan(10, 4).SequenceEqual(game.Header.AsSpan(10, 4)))
            throw new InvalidDataException("The animation file is for another kind of model.");

        var entries = mod.Entries.ToList();
        for (var i = 0; i < add.Length; ++i)
        {
            var entry = game.Entries[add[i]].ToArray();
            BinaryPrimitives.WriteInt16LittleEndian(entry.AsSpan(Pack.IndexAt), (short)(mod.Bindings.Length + i));
            entries.Add(entry);
        }

        var data = Write(mod.Header, entries, mod.Havok.Extend(game.Havok, add.Select(game.Binding).ToArray()),
            [.. mod.Timelines, .. add.Select(i => game.Timelines[i])]);
        Verify(data, mod, game, add);
        return (data, add.Select(i => game.Names[i]).ToArray());
    }

    private static byte[] Write(byte[] header, List<byte[]> entries, byte[] havok, List<byte[]> timelines)
    {
        using var stream = new MemoryStream();
        stream.Write(header);
        foreach (var entry in entries)
            stream.Write(entry);
        var havokStart = (int)stream.Position;
        stream.Write(havok);
        Align();
        var footer = (int)stream.Position;
        for (var i = 0; i < timelines.Count; ++i)
        {
            if (i > 0)
                Align();
            stream.Write(timelines[i]);
        }

        var data = stream.ToArray();
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(8), (short)entries.Count);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(18), havokStart);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(22), footer);
        return data;

        void Align()
        {
            while (stream.Position % 4 != 0)
                stream.WriteByte(0);
        }
    }

    /// <summary> Read the result again and compare each animation with where it came from. A bad file could crash the game. </summary>
    private static void Verify(byte[] data, Pack mod, Pack game, int[] added)
    {
        var result = new Pack(data);
        var ok = result.Entries.Count == mod.Entries.Count + added.Length
         && result.Bindings.Length == mod.Bindings.Length + added.Length
         && result.Havok.Objects.Count == mod.Havok.Objects.Count + 2 * added.Length
         && result.Bindings.AsSpan(0, mod.Bindings.Length).SequenceEqual(mod.Bindings)
         && result.Havok.Container.Animations.AsSpan(0, mod.Havok.Container.Animations.Length).SequenceEqual(mod.Havok.Container.Animations);
        for (var i = 0; ok && i < mod.Entries.Count; ++i)
            ok = result.Entries[i].AsSpan().SequenceEqual(mod.Entries[i]) && Same(i, mod, i);
        for (var i = 0; ok && i < added.Length; ++i)
            ok = result.Names[mod.Entries.Count + i] == game.Names[added[i]] && Same(mod.Entries.Count + i, game, added[i]);
        if (!ok)
            throw new InvalidDataException("The combined animation file did not pass the check.");
        return;

        bool Same(int index, Pack source, int sourceIndex)
            => result.Timelines[index].AsSpan().SequenceEqual(source.Timelines[sourceIndex])
             && HavokTagfile.ContentEquals(result.Havok, result.Binding(index), source.Havok, source.Binding(sourceIndex))
             && HavokTagfile.ContentEquals(result.Havok, result.Animation(index), source.Havok, source.Animation(sourceIndex));
    }
}
