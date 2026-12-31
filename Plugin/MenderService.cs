using System.Collections.Concurrent;
using Dalamud.Plugin.Services;
using ModMender.Core;

namespace ModMender.Plugin;

/// <summary> Runs scans and fixes in the background, one at a time, and keeps the results for the UI. </summary>
public sealed class MenderService(IDataManager data, IFramework framework, IPluginLog log, string backupRoot) : IGameFiles, IDisposable
{
    public sealed record Entry(string Directory, string Name, ScanResult Scan, bool HasBackup);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource             _cancel  = new();
    private          int                                 _busy;

    public PenumbraIpc? Penumbra { get; set; }
    public string       Status   { get; private set; } = "Not scanned yet.";
    public int          Done     { get; private set; }
    public int          Total    { get; private set; }

    /// <summary> Mods with a problem or a backup, sorted by name. Replaced as a whole after each change. </summary>
    public IReadOnlyList<Entry> Listed { get; private set; } = [];

    public bool Busy
        => Volatile.Read(ref _busy) != 0;

    public Entry? Find(string directory)
        => _entries.GetValueOrDefault(directory);

    public bool Exists(string gamePath)
        => data.FileExists(gamePath);

    public byte[]? Read(string gamePath)
        => data.FileExists(gamePath) ? data.GetFile(gamePath)?.Data : null;

    public void Dispose()
        => _cancel.Cancel();

    public void ScanAll()
        => Run("scan the mods", (root, mods) =>
        {
            _entries.Clear();
            Total = mods.Count;
            Done  = 0;
            Parallel.ForEach(mods, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = _cancel.Token }, mod =>
            {
                Scan(root, mod.Key, mod.Value);
                lock (_entries)
                    ++Done;
            });
            var issues = _entries.Values.Count(e => e.Scan.Issues.Count > 0);
            return $"Scanned {mods.Count} mods, {issues} have old or broken files.";
        });

    public void Fix(string directory)
        => Fix([directory], true);

    /// <summary> Fix the materials of many mods. A bad animation file affects every action, so those are only fixed one mod at a time. </summary>
    public void FixMaterials(string[] directories)
        => Fix(directories, false);

    private void Fix(string[] directories, bool withAnimations)
        => Run("fix the mod", (root, mods) =>
        {
            int materials = 0, animations = 0, failed = 0;
            Total = directories.Length;
            Done  = 0;
            foreach (var directory in directories)
            {
                _cancel.Token.ThrowIfCancellationRequested();
                try
                {
                    var report = ModFixer.Fix(Path.Combine(root, directory), backupRoot, this, withAnimations);
                    materials  += report.Materials;
                    animations += report.Animations;
                    log.Information($"Fixed {report.Materials} materials in {directory}, added {report.IndexTextures} index textures and {report.Animations} animations, skipped {report.Skipped.Count}.");
                    if (report.Changed)
                        Reload(directory);
                }
                catch (Exception e)
                {
                    ++failed;
                    log.Error(e, $"Could not fix {directory}.");
                }

                Scan(root, directory, mods.GetValueOrDefault(directory, directory));
                ++Done;
            }

            return $"Fixed {materials} materials"
              + (animations > 0 ? $" and added {animations} animations" : string.Empty) + $" in {directories.Length - failed} mods."
              + (failed > 0 ? $" {failed} mods failed and were left unchanged, see /xllog." : string.Empty);
        });

    public void Restore(string directory)
        => Run("restore the mod", (root, mods) =>
        {
            var report = ModFixer.Restore(Path.Combine(root, directory), backupRoot);
            if (report.Skipped.Count is 0)
                Reload(directory);
            Scan(root, directory, mods.GetValueOrDefault(directory, directory));
            return report.Skipped.Count is 0
                ? $"Restored {directory}."
                : $"{directory} was changed after the fix, so nothing was restored. The backup is still there.";
        });

    private void Scan(string root, string directory, string name)
    {
        var path = Path.Combine(root, directory);
        _entries[directory] = new Entry(directory, name, ModScanner.Scan(path, this), ModFixer.Backups(path, backupRoot).Count > 0);
    }

    private void Reload(string directory)
        => framework.RunOnFrameworkThread(() =>
        {
            if (Penumbra?.Reload(directory) is not true)
                log.Warning($"Penumbra could not reload {directory}.");
        }).Wait(_cancel.Token);

    private void Run(string what, Func<string, Dictionary<string, string>, string> action)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return;

        var root = Penumbra?.ModDirectory;
        if (root is null)
        {
            Status = "Penumbra is not available.";
            Volatile.Write(ref _busy, 0);
            return;
        }

        var mods = Penumbra!.Mods;
        Status = "Working...";
        Task.Run(() =>
        {
            try
            {
                Status = action(root, mods);
            }
            catch (OperationCanceledException)
            {
                // The plugin is unloading.
            }
            catch (Exception e)
            {
                log.Error(e, $"Could not {what}.");
                Status = $"Could not {what}: {e.Message}";
            }
            finally
            {
                Listed = _entries.Values.Where(e => e.HasBackup || e.Scan.Issues.Count > 0)
                    .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToArray();
                Volatile.Write(ref _busy, 0);
            }
        });
    }
}
