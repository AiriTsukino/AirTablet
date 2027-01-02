using AirTablet.UI;
using Dalamud.Bindings.ImGui;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Numerics;

namespace VenueStudio;

internal sealed partial class AirTabletModule
{
    private sealed record LayoutSlot(int Id, string Name);
    private readonly List<LayoutSlot> catalog = [];
    private LayoutSlot currentSlot = new(1,"Layout 1");
    private string LayoutPath => SlotPath(currentSlot.Id);
    private string SlotPath(int id) => Path.Combine(root,$"layout-{id}.json");
    private string ActivePath => Path.Combine(root,"active-layout.txt");
    private string layoutName = "";
    private string baseline = JsonConvert.SerializeObject(new Layout());
    private LayoutSlot? pendingSlot;
    private const string SwitchModal = "Switch layout?###venue-switch";
    private const string AddModal = "Add layout###venue-add";
    private const string RenameModal = "Rename layout###venue-rename";
    private const string RemoveModal = "Remove layout?###venue-remove";

    private void LoadCatalog()
    {
        Directory.CreateDirectory(root);
        foreach (var file in Directory.EnumerateFiles(root,"layout-*.json"))
        {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(file)[7..],out int id) || id < 1 ||
                !string.Equals(file,SlotPath(id),StringComparison.OrdinalIgnoreCase)) continue;
            var name = $"Layout {id}";
            try
            {
                var label = (string?)JObject.Parse(File.ReadAllText(file))["DisplayName"];
                if (ValidName(label)) name = label!;
            }
            catch (JsonException) { } // Keep damaged slots visible for recovery.
            catalog.Add(new(id,name));
        }
        if (catalog.Count == 0) catalog.Add(currentSlot);
        catalog.Sort((a,b) => a.Id.CompareTo(b.Id));
        int active = 0;
        if (File.Exists(ActivePath)) int.TryParse(File.ReadAllText(ActivePath),out active);
        currentSlot = catalog.Find(x => x.Id == active) ?? catalog[0];
    }

    private static bool ValidName(string? text) => !string.IsNullOrWhiteSpace(text) &&
        text.Length <= 48 && !text.Contains("##") && !text.Any(char.IsControl);

    private void Choose(LayoutSlot slot)
    {
        if (File.Exists(SlotPath(slot.Id))) LoadLayoutFile(SlotPath(slot.Id),slot.Name);
        else
        {
            layout = new Layout { DisplayName = slot.Name };
            selected = 0;
            anchor = null;
            editingWorld = false;
            drag = null;
            undo = null;
            groupCache.Clear();
            ResetTransform();
            baseline = JsonConvert.SerializeObject(layout);
        }
        currentSlot = slot;
        File.WriteAllText(ActivePath,slot.Id.ToString());
    }

    private void Rename(string name)
    {
        var json = File.Exists(LayoutPath) ? JObject.Parse(File.ReadAllText(LayoutPath)) : JObject.FromObject(new Layout());
        json["DisplayName"] = name;
        File.WriteAllText(LayoutPath+".tmp",json.ToString());
        File.Move(LayoutPath+".tmp",LayoutPath,true);
        var renamed = currentSlot with { Name = name };
        catalog[catalog.IndexOf(currentSlot)] = renamed;
        currentSlot = renamed;
        layout.DisplayName = name;
        var original = JsonConvert.DeserializeObject<Layout>(baseline)!;
        original.DisplayName = name;
        baseline = JsonConvert.SerializeObject(original);
        status = $"Renamed to {name}.";
    }

    private void AddLayout(string name)
    {
        // Keep the first, initially empty slot when adding another layout.
        if (!File.Exists(LayoutPath) || baseline != JsonConvert.SerializeObject(layout)) SaveLayout();
        var next = new LayoutSlot(checked(catalog.Max(s => s.Id)+1),name);
        using (var file = new StreamWriter(new FileStream(SlotPath(next.Id),FileMode.CreateNew,FileAccess.Write)))
            file.Write(JsonConvert.SerializeObject(new Layout { DisplayName = name },Formatting.Indented));
        catalog.Add(next);
        Choose(next);
    }

    private void RemoveLayout()
    {
        var removed = currentSlot;
        var path = LayoutPath;
        if (File.Exists(path))
        {
            var archive = Directory.CreateDirectory(Path.Combine(root,"RemovedLayouts"));
            File.Move(path,Path.Combine(archive.FullName,$"layout-{removed.Id}-{Guid.NewGuid():N}.json"));
        }
        catalog.Remove(removed);
        if (catalog.Count == 0) catalog.Add(new(1,"Layout 1"));
        Choose(catalog[0]);
        status = $"Removed {removed.Name}.";
    }

    private void DrawLayoutPicker()
    {
        ImGui.SetNextItemWidth(TabletAppTheme.Px(180));
        LayoutSlot? requested = null;
        if (ImGui.BeginCombo("##layout",currentSlot.Name))
        {
            foreach (var entry in catalog)
                if (ImGui.Selectable($"{entry.Name}##slot{entry.Id}",entry == currentSlot) && entry != currentSlot)
                    requested = entry;
            ImGui.EndCombo();
        }
        TabletAppTheme.Tooltip("Choose a saved layout to edit.");
        if (requested != null)
        {
            if (baseline == JsonConvert.SerializeObject(layout)) Run(() => Choose(requested));
            else
            {
                pendingSlot = requested;
                TabletAppTheme.OpenCenteredModal(SwitchModal);
            }
        }
        if (pendingSlot is { } next && TabletAppTheme.BeginCenteredModal(SwitchModal,preferredWidth: 460))
        {
            ImGui.TextWrapped($"Save changes to “{currentSlot.Name}” before loading “{next.Name}”?");
            if (ImGui.Button("Save and switch"))
            {
                Run(() => { SaveLayout(); Choose(next); });
                TabletAppTheme.CloseCenteredModal();
            }
            ImGui.SameLine();
            if (ImGui.Button("Discard changes"))
            {
                Run(() => Choose(next));
                TabletAppTheme.CloseCenteredModal();
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel")) TabletAppTheme.CloseCenteredModal();
            TabletAppTheme.EndCenteredModal();
        }
        Beside("Add layout");
        if (ImGui.Button("Add layout"))
        {
            layoutName = $"Layout {catalog.Max(x => x.Id)+1}";
            TabletAppTheme.OpenCenteredModal(AddModal);
        }
        TabletAppTheme.Tooltip("Save your edits and open a blank layout.");
        Beside("Rename");
        if (ImGui.Button("Rename"))
        {
            layoutName = currentSlot.Name;
            TabletAppTheme.OpenCenteredModal(RenameModal);
        }
        TabletAppTheme.Tooltip("Change the name shown in the layout picker.");
        Beside("Remove layout");
        if (ImGui.Button("Remove layout")) TabletAppTheme.OpenCenteredModal(RemoveModal);
        TabletAppTheme.Tooltip("Remove this layout after confirmation. The installed mod and imported packages stay in place.");
        NameModal(AddModal,true);
        NameModal(RenameModal,false);
        if (TabletAppTheme.BeginCenteredModal(RemoveModal,preferredWidth: 420))
        {
            ImGui.TextWrapped($"Remove “{currentSlot.Name}” and discard unsaved edits? Imported packages and the installed stage will stay in place.");
            if (catalog.Count == 1) ImGui.TextWrapped("A blank Layout 1 will replace the last layout.");
            ImGui.Spacing();
            if (ImGui.Button("Remove",TabletAppTheme.Px(new Vector2(110,0))))
            {
                Run(RemoveLayout);
                TabletAppTheme.CloseCenteredModal();
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel",TabletAppTheme.Px(new Vector2(110,0)))) TabletAppTheme.CloseCenteredModal();
            TabletAppTheme.EndCenteredModal();
        }
        Beside("Save layout");
        if (ImGui.Button("Save layout")) Run(SaveLayout);
        TabletAppTheme.Tooltip("Save your editable design. Use the Penumbra button to apply it in game.");
        Beside("Reload");
        if (ImGui.Button("Reload")) Run(LoadLayout);
        TabletAppTheme.Tooltip("Discard unsaved edits and reopen the saved layout.");
    }

    private void NameModal(string title, bool add)
    {
        if (!TabletAppTheme.BeginCenteredModal(title,preferredWidth: 420)) return;
        ImGui.TextUnformatted("Layout name");
        ImGui.SetNextItemWidth(-1);
        ImGui.InputText("##name",ref layoutName,49);
        var name = layoutName.Trim();
        var valid = ValidName(name) && !catalog.Any(x => (add || x != currentSlot) &&
            string.Equals(name,x.Name,StringComparison.OrdinalIgnoreCase));
        ImGui.TextWrapped(add ? "Choose a unique name. Changes to the current layout will be saved first." : "Choose a unique name of up to 48 characters.");
        ImGui.BeginDisabled(!valid);
        if (ImGui.Button(add ? "Add" : "Rename",TabletAppTheme.Px(new Vector2(110,0))))
        {
            Run(() => { if (add) AddLayout(name); else Rename(name); });
            TabletAppTheme.CloseCenteredModal();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel",TabletAppTheme.Px(new Vector2(110,0)))) TabletAppTheme.CloseCenteredModal();
        TabletAppTheme.EndCenteredModal();
    }

    private Vector3 stageMove, stageRotation;
    private float stageScale = 1;
    private void ResetTransform()
    {
        stageMove = stageRotation = Vector3.Zero;
        stageScale = 1;
    }

    private void DrawTransform()
    {
        if (layout.Pieces.Count == 0 || !ImGui.CollapsingHeader("Whole stage · numeric controls")) return;
        ImGui.TextWrapped("Move all pieces in layout axes. Rotation and uniform scale use the center of the pieces. The venue pin stays fixed.");
        ImGui.DragFloat3("Move XYZ##all",ref stageMove,.02f,-60,60,"%.2f",ImGuiSliderFlags.AlwaysClamp);
        TabletAppTheme.Tooltip("Move the stage along its layout axes. Y sets the height.");
        ImGui.DragFloat3("Rotate XYZ##all",ref stageRotation,1,-360,360,"%.1f",ImGuiSliderFlags.AlwaysClamp);
        TabletAppTheme.Tooltip("Rotate the stage around its center in degrees.");
        ImGui.DragFloat("Scale##all",ref stageScale,.01f,.01f,20,"%.2f",ImGuiSliderFlags.AlwaysClamp);
        TabletAppTheme.Tooltip("Multiply piece sizes and spacing by this value. Use 1 to keep the current size.");
        if (ImGui.Button("Apply to all pieces")) Run(() =>
        {
            layout.Pieces = Layout.TransformAll(layout.Pieces,stageMove,stageRotation,stageScale);
            undo = null;
            drag = null;
            ResetTransform();
            baseline = JsonConvert.SerializeObject(layout);
            status = "Stage moved. Save the layout and update the mod to keep the change.";
        });
        TabletAppTheme.Tooltip("Move, rotate and resize all pieces together around their center. The venue pin stays in place.");
        ImGui.SameLine();
        if (ImGui.Button("Reset inputs")) ResetTransform();
        TabletAppTheme.Tooltip("Clear pending adjustments. Applied changes stay in place.");
    }
}
