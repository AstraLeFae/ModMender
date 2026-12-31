using System.Security.Cryptography;
using System.Text.Json;

namespace ModMender.Core;

public sealed record BackupEntry(string File, string Hash, bool Created);

public sealed record BackupManifest(string ModDirectory, DateTime Time, List<BackupEntry> Entries);

public sealed record FixReport(int Materials, int IndexTextures, int Animations, string? Backup, IReadOnlyList<string> Skipped)
{
    public bool Changed
        => Backup is not null;
}

public sealed record RestoreReport(int Restored, IReadOnlyList<string> Skipped);

/// <summary> Converts the materials of a mod to Dawntrail, completes old animation packs, and can take that back. </summary>
public static class ModFixer
{
    private const string ManifestName = "manifest.json";

    private static readonly byte[] One  = BitConverter.GetBytes(1f);
    private static readonly byte[] Zero = BitConverter.GetBytes(0f);

    /// <param name="modDirectory"> The full path of the mod. </param>
    /// <param name="backupRoot"> A directory outside of the mod. Each mod keeps its backups in a directory of its own there. </param>
    /// <param name="game"> Access to unmodified game files. </param>
    /// <param name="withAnimations"> Whether to complete old animation packs, too. </param>
    public static FixReport Fix(string modDirectory, string backupRoot, IGameFiles game, bool withAnimations = true)
    {
        var mod     = new ModFiles(modDirectory);
        var skipped = new List<string>();
        var output  = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        int materials = 0, textures = 0, animations = 0;

        // Everything is prepared in memory first, so that an error leaves the mod as it is.
        foreach (var issue in ModScanner.Scan(modDirectory, game).Issues)
        {
            if (!issue.Fixable)
            {
                skipped.Add($"{issue.File}: {issue.Detail}");
                continue;
            }

            if (issue.Kind is IssueKind.OldAnimations)
            {
                if (!withAnimations)
                {
                    skipped.Add($"{issue.File}: Animations are only fixed one mod at a time.");
                    continue;
                }

                var gamePath = ModScanner.SharedPacks(mod, game).First(p => IndexPlan.Same(p.Key, issue.File)).Single();
                var original = game.Read(gamePath) ?? throw new FileNotFoundException($"The game has no {gamePath}.");
                var (data, added) = AnimationMerge.AddMissing(File.ReadAllBytes(mod.FullPath(issue.File)), original);
                output[issue.File] =  data;
                animations         += added.Count;
                continue;
            }

            var mtrl = MtrlDocument.Parse(File.ReadAllBytes(mod.FullPath(issue.File)));
            if (issue.Kind is IssueKind.RenamedTexture)
            {
                UpdateTextures(mod, mtrl, game);
                output[issue.File] = mtrl.Write();
                ++materials;
                continue;
            }

            var plan = IndexPlan.Create(mod, mtrl, game);
            foreach (var normal in plan.Normals)
                textures += AddIndexTexture(mod, normal, plan.IndexPath!, output);
            Upgrade(mod, mtrl, plan.IndexPath!, game);
            output[issue.File] = mtrl.Write();
            ++materials;
        }

        if (output.Count is 0)
            return new FixReport(0, 0, 0, null, skipped);

        foreach (var doc in mod.Documents.Where(d => d.Changed))
            output[Path.GetRelativePath(mod.Root, doc.Path)] = doc.Serialize();

        var backup = CreateBackup(mod, backupRoot, output);
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var (file, data) in output)
            {
                WriteAtomic(mod.FullPath(file), data);
                written.Add(file);
            }
        }
        catch
        {
            RestoreFiles(mod, backup, written);
            throw;
        }

        return new FixReport(materials, textures, animations, backup, skipped);
    }

    /// <summary> The backups of a mod, newest first. </summary>
    public static IReadOnlyList<string> Backups(string modDirectory, string backupRoot)
    {
        var dir = Path.Combine(backupRoot, Path.GetFileName(Path.TrimEndingDirectorySeparator(modDirectory)));
        return Directory.Exists(dir)
            ? Directory.EnumerateDirectories(dir).Where(d => File.Exists(Path.Combine(d, ManifestName)))
                .OrderDescending(StringComparer.Ordinal).ToArray()
            : [];
    }

    /// <summary> Undo the newest fix. Files that were changed after the fix are left alone. </summary>
    public static RestoreReport Restore(string modDirectory, string backupRoot)
    {
        var backup   = Backups(modDirectory, backupRoot).FirstOrDefault() ?? throw new InvalidOperationException("There is no backup of this mod.");
        var manifest = ReadManifest(backup);
        var skipped  = new List<string>();
        var restored = 0;
        var mod      = new ModFiles(modDirectory);

        // Check everything before the first change, a half restored mod would be broken.
        foreach (var entry in manifest.Entries)
        {
            var path = mod.FullPath(entry.File);
            if (!File.Exists(path) || Hash(File.ReadAllBytes(path)) != entry.Hash)
                if (!entry.File.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    skipped.Add(entry.File);
        }

        if (skipped.Count > 0)
            return new RestoreReport(0, skipped);

        foreach (var entry in manifest.Entries.OrderBy(e => e.Created))
        {
            var path = mod.FullPath(entry.File);
            if (entry.Created)
                File.Delete(path);
            else if (entry.File.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && Hash(File.ReadAllBytes(path)) != entry.Hash)
                // The user changed options since. Keep that, and only remove our redirections.
                RemoveRedirects(mod, path, manifest);
            else
                WriteAtomic(path, File.ReadAllBytes(Path.Combine(backup, "files", entry.File)));
            ++restored;
        }

        File.Move(Path.Combine(backup, ManifestName), Path.Combine(backup, "restored.json"), true);
        return new RestoreReport(restored, skipped);
    }

    private static void Upgrade(ModFiles mod, MtrlDocument mtrl, string indexPath, IGameFiles game)
    {
        var glass = mtrl.Shader is GlassMaterial.Shader;
        mtrl.UpgradeTable(glass);
        if (!glass)
            mtrl.Shader = "characterlegacy.shpk";

        UpdateTextures(mod, mtrl, game);

        if (mtrl.TextureOf(MtrlDocument.IndexSampler) is null)
        {
            mtrl.Samplers.Add(new MtrlDocument.Sampler(MtrlDocument.IndexSampler, 0x000F8000, checked((byte)mtrl.Textures.Count)));
            mtrl.Textures.Add(new MtrlDocument.Texture(indexPath, 0));
        }

        if (glass)
        {
            GlassMaterial.CopySettings(mtrl, game);
            return;
        }

        // The constants that updated game materials no longer have, and those they have instead.
        mtrl.Constants.RemoveAll(c => c.Id is 0x575ABFB2 or 0xB500BB24 or 0x36080AD0);
        Add(0xB7FA33E2, One);
        if (mtrl.TextureOf(MtrlDocument.SpecularSampler) is null)
            Add(0xB5545FBB, One);
        else
            Add(0x15B70E35, Zero);
        Add(0x641E0F22, One);
        Add(0xD26FF0AE, One);
        Add(0x39551220, Zero);
        return;

        void Add(uint id, byte[] value)
        {
            if (!mtrl.HasConstant(id))
                mtrl.Constants.Add(new MtrlDocument.Constant(id, value));
        }
    }

    // Old materials could also ask for a separate DirectX 11 texture, which is the only kind left.
    private static void UpdateTextures(ModFiles mod, MtrlDocument mtrl, IGameFiles game)
        => mtrl.Textures = mtrl.Textures.Select(t => new MtrlDocument.Texture(TexturePaths.Resolve(mod, game, mtrl, mtrl.Shader, t.Path).Path,
            (ushort)(t.Flags & ~0x8000))).ToList();

    private static int AddIndexTexture(ModFiles mod, ModFiles.Redirect normal, string indexPath, Dictionary<string, byte[]> output)
    {
        if (normal.Container.Any(f => IndexPlan.Same(f.Key, indexPath)))
            return 0;

        var source = ModFiles.Normalize(normal.RelativePath);
        var file   = Path.ChangeExtension(source, null) + "_modmender_id.tex";
        normal.Container[indexPath] = file;
        normal.Document.Changed     = true;
        return output.TryAdd(file, IndexTexture.FromNormal(File.ReadAllBytes(mod.FullPath(source)))) ? 1 : 0;
    }

    private static string CreateBackup(ModFiles mod, string backupRoot, Dictionary<string, byte[]> output)
    {
        var dir = Path.Combine(backupRoot, Path.GetFileName(mod.Root), DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(dir);
        var entries = new List<BackupEntry>();
        foreach (var (file, data) in output)
        {
            var source = mod.FullPath(file);
            var exists = File.Exists(source);
            if (exists)
            {
                var target = Path.Combine(dir, "files", file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target);
            }

            entries.Add(new BackupEntry(file, Hash(data), !exists));
        }

        var manifest = new BackupManifest(mod.Root, DateTime.UtcNow, entries);
        File.WriteAllText(Path.Combine(dir, ManifestName), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        return dir;
    }

    /// <summary> Used when writing failed half way: put back what was written so far. </summary>
    private static void RestoreFiles(ModFiles mod, string backup, HashSet<string> written)
    {
        foreach (var entry in ReadManifest(backup).Entries.Where(e => written.Contains(e.File)))
            if (entry.Created)
                File.Delete(mod.FullPath(entry.File));
            else
                File.Copy(Path.Combine(backup, "files", entry.File), mod.FullPath(entry.File), true);
        File.Move(Path.Combine(backup, ManifestName), Path.Combine(backup, "failed.json"), true);
    }

    private static void RemoveRedirects(ModFiles mod, string document, BackupManifest manifest)
    {
        var created = manifest.Entries.Where(e => e.Created).Select(e => e.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var doc     = mod.Documents.FirstOrDefault(d => IndexPlan.Same(d.Path, document));
        if (doc is null)
            return;

        foreach (var redirect in mod.Redirects.Where(r => r.Document == doc && created.Contains(ModFiles.Normalize(r.RelativePath))))
            redirect.Container.Remove(redirect.GamePath);
        WriteAtomic(document, doc.Serialize());
    }

    private static BackupManifest ReadManifest(string backup)
        => JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(Path.Combine(backup, ManifestName)))
         ?? throw new InvalidDataException("The backup manifest is empty.");

    private static void WriteAtomic(string path, byte[] data)
    {
        var temp = path + ".modmender.tmp";
        try
        {
            File.WriteAllBytes(temp, data);
            File.Move(temp, path, true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    private static string Hash(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data));
}
