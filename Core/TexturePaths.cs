namespace ModMender.Core;

/// <summary> Finds textures of the game that got a new name in Dawntrail, while old materials still ask for the previous one. </summary>
internal static class TexturePaths
{
    private static readonly (string Old, string New, bool Mask)[] Renamed =
    [
        ("_n.tex", "_norm.tex", false),
        ("_d.tex", "_base.tex", false),
        ("_m.tex", "_mask.tex", true),
    ];

    /// <param name="Path"> The path to use from now on. </param>
    /// <param name="Changed"> Whether the material asks for a name that is gone. </param>
    /// <param name="Problem"> Why the new texture can not be used. </param>
    public readonly record struct Result(string Path, bool Changed, string? Problem);

    /// <param name="mod"> The mod, whose own textures always count as present. </param>
    /// <param name="game"> Access to unmodified game files. </param>
    /// <param name="mtrl"> The material. </param>
    /// <param name="shader"> The shader the material has after the fix. </param>
    /// <param name="path"> The texture path in the material. </param>
    public static Result Resolve(ModFiles mod, IGameFiles game, MtrlDocument mtrl, string shader, string path)
    {
        path = IndexPlan.ResolveDx11(mod, mtrl, path);
        if (!path.Contains('/') || mod.Redirects.Any(r => IndexPlan.Same(r.GamePath, path)) || game.Exists(path))
            return new Result(path, false, null);

        foreach (var (old, now, mask) in Renamed)
        {
            if (!path.EndsWith(old, StringComparison.OrdinalIgnoreCase))
                continue;

            var candidate = path[..^old.Length] + now;
            if (!game.Exists(candidate))
                continue;

            // The channels of masks have a new meaning, which only the new shaders know.
            return mask && shader is "characterlegacy.shpk"
                ? new Result(path, false, $"The game replaced {path} with a mask for the new shaders. This material needs a mask of its own.")
                : new Result(candidate, true, null);
        }

        // Possibly part of another mod, so this is not reported.
        return new Result(path, false, null);
    }
}
