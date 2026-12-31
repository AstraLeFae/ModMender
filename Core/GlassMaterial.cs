using System.Buffers.Binary;

namespace ModMender.Core;

/// <summary> Glass has no legacy shader, so old glass has to be moved to the new version of its shader. </summary>
internal static class GlassMaterial
{
    public const string Shader = "characterglass.shpk";

    // All glass of the game uses the same shader key, and this simple one has all common constants. TexTools uses it, too.
    private const string Reference = "chara/equipment/e5001/material/v0001/mt_c0101e5001_met_b.mtrl";

    // Flags that glass from before Dawntrail has, and which the new version should not have according to TexTools.
    private const uint ObsoleteFlags = 0x4 | 0x8;

    private const uint DyeTableFlag = 0x8;

    public static string? Problem(ModFiles mod, MtrlDocument mtrl, IGameFiles game)
    {
        if (!game.Exists(Reference))
            return "The game file that glass is modeled on does not exist.";

        // The game updated its own masks, but one that comes with the mod still has the old channels.
        if (mtrl.TextureOf(MtrlDocument.MaskSampler) is { } mask
         && TexturePaths.Resolve(mod, game, mtrl, Shader, mask).Path is var path
         && mod.Redirects.Any(r => IndexPlan.Same(r.GamePath, path)))
            return "Old glass with a mask texture of its own. The mask has to be converted as well, which is not supported yet.";

        return null;
    }

    /// <summary> Take over what decides how glass is drawn. Colors and textures of the mod are kept. </summary>
    public static void CopySettings(MtrlDocument mtrl, IGameFiles game)
    {
        var reference = MtrlDocument.Parse(game.Read(Reference) ?? throw new FileNotFoundException("The game file that glass is modeled on does not exist."));
        var dye       = mtrl.TableFlags & DyeTableFlag;
        mtrl.Keys           =  reference.Keys;
        mtrl.Constants      =  reference.Constants;
        mtrl.ShaderFlags    &= ~ObsoleteFlags;
        mtrl.AdditionalData =  reference.AdditionalData.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(mtrl.AdditionalData, reference.TableFlags & ~DyeTableFlag | dye);
    }
}
