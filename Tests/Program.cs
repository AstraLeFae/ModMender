using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using ModMender.Core;

// Usage: Tests <samples|edge|library|vanilla|cycle|packs> <work directory> <samples directory> <mod library> <game sqpack directory> [name part of mods to leave out]
// The samples and the library are only read. All changes happen in copies inside of the work directory.
var failures = 0;
var work     = Path.Combine(args[1], args[0]);
var game     = new Game(args[4]);
if (Directory.Exists(work))
    Directory.Delete(work, true);
Directory.CreateDirectory(work);

switch (args[0])
{
    case "samples": Samples(); break;
    case "edge":    Edge(); break;
    case "library": Library(); break;
    case "vanilla": Vanilla(); break;
    case "cycle":   Cycle(); break;
    case "packs":   Packs(); break;
    default:        throw new ArgumentException(args[0]);
}

Console.WriteLine($"[{args[0]}] {(failures is 0 ? "all passed" : $"{failures} FAILED")}");
return failures;

void Check(bool ok, string name)
{
    if (!ok)
        ++failures;
    Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {name}");
}

void Samples()
{
    var expected = new Dictionary<string, (int Fixable, int Textures)>
    {
        ["Galaxy Samurai Blade of Ascension"] = (2, 0),
        ["leather coat"]                      = (3, 3),
        ["[Hanzo] Beach Feet"]                = (1, 1),
        ["[178] Kurios"]                      = (0, 0),
    };
    foreach (var (name, want) in expected)
    {
        Console.WriteLine(name);
        var mod     = Path.Combine(work, "mods", name);
        var backups = Path.Combine(work, "backups");
        CopyDirectory(Path.Combine(args[2], name), mod);
        var before = Snapshot(mod);
        var scan   = ModScanner.Scan(mod, game);
        foreach (var issue in scan.Issues)
            Console.WriteLine($"       {issue.Kind} {issue.File}: {issue.Detail}");
        Check(scan.Issues.Count == want.Fixable && scan.Issues.All(i => i.Fixable), $"finds {want.Fixable} fixable materials");

        var report = ModFixer.Fix(mod, backups, game);
        Check(report.Materials == want.Fixable && report.IndexTextures == want.Textures, $"fixes {report.Materials} materials, adds {report.IndexTextures} textures");
        if (want.Fixable is 0)
        {
            Check(Same(before, Snapshot(mod)), "leaves the mod untouched");
            continue;
        }

        Check(ModScanner.Scan(mod, game).Issues.Count is 0, "nothing left to fix");
        Check(ModFixer.Fix(mod, backups, game).Materials is 0, "fixing twice changes nothing");
        var files = new ModFiles(mod);
        Check(files.Redirects.All(r => File.Exists(files.FullPath(r.RelativePath))), "all redirected files exist");
        CompareToGame(files);
        Check(ModFixer.Restore(mod, backups).Skipped.Count is 0 && Same(before, Snapshot(mod)), "restores every file byte for byte");
    }
}

// The updated game material of the same item shows which layout the game expects.
void CompareToGame(ModFiles files)
{
    foreach (var r in files.Redirects.Where(r => r.GamePath.EndsWith(".mtrl")))
    {
        if (game.Read(r.GamePath) is not { } data)
            continue;
        var ours    = MtrlDocument.Parse(File.ReadAllBytes(files.FullPath(r.RelativePath)));
        var theirs  = MtrlDocument.Parse(data);
        var missing = theirs.Constants.Where(c => ours.Constants.All(o => o.Id != c.Id)).Select(c => $"0x{c.Id:X8}").ToArray();
        var name    = Path.GetFileName(r.GamePath);
        Check(ours.Shader == theirs.Shader && ours.TableFlags == theirs.TableFlags && ours.DataSet.Length == theirs.DataSet.Length, $"{name}: shader and table layout equal the game's");
        var index = ours.TextureOf(MtrlDocument.IndexSampler)!;
        Check(files.Redirects.Any(f => f.GamePath == index) || game.Exists(index), $"{name}: index texture exists");
        if (missing.Length > 0)
            Console.WriteLine($"       note: constants only the game sets: {string.Join(", ", missing)}");
        var dyes = Enumerable.Range(0, 32).Count(i => !ours.DataSet.AsSpan(2048 + 4 * i, 4).SequenceEqual(theirs.DataSet.AsSpan(2048 + 4 * i, 4)));
        Console.WriteLine($"       note: {dyes} dye rows differ from the game");
    }
}

