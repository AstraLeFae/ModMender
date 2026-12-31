namespace ModMender.Core;

public enum IssueKind
{
    /// <summary> A gear or weapon material from before Dawntrail. </summary>
    LegacyMaterial,

    /// <summary> The table was converted already, but there is no index texture to select its rows. </summary>
    MissingIndex,

    /// <summary> The material asks for a texture of the game that has another name now. </summary>
    RenamedTexture,

    /// <summary> Old hair or skin materials. They need new textures too, so they are only reported. </summary>
    LegacyHuman,

    /// <summary> The file could not be read. </summary>
    Unreadable,
}

public sealed record Issue(IssueKind Kind, string File, string Detail, bool Fixable);

public sealed record ScanResult(string ModDirectory, IReadOnlyList<Issue> Issues)
{
    public bool Fixable
        => Issues.Any(i => i.Fixable);
}

/// <summary> Access to unmodified game files. </summary>
public interface IGameFiles
{
    bool Exists(string gamePath);

    byte[]? Read(string gamePath);
}

public static class ModScanner
{
    public static ScanResult Scan(string modDirectory, IGameFiles game)
    {
        var issues = new List<Issue>();
        try
        {
            var mod = new ModFiles(modDirectory);
            foreach (var file in Materials(mod))
            {
                MtrlDocument mtrl;
                try
                {
                    mtrl = MtrlDocument.Parse(File.ReadAllBytes(mod.FullPath(file)));
                }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                {
                    issues.Add(new Issue(IssueKind.Unreadable, file, "The mod refers to this file, but it does not exist.", false));
                    continue;
                }
                catch (Exception e)
                {
                    issues.Add(new Issue(IssueKind.Unreadable, file, e.Message, false));
                    continue;
                }

                if (Check(mod, file, mtrl, game) is { } issue)
                    issues.Add(issue);
            }
        }
        catch (Exception e)
        {
            issues.Add(new Issue(IssueKind.Unreadable, "meta.json", e.Message, false));
        }

        return new ScanResult(modDirectory, issues);
    }

    internal static IEnumerable<string> Materials(ModFiles mod)
        => mod.Redirects.Select(r => ModFiles.Normalize(r.RelativePath))
            .Where(p => p.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase);

    private static Issue? Check(ModFiles mod, string file, MtrlDocument mtrl, IGameFiles game)
    {
        switch (mtrl.Shader)
        {
            case "hair.shpk" or "skin.shpk" when mtrl.HasConstant(0x36080AD0) && mtrl.HasConstant(0x992869AB):
                return new Issue(IssueKind.LegacyHuman, file, $"Uses the old layout of {mtrl.Shader}. This needs new textures and is not supported yet.", false);
            case "character.shpk" when mtrl.HasLegacyTable:
            case "characterlegacy.shpk" when mtrl.HasLegacyTable:
                var problem = IndexPlan.Create(mod, mtrl, game).Problem;
                return new Issue(IssueKind.LegacyMaterial, file, problem ?? "Uses the color table layout from before Dawntrail.", problem is null);
            case "characterlegacy.shpk" when mtrl.HasTable && mtrl.TextureOf(MtrlDocument.IndexSampler) is null:
                problem = IndexPlan.Create(mod, mtrl, game).Problem;
                return new Issue(IssueKind.MissingIndex, file, problem ?? "Has no index texture to select its color table rows.", problem is null);
            case GlassMaterial.Shader when mtrl.HasLegacyTable:
                problem = GlassMaterial.Problem(mod, mtrl, game) ?? IndexPlan.Create(mod, mtrl, game).Problem;
                return new Issue(IssueKind.LegacyMaterial, file, problem ?? "Glass with the color table layout from before Dawntrail.", problem is null);
            default: return CheckTextures(mod, file, mtrl, game);
        }
    }

    // Hair and skin are left out, their textures changed too much to be swapped.
    private static Issue? CheckTextures(ModFiles mod, string file, MtrlDocument mtrl, IGameFiles game)
    {
        if (!mtrl.Shader.StartsWith("character", StringComparison.Ordinal))
            return null;

        var results = mtrl.Textures.Select(t => (t.Path, Result: TexturePaths.Resolve(mod, game, mtrl, mtrl.Shader, t.Path))).ToArray();
        if (results.FirstOrDefault(r => r.Result.Changed) is { Result.Changed: true } renamed)
            return new Issue(IssueKind.RenamedTexture, file, $"Uses {renamed.Path}, which is called {renamed.Result.Path} now.", true);

        return results.Select(r => r.Result.Problem).FirstOrDefault(p => p is not null) is { } problem
            ? new Issue(IssueKind.RenamedTexture, file, problem, false)
            : null;
    }
}

/// <summary> Where the index texture of a material comes from. </summary>
internal sealed record IndexPlan(string? IndexPath, IReadOnlyList<ModFiles.Redirect> Normals, string? Problem)
{
    public static IndexPlan Create(ModFiles mod, MtrlDocument mtrl, IGameFiles game)
    {
        if (mtrl.TextureOf(MtrlDocument.IndexSampler) is { } existing)
            return new IndexPlan(existing, [], null);

        if (mtrl.TextureOf(MtrlDocument.NormalSampler) is not { } normal)
            return new IndexPlan(null, [], "The material has no normal map, so its color rows are unknown.");

        normal = TexturePaths.Resolve(mod, game, mtrl, mtrl.Shader, normal).Path;
        var index = normal.EndsWith("_n.tex", StringComparison.OrdinalIgnoreCase)    ? normal[..^6] + "_id.tex"
            : normal.EndsWith("_norm.tex", StringComparison.OrdinalIgnoreCase) ? normal[..^9] + "_id.tex"
            : (normal.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) ? normal[..^4] : normal) + "_id.tex";

        var normals = mod.Redirects.Where(r => Same(r.GamePath, normal)).ToArray();
        if (normals.Length is 0)
            return game.Exists(index)
                ? new IndexPlan(index, [], null)
                : new IndexPlan(null, [], $"Neither the mod nor the game has an index texture for {normal}.");

        foreach (var file in normals)
            try
            {
                IndexTexture.ReadAlpha(File.ReadAllBytes(mod.FullPath(file.RelativePath)));
            }
            catch (Exception e)
            {
                return new IndexPlan(null, [], $"The normal map {file.RelativePath} can not be used: {e.Message}");
            }

        return new IndexPlan(index, normals, null);
    }

    /// <summary> Old materials could ask for a separate DirectX 11 texture, whose file name starts with two dashes. </summary>
    internal static string ResolveDx11(ModFiles mod, MtrlDocument mtrl, string path)
    {
        if (!mtrl.Textures.Any(t => t.Path == path && (t.Flags & 0x8000) != 0))
            return path;

        var slash = path.LastIndexOf('/') + 1;
        var dx11  = path[..slash] + "--" + path[slash..];
        return mod.Redirects.Any(r => Same(r.GamePath, dx11)) ? dx11 : path;
    }

    internal static bool Same(string a, string b)
        => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
