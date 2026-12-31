using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using ModMender.Core;

namespace ModMender.Plugin;

public sealed class MainWindow : Window
{
    private static readonly Vector4 Good = new(0.45f, 0.85f, 0.45f, 1);
    private static readonly Vector4 Warn = new(1.00f, 0.75f, 0.30f, 1);

    private readonly MenderService _service;
    private          string        _filter = string.Empty;
    private          bool          _hideDisabled;

    private IReadOnlySet<string>? _enabled;
    private long                  _nextUpdate;

    public MainWindow(MenderService service)
        : base("Mod Mender###ModMender")
    {
        _service        = service;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(560, 320), MaximumSize = new Vector2(4000, 4000) };
    }

    public override void Draw()
    {
        // Mods can be toggled in Penumbra at any time, but asking every frame would be wasteful.
        if (Environment.TickCount64 >= _nextUpdate)
        {
            _enabled    = _service.Penumbra?.EnabledMods();
            _nextUpdate = Environment.TickCount64 + 2000;
        }

        var visible = _service.Listed.Where(IsVisible).ToArray();
        DrawHeader(visible);
        ImGui.Separator();
        DrawList(visible);
    }

    private bool IsVisible(MenderService.Entry entry)
        => (_filter.Length is 0 || entry.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase))
         && !(_hideDisabled && IsDisabled(entry));

    private bool IsDisabled(MenderService.Entry entry)
        => _enabled is not null && !_enabled.Contains(entry.Directory);

    private void DrawHeader(IReadOnlyList<MenderService.Entry> visible)
    {
        ImGui.TextWrapped("Finds gear and weapon mods from before Dawntrail and converts them. Old copies of the shared animations get the ones they lack. Old hair and skin is only listed. The original files are kept, so every fix can be undone.");
        ImGui.BeginDisabled(_service.Busy);
        if (ImGui.Button("Scan all mods"))
            _service.ScanAll();

        var fixable = visible.Where(e => e.Scan.Issues.Any(i => i.Fixable && i.Kind is not IssueKind.OldAnimations)).Select(e => e.Directory).ToArray();
        ImGui.SameLine();
        ImGui.BeginDisabled(fixable.Length is 0 || !ImGui.GetIO().KeyCtrl);
        if (ImGui.Button($"Fix all ({fixable.Length})###FixAll"))
            _service.FixMaterials(fixable);
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Hold Control and click to fix the materials of every mod shown in the list below.\nAnimation packs are left out, fix those one mod at a time and check them in the game.");
        ImGui.EndDisabled();

        ImGui.SameLine();
        ImGui.BeginDisabled(_enabled is null);
        ImGui.Checkbox("Hide disabled mods", ref _hideDisabled);
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Only show mods that are enabled in Penumbra for your character.");

        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("###Filter", "Filter...", ref _filter, 128);
        if (_service.Busy && _service.Total > 0)
            ImGui.ProgressBar((float)_service.Done / _service.Total, new Vector2(-1, 0), $"{_service.Done} / {_service.Total}");
        else
            ImGui.TextUnformatted(_service.Status);
    }

    private void DrawList(IReadOnlyList<MenderService.Entry> visible)
    {
        if (!ImGui.BeginTable("Mods", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.Resizable))
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Mod", ImGuiTableColumnFlags.WidthStretch, 3);
        ImGui.TableSetupColumn("State", ImGuiTableColumnFlags.WidthStretch, 2);
        ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthStretch, 2);
        ImGui.TableHeadersRow();
        foreach (var entry in visible)
        {
            ImGui.PushID(entry.Directory);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            var open = false;
            if (entry.Scan.Issues.Count > 0)
                open = ImGui.TreeNodeEx("###Tree", ImGuiTreeNodeFlags.SpanAvailWidth | ImGuiTreeNodeFlags.NoTreePushOnOpen, string.Empty);
            else
                ImGui.Dummy(new Vector2(ImGui.GetTreeNodeToLabelSpacing(), 0));
            ImGui.SameLine();
            if (IsDisabled(entry))
                ImGui.TextDisabled($"{entry.Name} (disabled)");
            else
                ImGui.TextUnformatted(entry.Name);
            ImGui.TableNextColumn();
            DrawState(entry);
            ImGui.TableNextColumn();
            DrawActions(entry);
            if (open)
                DrawIssues(entry);
            ImGui.PopID();
        }

        ImGui.EndTable();
    }

    private static void DrawIssues(MenderService.Entry entry)
    {
        foreach (var issue in entry.Scan.Issues)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.Indent();
            ImGui.TextDisabled(Path.GetFileName(issue.File));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(issue.File);
            ImGui.Unindent();
            ImGui.TableNextColumn();
            ImGui.PushTextWrapPos();
            ImGui.TextDisabled(issue.Detail);
            ImGui.PopTextWrapPos();
        }
    }

    private static void DrawState(MenderService.Entry entry)
    {
        var issues = entry.Scan.Issues;
        if (issues.Count is 0)
        {
            ImGui.TextColored(Good, "Fixed");
            return;
        }

        var fixable = issues.Count(i => i.Fixable && i.Kind is not IssueKind.OldAnimations);
        var human   = issues.Count(i => !i.Fixable && i.Kind is IssueKind.LegacyHuman);
        var packs   = issues.Count(i => i.Kind is IssueKind.OldAnimations);
        var other   = issues.Count - fixable - human - packs;
        var first   = true;
        Part(fixable, "old material", Warn,
            "Materials tell the game how a surface looks. These were made before Dawntrail and may look wrong now.\n"
          + "The number is how many files are affected, not how bad it looks. Fix converts them, Restore undoes it.");
        Part(human, "old hair or skin material", null, "Made before Dawntrail. These also need new textures, so they can not be fixed here yet.");
        Part(packs, "old animation pack", issues.Any(i => i.Fixable && i.Kind is IssueKind.OldAnimations) ? Warn : null,
            "A copy of the animations all jobs share, from an older version of the game. Newer actions may not animate.\n"
          + "Fix adds what is missing from your game files and keeps the animations of the mod. Restore undoes it.");
        Part(other, "other problem", null, "Files that are missing, damaged or can not be converted. Open the row in the Mod Mender window for details.");
        return;

        void Part(int count, string what, Vector4? color, string tooltip)
        {
            if (count is 0)
                return;

            if (!first)
                ImGui.SameLine();
            first = false;
            var text = $"{count} {what}{(count is 1 ? string.Empty : "s")}";
            if (color is { } c)
                ImGui.TextColored(c, text);
            else
                ImGui.TextDisabled(text);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(tooltip);
        }
    }

    private void DrawActions(MenderService.Entry entry)
    {
        ImGui.BeginDisabled(_service.Busy);
        if (entry.Scan.Fixable)
        {
            if (ImGui.SmallButton("Fix"))
                _service.Fix(entry.Directory);
        }

        if (entry.HasBackup)
        {
            // Only between the two buttons: a SameLine at the end would move the next table row up.
            if (entry.Scan.Fixable)
                ImGui.SameLine();
            if (ImGui.SmallButton("Restore"))
                _service.Restore(entry.Directory);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Put the original files back.");
        }

        ImGui.EndDisabled();
    }

    /// <summary> Drawn by Penumbra below the enabled checkbox of the selected mod. </summary>
    public void DrawInMod(string directory)
    {
        if (_service.Find(directory) is not { } entry || entry.Scan.Issues.Count is 0 && !entry.HasBackup)
            return;

        ImGui.PushID("ModMender");
        ImGui.TextUnformatted("Mod Mender:");
        ImGui.SameLine();
        DrawState(entry);
        if (entry.Scan.Fixable || entry.HasBackup)
        {
            ImGui.SameLine();
            DrawActions(entry);
        }

        ImGui.PopID();
    }

    /// <summary> Drawn by Penumbra in its settings, in a section of its own. </summary>
    public void DrawInSettings()
    {
        ImGui.TextUnformatted(_service.Status);
        if (ImGui.Button("Open Mod Mender"))
            IsOpen = true;
    }
}