void Edge()
{
    // Index values
    Check(IndexTexture.Convert(0) == (0, 255) && IndexTexture.Convert(17) == (0, 0) && IndexTexture.Convert(255) == (7, 0) && IndexTexture.Convert(238) == (7, 255), "row values map to pair and blend");
    Check(Enumerable.Range(0, 16).All(i => IndexTexture.Convert((byte)(17 * i)) == (i / 2, (byte)(i % 2 == 0 ? 255 : 0))), "all 16 rows are exact");

    // BC7 normal maps
    var pixels = new byte[4 * 64 * 64];
    for (var i = 0; i < 64 * 64; ++i)
        (pixels[4 * i], pixels[4 * i + 1], pixels[4 * i + 2], pixels[4 * i + 3]) = (128, 128, 255, (byte)(i / 256 * 17));
    var encoder = new BcEncoder(CompressionFormat.Bc7) { OutputOptions = { GenerateMipMaps = false, Quality = CompressionQuality.Balanced } };
    var bc7     = Texture(0x6432, 64, 64, encoder.EncodeToRawBytes(pixels, 64, 64, BCnEncoder.Encoder.PixelFormat.Rgba32)[0]);
    var alpha   = IndexTexture.ReadAlpha(bc7).Alpha;
    Check(Enumerable.Range(0, 64 * 64).Max(i => Math.Abs(alpha[i] - pixels[4 * i + 3])) <= 2, "BC7 alpha is read");
    var index = IndexTexture.FromNormal(bc7);
    Check(index[80 + 4 * (64 * 63) + 2] == 7 * 17, "BC7 index has the right row pair");
    // BC1: one opaque block, and one whose last pixel is transparent
    var bc1 = IndexTexture.ReadAlpha(Texture(0x3420, 8, 4, [2, 0, 1, 0, 255, 255, 255, 255, 1, 0, 2, 0, 0, 0, 0, 0xC0])).Alpha;
    Check(bc1.Count(a => a is 0) is 1 && bc1[31] is 0, "BC1 alpha is read");
    Check(Throws<NotSupportedException>(() => IndexTexture.ReadAlpha(Texture(0x6230, 64, 64, new byte[4096]))), "BC5 normal is refused");

    // Options, DirectX 11 paths and unfixable materials
    var mod     = Path.Combine(work, "mods", "Synthetic [ü] мод");
    var backups = Path.Combine(work, "backups");
    var source  = Path.Combine(args[2], "[Hanzo] Beach Feet", @"Enable\Enable\chara\equipment\e6072\material\v0001\mt_c0201e6072_sho_a.mtrl");
    Directory.CreateDirectory(mod);
    byte[] Material(Action<MtrlDocument> edit)
    {
        var m = MtrlDocument.Parse(File.ReadAllBytes(source));
        edit(m);
        return m.Write();
    }

    void Paths(MtrlDocument m, string normal, ushort flags = 0)
        => m.Textures[0] = new MtrlDocument.Texture(normal, flags);

    var raw = Texture(0x1450, 4, 4, Enumerable.Repeat(new byte[] { 0, 0, 0, 34 }, 16).SelectMany(b => b).ToArray());
    File.WriteAllBytes(Path.Combine(mod, "a.mtrl"), Material(m => Paths(m, "chara/test/x_n.tex", 0x8000)));
    File.WriteAllBytes(Path.Combine(mod, "bad.mtrl"), Material(m => Paths(m, "chara/test/none_n.tex")));
    File.WriteAllBytes(Path.Combine(mod, "broken.mtrl"), File.ReadAllBytes(source)[..200]);
    File.WriteAllBytes(Path.Combine(mod, "n1.tex"), raw);
    File.WriteAllBytes(Path.Combine(mod, "n2.tex"), raw);
    const string json = """
        {
        	"FileVersion": 4,
        	"Name": "Тест 'x' <3",
        	"DefaultData": { "Files": { "chara/test/a.mtrl": "a.mtrl", "chara/test/bad.mtrl": "bad.mtrl", "chara/test/broken.mtrl": "broken.mtrl", "chara/test/gone.mtrl": "gone.mtrl" } },
        	"Groups": [ { "Type": "Single", "Options": [
        		{ "Name": "1", "Files": { "chara/test/--x_n.tex": "n1.tex" } },
        		{ "Name": "2", "Files": { "chara/test/--x_n.tex": "n2.tex" } } ] } ]
        }
        """;
    File.WriteAllText(Path.Combine(mod, "meta.json"), json, new UTF8Encoding(true));
    var before = Snapshot(mod);
    var scan   = ModScanner.Scan(mod, game);
    foreach (var issue in scan.Issues)
        Console.WriteLine($"       {issue.Kind} {issue.File}: {issue.Detail}");
    Check(scan.Issues.Count is 4 && scan.Issues.Count(i => i.Fixable) is 1, "reports broken, missing and unfixable files");
    var report = ModFixer.Fix(mod, backups, game);
    Check(report is { Materials: 1, IndexTextures: 2, Skipped.Count: 3 }, "each option gets its own index texture");
    var fixedMtrl = MtrlDocument.Parse(File.ReadAllBytes(Path.Combine(mod, "a.mtrl")));
    Check(fixedMtrl.TextureOf(MtrlDocument.NormalSampler) == "chara/test/--x_n.tex" && fixedMtrl.TextureOf(MtrlDocument.IndexSampler) == "chara/test/--x_id.tex" && fixedMtrl.Textures.All(t => t.Flags is 0), "DirectX 11 path is resolved");
    var meta = File.ReadAllBytes(Path.Combine(mod, "meta.json"));
    Check(meta[0] is 0xEF && Encoding.UTF8.GetString(meta).Contains("Тест 'x' <3"), "meta.json keeps its encoding and text");

    // Restoring after the user edited something
    var edited = JsonNode.Parse(meta.AsSpan(3))!;
    edited["Name"] = "Renamed";
    File.WriteAllText(Path.Combine(mod, "meta.json"), edited.ToJsonString());
    Check(ModFixer.Restore(mod, backups).Skipped.Count is 0, "restores after a meta edit");
    var after = File.ReadAllText(Path.Combine(mod, "meta.json"));
    Check(after.Contains("Renamed") && !after.Contains("_id.tex") && Directory.GetFiles(mod, "*_modmender_id.tex").Length is 0, "keeps the edit, removes our entries");
    Check(Snapshot(mod).Where(f => f.Key != "meta.json").All(f => before[f.Key].AsSpan().SequenceEqual(f.Value)), "other files equal the original");
    Check(Throws<InvalidOperationException>(() => ModFixer.Restore(mod, backups)), "a backup is used only once");

    ModFixer.Fix(mod, backups, game);
    File.AppendAllText(Path.Combine(mod, "a.mtrl"), "x");
    var now = Snapshot(mod);
    Check(ModFixer.Restore(mod, backups).Skipped.Count is 1 && Same(now, Snapshot(mod)), "does not overwrite a material that changed since");

    // A locked file must not leave a half fixed mod
    var locked = Path.Combine(work, "mods", "locked");
    CopyDirectory(Path.Combine(args[2], "leather coat"), locked);
    before = Snapshot(locked);
    using (new FileStream(Path.Combine(locked, "meta.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        Check(Throws<Exception>(() => ModFixer.Fix(locked, backups, game)), "a locked file is an error");
    Check(Same(before, Snapshot(locked)) && Directory.GetFiles(locked, "*.tmp", SearchOption.AllDirectories).Length is 0, "and everything is rolled back");

    // Paths must not leave the mod
    var evil = Path.Combine(work, "mods", "evil");
    Directory.CreateDirectory(evil);
    File.WriteAllText(Path.Combine(evil, "meta.json"), """{"FileVersion":4,"DefaultData":{"Files":{"chara/a.mtrl":"..\\leather coat\\x.mtrl"}}}""");
    Check(ModScanner.Scan(evil, game).Issues is [{ Fixable: false, Kind: IssueKind.Unreadable }], "paths outside of the mod are refused");

    // Shared animation packs, built from the list of the current game file.
    const string pack = "chara/human/c0101/animation/a0001/bt_common/resident/action.pap";
    var original = game.Read(pack)!;
    var names    = AnimationPack.ReadNames(new MemoryStream(original));
    Check(names.Count > 100 && names.Distinct().Count() == names.Count && names.All(n => n.Length > 0), $"the game's shared pack has {names.Count} named animations");
    Check(ScanPack("same", original) is [], "a current pack is not reported");
    Check(ScanPack("old", Shorten(original, names.Count - 5)) is [{ Kind: IssueKind.OldAnimations } old] && old.Detail.Contains("lacks 5 "), "a pack without 5 animations is reported");
    Check(ScanPack("own", Shorten(original, 3)) is [], "a pack that was reduced on purpose is not reported");
    Check(ScanPack("cut", original[..40]) is [{ Kind: IssueKind.Unreadable }], "a damaged pack is reported as unreadable");

    IReadOnlyList<Issue> ScanPack(string name, byte[] data)
    {
        var dir = Path.Combine(work, "pack_" + name);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "action.pap"), data);
        File.WriteAllText(Path.Combine(dir, "meta.json"), """{"FileVersion":4,"DefaultData":{"Files":{"chara/human/chara/human/c0101/resident/action.pap":"action.pap","PACK":"action.pap"}}}""".Replace("PACK", pack));
        return ModScanner.Scan(dir, game).Issues;
    }

    static byte[] Shorten(byte[] data, int count)
    {
        var ret = data.ToArray();
        BinaryPrimitives.WriteInt16LittleEndian(ret.AsSpan(8), (short)count);
        return ret;
    }
}

// Fix and restore a copy of every outdated mod of the library. Very large mods are left out to save time.
void Cycle()
{
    foreach (var source in Mods().Where(m => ModScanner.Scan(m, game).Fixable))
    {
        var name = Path.GetFileName(source);
        var size = new DirectoryInfo(source).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) >> 20;
        if (size > 700)
        {
            Console.WriteLine($"  skipped {name}: {size} MB");
            continue;
        }

        var mod = Path.Combine(work, "mods", name);
        CopyDirectory(source, mod);
        var before  = Snapshot(mod);
        var fixable = ModScanner.Scan(mod, game).Issues.Count(i => i.Fixable);
        var packs   = ModScanner.Scan(mod, game).Issues.Count(i => i.Fixable && i.Kind is IssueKind.OldAnimations);
        var report  = ModFixer.Fix(mod, Path.Combine(work, "backups"), game, true);
        var files   = new ModFiles(mod);
        var index   = files.Redirects.Where(r => r.GamePath.EndsWith("_id.tex")).All(r => File.Exists(files.FullPath(r.RelativePath)));
        Check(report.Materials + packs == fixable && index && !ModScanner.Scan(mod, game).Fixable, $"{name} ({size} MB): fixed {report.Materials} materials, added {report.IndexTextures} textures and {report.Animations} animations in {packs} packs");
        Check(ModFixer.Restore(mod, Path.Combine(work, "backups")).Skipped.Count is 0 && Same(before, Snapshot(mod)), $"{name}: restored byte for byte");
    }
}

