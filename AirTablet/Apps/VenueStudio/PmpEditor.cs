using AirTablet.UI;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;

namespace VenueStudio;

internal sealed partial class AirTabletModule
{
    private readonly FileDialogManager dialogs = new();
    private readonly Dictionary<Guid,PmpGroup[]> groupCache = [];
    private readonly Dictionary<int,string> filters = [];
    private Guid lastPackage;
    private Task<string>? exportTask;
    private string LibraryPath(Guid id) => Path.Combine(root, "Packages", id.ToString("N") + ".pmp");

    private void ImportDialog()
    {
        dialogs.OpenFileDialog("Import a minion placeable", "Minion mods{.pmp,.ttmp2},.pmp,.ttmp2", (bool ok, List<string> paths) =>
        {
            if (ok && paths.Count == 1) Run(() => Import(paths[0]));
        }, 1, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), true);
    }

    private void Import(string source) => ReadPackage(source,null);

    private void UpdateDialog(Piece piece)
    {
        dialogs.OpenFileDialog("Update selected placeable", "Minion mods{.pmp,.ttmp2},.pmp,.ttmp2", (bool ok, List<string> paths) =>
        {
            if (ok && paths.Count == 1) Run(() => ReadPackage(paths[0],piece));
        }, 1, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), true);
    }

    private void ReadPackage(string source, Piece? previous)
    {
        if (previous == null && layout.Pieces.Count >= StageModel.Limit) throw new InvalidOperationException("The layout is full.");
        var ttmp = Path.GetExtension(source).Equals(".ttmp2", StringComparison.OrdinalIgnoreCase);
        if (!ttmp && !Path.GetExtension(source).Equals(".pmp", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Select a PMP or TTMP2 file.");
        var target = layout;
        var campfire = target.Campfire;
        var before = previous?.Copy();
        PmpGroup[]? original = null;
        if (previous != null && (previous.Import == null || !groupCache.TryGetValue(previous.Import.Package,out original)))
            throw new InvalidOperationException("The selected piece changed. Select it again and retry.");
        var token = lifetime.Token;
        Prepare(previous == null ? "Importing placeable..." : "Updating placeable...", () =>
        {
            var item = new ImportedItem { Package = Guid.NewGuid() };
            var file = LibraryPath(item.Package);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            FileStream OpenSource()
            {
                try { return File.OpenRead(source); }
                catch (UnauthorizedAccessException ex)
                {
                    var rebuilt = Path.Combine(Path.GetDirectoryName(source) ?? "", Path.GetFileNameWithoutExtension(source) + "_REBUILT.pmp");
                    var hint = File.Exists(rebuilt) ? $"Select {Path.GetFileName(rebuilt)} in the same folder."
                        : "Select a readable copy or rebuild the PMP from its source files.";
                    throw new InvalidOperationException($"Windows denied read access to {Path.GetFileName(source)}. {hint}", ex);
                }
            }
            try
            {
                using (var input = OpenSource())
                {
                    if (input.Length > PmpPackage.MaxArchive) throw new InvalidDataException("Package exceeds 512 MB.");
                    using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
                    if (ttmp) TtmpImport.Convert(input, output);
                    else input.CopyTo(output);
                }
                using var package = new PmpPackage(file);
                var name = package.Name.Replace('#', ' ').Replace('\n', ' ').Replace('\r',' ').Trim();
                if (name.Length == 0) name = "PMP";
                var piece = new Piece { Name = name[..Math.Min(32, name.Length)], Import = item };
                var groups = package.Groups;
                int unmatched = 0;
                PmpSelection? selection = null;
                if (before != null)
                    unmatched = PrepareUpdate(before,piece,package,original!,campfire);
                else
                {
                    var settings = groups.Select(g => g.Default).ToArray();
                    selection = package.Resolve(settings,campfire);
                    package.Configure(piece,settings,campfire,true);
                }
                token.ThrowIfCancellationRequested();
                return () =>
                {
                    try
                    {
                        if (layout != target || layout.Campfire != campfire)
                            throw new InvalidOperationException("The layout changed. Please try again.");
                        if (previous != null)
                        {
                            CommitUpdate(previous,piece,groups,unmatched);
                            return;
                        }
                        if (layout.Pieces.Count >= StageModel.Limit) throw new InvalidOperationException("The layout is full.");
                        if (layout.Pieces.Count == 0) layout.Campfire = selection!.Source == 8373;
                        groupCache[item.Package] = groups;
                        Add(piece);
                        status = layout.EffectConflict() != null ? "" : (selection!.Model.Length == 0
                            ? $"{piece.Name} imported. Move the effect with its handle. Use one active effect per minion."
                            : $"{piece.Name} imported. The preview shows geometry or bounds. Save the layout to keep your placement and choices.");
                    }
                    catch
                    {
                        File.Delete(file);
                        throw;
                    }
                };
            }
            catch
            {
                File.Delete(file);
                throw;
            }
        });
    }

    private void ExportStageDialog() => ExportStageDialog(false);

    private void ExportStageDialog(bool share)
    {
        dialogs.SaveFileDialog(share ? "Export layout and matching PMP" : "Export installed stage with native options", ".pmp", "VenueStage", ".pmp",
            (ok, path) =>
            {
                if (!ok || exportTask != null || installed == null || snapshot == null) return;
                if (!path.EndsWith(".pmp", StringComparison.OrdinalIgnoreCase)) path += ".pmp";
                var stage = Clone(snapshot);
                var pose = installed.Baked;
                var resources = installed.GameFiles;
                var shared = controls.Count(g => g.NeedsStudio);
                status = "Exporting the installed stage...";
                exportTask = Task.Run(() =>
                {
                    if (share)
                    {
                        SharedLayout.Export(path,stage,LibraryPath,key => resources[key]);
                        return $"Send both {Path.GetFileName(path)} and {Path.GetFileNameWithoutExtension(path)}.venue.json.";
                    }
                    StagePmp.Export(path, stage, pose, LibraryPath, key => resources[key]);
                    return $"Exported {Path.GetFileName(path)} with static placement. Shared shape groups fixed at current settings: {shared}.";
                });
            }, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), true);
    }

    private void ExportDialog(Piece piece)
    {
        dialogs.SaveFileDialog("Export selected placeable with options", ".pmp", "VenuePlaceable", ".pmp",
            (ok, path) =>
            {
                if (!ok) return;
                Run(() =>
                {
                    if (!path.EndsWith(".pmp", StringComparison.OrdinalIgnoreCase)) path += ".pmp";
                    var snapshot = piece.Copy();
                    CaptureOrigin();
                    var placement = "Placement is relative to the minion.";
                    if (!layout.FollowMinion && layout.WorldOrigin is { } origin && FindHost(layout.Campfire) is { } host)
                    {
                        origin.AlignExport(snapshot, host.Pose);
                        placement = "Placement uses the minion's position at export time.";
                    }
                    var source = LibraryPath(snapshot.Import!.Package);
                    status = "Exporting all model variants…";
                    exportTask = Task.Run(() =>
                    {
                        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        using var package = new PmpPackage(source);
                        try
                        {
                            package.Export(temp, snapshot);
                            File.Move(temp, path, false);
                            return $"Exported the selected piece with its option groups and defaults. {placement}";
                        }
                        finally { if (File.Exists(temp)) File.Delete(temp); }
                    });
                });
            }, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), true);
    }

    private void DrawPackageOptions(Piece piece)
    {
        var item = piece.Import!;
        if (lastPackage != item.Package)
        {
            filters.Clear();
            lastPackage = item.Package;
        }
        ImGui.Separator();
        ImGui.TextColored(TabletAppTheme.AccentHover,$"Options · {piece.Name}");
        if (!groupCache.TryGetValue(item.Package, out var groups))
        {
            ImGui.TextWrapped("The local package is missing or unreadable. Reimport the original PMP.");
            return;
        }
        if (ImGui.Button("Update PMP")) UpdateDialog(piece);
        TabletAppTheme.Tooltip("Replace this copy with a newer PMP or TTMP2. Keep its placement, scale and matching settings. Save the layout and update the mod to publish.");
        if (groups.Length == 0) ImGui.TextDisabled("This package has no selectable options.");
        var inline = ImGui.GetContentRegionAvail().X > TabletAppTheme.Px(520);
        var table = inline && ImGui.BeginTable("##package-options",2,ImGuiTableFlags.SizingStretchProp);
        if (table)
        {
            ImGui.TableSetupColumn("Setting",ImGuiTableColumnFlags.WidthStretch,.32f);
            ImGui.TableSetupColumn("Selection",ImGuiTableColumnFlags.WidthStretch,.68f);
        }
        for (int i = 0; i < groups.Length; i++)
        {
            var g = groups[i];
            if (table) ImGui.TableNextColumn();
            ImGui.PushID(i);
            ImGui.AlignTextToFramePadding();
            ImGui.TextWrapped(g.Name);
            if (table) ImGui.TableNextColumn();
            var value = item.Settings[i];
            if (g.Multi)
            {
                for (int j = 0; j < g.Options.Length; j++)
                {
                    var enabled = (value & (1UL << j)) != 0;
                    if (ImGui.Checkbox($"##option{j}", ref enabled)) value ^= 1UL << j;
                    if (ImGui.IsItemHovered()) TabletAppTheme.Tooltip((string?)g.Options[j]["Description"] ?? "");
                    ImGui.SameLine();
                    ImGui.TextWrapped((string?)g.Options[j]["Name"] ?? $"Option {j+1}");
                }
            }
            else
            {
                ImGui.SetNextItemWidth(-1);
                if (ImGui.BeginCombo("##choice", (string?)g.Options[(int)value]["Name"] ?? $"Option {value+1}", ImGuiComboFlags.HeightLarge))
                {
                    var query = filters.GetValueOrDefault(i, "");
                    if (g.Options.Length > 10)
                    {
                        if (ImGui.IsWindowAppearing()) query = "";
                        ImGui.SetNextItemWidth(-1);
                        ImGui.InputTextWithHint("##search", "Filter options", ref query, 100);
                        filters[i] = query;
                    }
                    for (int j = 0; j < g.Options.Length; j++)
                    {
                        var name = (string?)g.Options[j]["Name"] ?? $"Option {j+1}";
                        if (!name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                        if (ImGui.Selectable($"{name.Replace('#', ' ')}##{j}", value == (ulong)j)) value = (ulong)j;
                        if (ImGui.IsItemHovered() && g.Options[j]["Description"]?.ToString() is { Length: > 0 } desc)
                        {
                            TabletAppTheme.Tooltip(desc);
                        }
                    }
                    ImGui.EndCombo();
                }
            }
            ImGui.PopID();
            if (value != item.Settings[i])
            {
                var next = (ulong[])item.Settings.Clone();
                next[i] = value;
                ChangeOptions(piece, next);
            }
        }

        if (table) ImGui.EndTable();
        if (ImGui.Button("Restore defaults")) ChangeOptions(piece, groups.Select(g => g.Default).ToArray());
        TabletAppTheme.Tooltip("Reset the selected piece to its original package settings.");
        Beside("Export selected PMP");
        ImGui.BeginDisabled(exportTask != null);
        if (ImGui.Button("Export selected PMP")) Run(() => ExportDialog(piece));
        ImGui.EndDisabled();
        TabletAppTheme.Tooltip("Export this piece with its original targets and options. Summon the minion to bake the current world offset.");
    }

    private void ChangeOptions(Piece piece, ulong[] settings)
    {
        Run(() =>
        {
            using var package = new PmpPackage(LibraryPath(piece.Import!.Package));
            package.Configure(piece, settings, layout.Campfire, false);
            status = applied == Guid.Empty ? "Options changed. Generate the mod to see the result."
                : "Options changed. Update the applied mod to refresh the minion.";
        });
    }

    private void RestorePackages(Layout loaded)
    {
        var cache = new Dictionary<Guid,PmpGroup[]>();
        foreach (var piece in loaded.Pieces)
        {
            if (piece.Import is not { } item) continue;
            using var package = new PmpPackage(LibraryPath(item.Package));
            package.Configure(piece, item.Settings, loaded.Campfire, false);
            cache[item.Package] = package.Groups;
        }
        groupCache.Clear();
        foreach (var pair in cache) groupCache.Add(pair.Key, pair.Value);
    }
}
