using System.Buffers.Binary;
using System.Text;

namespace ModMender.Core;

/// <summary> Reads the names of the animations in a .pap file. The animations themselves are not needed to find missing ones. </summary>
public static class AnimationPack
{
    private const int HeaderSize = 26;
    private const int EntrySize  = 40;
    private const int NameSize   = 32;

    /// <summary> The pack all jobs share. The game adds animations to it, and a mod that replaces it with an old copy hides them. </summary>
    public static bool IsShared(string gamePath)
        => gamePath.EndsWith("/resident/action.pap", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<string> ReadNames(Stream stream)
    {
        var header = new byte[HeaderSize];
        stream.ReadExactly(header);
        if (!header.AsSpan(0, 4).SequenceEqual("pap "u8))
            throw new InvalidDataException("This is not an animation file.");

        var count  = BinaryPrimitives.ReadInt16LittleEndian(header.AsSpan(8));
        var offset = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(14));
        if (count < 0 || offset < HeaderSize || offset + (long)count * EntrySize > stream.Length)
            throw new InvalidDataException("The animation list is damaged.");

        var entries = new byte[count * EntrySize];
        stream.Position = offset;
        stream.ReadExactly(entries);
        var names = new string[count];
        for (var i = 0; i < count; ++i)
        {
            var name = entries.AsSpan(i * EntrySize, NameSize);
            var end  = name.IndexOf((byte)0);
            names[i] = Encoding.Latin1.GetString(end < 0 ? name : name[..end]);
        }

        return names;
    }

    /// <summary> Animations of the game that an old copy lacks. Empty if most are missing, because then the author left them out on purpose. </summary>
    public static IReadOnlyList<string> FindMissing(IReadOnlyList<string> mod, IReadOnlyList<string> game)
    {
        var missing = game.Except(mod, StringComparer.Ordinal).ToArray();
        return missing.Length * 2 < game.Count ? missing : [];
    }
}