// Complete a copy of each old animation pack and leave it in the work directory, for a comparison with other tools.
void Packs()
{
    var number = 0;
    foreach (var source in Mods())
    {
        ModFiles mod;
        try { mod = new ModFiles(source); }
        catch (Exception) { continue; }

        foreach (var pack in ModScanner.SharedPacks(mod, game))
        {
            var name = $"{Path.GetFileName(source)}: {pack.Key}";
            if (game.Read(pack.First()) is not { } original || !File.Exists(mod.FullPath(pack.Key)))
                continue;

            var data    = File.ReadAllBytes(mod.FullPath(pack.Key));
            var before  = AnimationPack.ReadNames(new MemoryStream(data));
            var missing = AnimationPack.ReadNames(new MemoryStream(original)).Except(before).ToArray();
            var (result, added) = AnimationMerge.AddMissing(data, original);
            var after = AnimationPack.ReadNames(new MemoryStream(result));
            Check(added.SequenceEqual(missing) && after.SequenceEqual(before.Concat(missing)), $"{name}: {before.Count} + {added.Count}");
            Check(ReferenceEquals(AnimationMerge.AddMissing(result, original).Data, result), "       completing it again changes nothing");
            File.WriteAllBytes(Path.Combine(work, $"{number}.old.pap"), data);
            File.WriteAllBytes(Path.Combine(work, $"{number++}.new.pap"), result);

            // Damage anywhere must end in a clean error or in a file that passed the check, never in a crash.
            var random = new Random(number);
            var refused = 0;
            for (var i = 0; i < 12; ++i)
            {
                var broken = i % 3 is 0 ? data[..random.Next(data.Length)] : data.ToArray();
                for (var k = 0; i % 3 is not 0 && k < 4; ++k)
                    broken[random.Next(broken.Length)] ^= (byte)random.Next(1, 256);
                try { AnimationMerge.AddMissing(broken, original); }
                catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { ++refused; }
            }

            Console.WriteLine($"         {refused} of 12 damaged copies refused");
        }
    }
}

// Turn current materials of the game into old ones. After a fix they have to match the game again.
void Vanilla()
{
    string[] glass = ["e0133/material/v0001/mt_c0101e0133_met_b", "e0265/material/v0001/mt_c0101e0265_met_b", "e0493/material/v0001/mt_c0101e0493_met_b", "e5001/material/v0001/mt_c0101e5001_met_b"];
    foreach (var name in glass)
    {
        var current = MtrlDocument.Parse(game.Read($"chara/equipment/{name}.mtrl")!);
        var old     = MtrlDocument.Parse(current.Write());
        var hasDye  = (current.TableFlags & 8) != 0;
        MakeOld(old, hasDye);
        old.Keys.Clear();
        old.Constants.Clear();
        old.ShaderFlags |= 0xC;
        var (scan, result, _, restored) = Run(name[^8..] + name[..5], old, null);
        Check(scan is [{ Kind: IssueKind.LegacyMaterial, Fixable: true }] && restored, $"{name[..5]}: old glass is found, fixed and restored");
        Check(result.Shader == current.Shader && result.Keys.SequenceEqual(current.Keys) && result.AdditionalData.AsSpan().SequenceEqual(current.AdditionalData),
            $"{name[..5]}: shader, keys and table layout equal the game's");
        Check((result.ShaderFlags & 0xC) is 0 && result.Constants.Count > 0 && result.DataSet.Length == current.DataSet.Length, $"{name[..5]}: flags are cleared, constants exist, the table has the right size");
        Check(result.Textures.SequenceEqual(current.Textures) && result.TextureOf(MtrlDocument.IndexSampler) == current.TextureOf(MtrlDocument.IndexSampler),
            $"{name[..5]}: textures equal the game's");
        Check(Value(result, 3, 0) == 1.5f && Value(result, 3, 8) == 0.25f && Value(result, 3, 25) == 0.5f && Math.Abs(Value(result, 3, 4) - 0.81f) < 0.001f,
            $"{name[..5]}: colors are kept, specular is the one of glass");
        if (hasDye)
            Check(BinaryPrimitives.ReadUInt32LittleEndian(result.DataSet.AsSpan(MtrlDocument.TableSize + 12)) == (1007u << 16 | 0x5), $"{name[..5]}: dye uses the new templates");
    }

    var own = MtrlDocument.Parse(game.Read($"chara/equipment/{glass[0]}.mtrl")!);
    MakeOld(own, false);
    own.Textures[1] = new MtrlDocument.Texture("chara/test/own_m.tex", 0);
    Check(Run("own mask", own, "chara/test/own_m.tex").Scan is [{ Fixable: false }], "old glass with its own mask is only reported");

    // An item whose textures were renamed, first with the new shader and then with the old one.
    const string item = "chara/equipment/e0133/material/v0001/mt_c0101e0133_met_a.mtrl";
    var modern  = MtrlDocument.Parse(game.Read(item)!);
    var renamed = MtrlDocument.Parse(modern.Write());
    Check(modern.Shader is "character.shpk" && modern.Textures.Any(t => t.Path.EndsWith("_norm.tex")), "the sample item uses new names");
    OldNames(renamed, 0x8000);
    var run = Run("renamed", renamed, null);
    Check(run.Scan is [{ Kind: IssueKind.RenamedTexture, Fixable: true }] && run.Restored && run.Result.Write().AsSpan().SequenceEqual(modern.Write()), "renamed textures: the fixed material equals the game's");

    var legacy = MtrlDocument.Parse(modern.Write());
    MakeOld(legacy, false);
    OldNames(legacy, 0);
    run = Run("legacy", legacy, null);
    Check(run.Scan is [{ Kind: IssueKind.LegacyMaterial, Fixable: true }] && run.Result.TextureOf(MtrlDocument.NormalSampler) == modern.TextureOf(MtrlDocument.NormalSampler)
     && run.Result.TextureOf(MtrlDocument.IndexSampler) == modern.TextureOf(MtrlDocument.IndexSampler), "old material: normal and index use the new names");
    Check(run.Result.TextureOf(MtrlDocument.MaskSampler)!.EndsWith("_m.tex") && run.After is [{ Kind: IssueKind.RenamedTexture, Fixable: false }], "old material: a mask for the new shaders is reported, not used");

    // Nothing of the game itself may be reported, no matter which shader it uses.
    int checkedCount = 0, reported = 0;
    for (var e = 1; e < 900; e += 4)
        foreach (var slot in new[] { "met", "top", "glv", "dwn", "sho" })
        {
            if (game.Read($"chara/equipment/e{e:D4}/material/v0001/mt_c0101e{e:D4}_{slot}_a.mtrl") is not { } data)
                continue;
            ++checkedCount;
            var dir = Path.Combine(work, "current");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "a.mtrl"), data);
            File.WriteAllText(Path.Combine(dir, "meta.json"), """{"FileVersion":4,"DefaultData":{"Files":{"chara/a.mtrl":"a.mtrl"}}}""");
            foreach (var issue in ModScanner.Scan(dir, game).Issues)
            {
                ++reported;
                Console.WriteLine($"       e{e:D4} {slot}: {issue.Detail}");
            }
        }
    Check(checkedCount > 300 && reported is 0, $"{checkedCount} unmodified materials of the game, {reported} reported");
    return;

    void MakeOld(MtrlDocument m, bool dye)
    {
        m.DataSet = new byte[MtrlDocument.LegacyTableSize + (dye ? MtrlDocument.LegacyDyeSize : 0)];
        for (var row = 0; row < 16; ++row)
            foreach (var (at, value) in new[] { (0, 1.5f), (3, 0.7f), (4, 0.3f), (7, 11f), (8, 0.25f), (11, 0.5f), (12, 16f), (15, 16f) })
                BinaryPrimitives.WriteHalfLittleEndian(m.DataSet.AsSpan(row * 32 + at * 2), (System.Half)value);
        for (var row = 0; dye && row < 16; ++row)
            BinaryPrimitives.WriteUInt16LittleEndian(m.DataSet.AsSpan(MtrlDocument.LegacyTableSize + row * 2), 7 << 5 | 0x5);
        m.AdditionalData = [(byte)(dye ? 0xC : 0x4), 0, 0, 0];
        var index = m.Samplers.First(s => s.Id == MtrlDocument.IndexSampler);
        Check(index.Texture == m.Textures.Count - 1, "       the index texture is the last one");
        m.Samplers.Remove(index);
        m.Textures.RemoveAt(index.Texture);
    }

    static void OldNames(MtrlDocument m, ushort flags)
        => m.Textures = m.Textures.Select(t => new MtrlDocument.Texture(t.Path.Replace("_norm.tex", "_n.tex").Replace("_mask.tex", "_m.tex").Replace("_base.tex", "_d.tex"), flags)).ToList();

    static float Value(MtrlDocument m, int row, int at)
        => (float)BinaryPrimitives.ReadHalfLittleEndian(m.DataSet.AsSpan(row * 64 + at * 2));

    (IReadOnlyList<Issue> Scan, MtrlDocument Result, IReadOnlyList<Issue> After, bool Restored) Run(string name, MtrlDocument m, string? texture)
    {
        var dir     = Path.Combine(work, "mods", name.Replace('/', '_'));
        var backups = Path.Combine(work, "backups");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "a.mtrl"), m.Write());
        var extra = texture is null ? string.Empty : $",\"{texture}\":\"t.tex\"";
        File.WriteAllBytes(Path.Combine(dir, "t.tex"), Texture(0x1450, 4, 4, new byte[64]));
        File.WriteAllText(Path.Combine(dir, "meta.json"), """{"FileVersion":4,"DefaultData":{"Files":{"chara/a.mtrl":"a.mtrl"EXTRA}}}""".Replace("EXTRA", extra));
        var before = Snapshot(dir);
        var scan   = ModScanner.Scan(dir, game).Issues;
        var fix    = ModFixer.Fix(dir, backups, game);
        var result = MtrlDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "a.mtrl")));
        var after  = ModScanner.Scan(dir, game).Issues;
        var ok     = fix.Changed && ModFixer.Restore(dir, backups).Skipped.Count is 0 && Same(before, Snapshot(dir));
        return (scan, result, after, ok);
    }
}

string[] Mods()
    => Directory.GetDirectories(args[3]).Where(m => args.Length < 6 || !Path.GetFileName(m).Contains(args[5], StringComparison.OrdinalIgnoreCase)).ToArray();

void Library()
{
    var mods    = Mods();
    var results = new ScanResult[mods.Length];
    int materials = 0, different = 0, unreadable = 0;
    var watch = System.Diagnostics.Stopwatch.StartNew();
    Parallel.For(0, mods.Length, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i => results[i] = ModScanner.Scan(mods[i], game));
    Console.WriteLine($"  scanned {mods.Length} mods in {watch.ElapsedMilliseconds} ms");
    foreach (var r in results.Where(r => r.Issues.Count > 0))
    {
        Console.WriteLine($"  {Path.GetFileName(r.ModDirectory)}");
        foreach (var g in r.Issues.GroupBy(i => (i.Kind, i.Fixable, i.Detail)))
            Console.WriteLine($"       {g.Count()}x {g.Key.Kind} fixable={g.Key.Fixable} {g.Key.Detail} e.g. {g.First().File}");
    }

    Parallel.ForEach(mods.SelectMany(m => Directory.EnumerateFiles(m, "*.mtrl", SearchOption.AllDirectories)), new ParallelOptions { MaxDegreeOfParallelism = 4 }, f =>
    {
        try
        {
            var a = MtrlDocument.Parse(File.ReadAllBytes(f));
            var b = MtrlDocument.Parse(a.Write());
            Interlocked.Increment(ref materials);
            if (Describe(a) != Describe(b))
                Interlocked.Increment(ref different);
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref unreadable);
            Console.WriteLine($"       unreadable {f}: {e.Message}");
        }
    });
    Check(different is 0, $"{materials} materials survive reading and writing, {unreadable} unreadable");
}

static string Describe(MtrlDocument m)
    => string.Join('|', m.Version, m.Shader, m.ShaderFlags, string.Join(',', m.Textures), string.Join(',', m.UvSets), string.Join(',', m.ColorSets), Convert.ToHexString(m.AdditionalData),
        Convert.ToHexString(m.DataSet), string.Join(',', m.Keys), string.Join(',', m.Constants.Select(c => $"{c.Id}={Convert.ToHexString(c.Value)}")), string.Join(',', m.Samplers));

static byte[] Texture(uint format, ushort width, ushort height, byte[] data)
{
    var ret = new byte[80 + data.Length];
    BinaryPrimitives.WriteUInt32LittleEndian(ret.AsSpan(4), format);
    BinaryPrimitives.WriteUInt16LittleEndian(ret.AsSpan(8), width);
    BinaryPrimitives.WriteUInt16LittleEndian(ret.AsSpan(10), height);
    BinaryPrimitives.WriteUInt32LittleEndian(ret.AsSpan(28), 80);
    data.CopyTo(ret, 80);
    return ret;
}

static bool Throws<T>(Action action) where T : Exception
{
    try { action(); return false; }
    catch (T) { return true; }
}

static void CopyDirectory(string from, string to)
{
    foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
    {
        var target = Path.Combine(to, Path.GetRelativePath(from, file));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(file, target);
    }
}

static Dictionary<string, byte[]> Snapshot(string dir)
    => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(dir, f), f => System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)));

static bool Same(Dictionary<string, byte[]> a, Dictionary<string, byte[]> b)
    => a.Count == b.Count && a.All(f => b.TryGetValue(f.Key, out var v) && v.AsSpan().SequenceEqual(f.Value));

internal sealed class Game(string sqpack) : IGameFiles
{
    private readonly Lumina.GameData _data = new(sqpack);

    public bool Exists(string gamePath)
        => _data.FileExists(gamePath);

    public byte[]? Read(string gamePath)
        => _data.FileExists(gamePath) ? _data.GetFile(gamePath)?.Data : null;
}
