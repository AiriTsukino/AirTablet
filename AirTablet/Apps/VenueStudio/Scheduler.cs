using AirTablet.UI;
using Dalamud.Bindings.ImGui;
using System.Globalization;

namespace VenueStudio;

internal sealed record ScheduledChange(int Minute, int Group, ulong Value, bool Enabled = true)
{
    [Newtonsoft.Json.JsonIgnore] public string Time => $"{Minute/60:00}:{Minute%60:00}";
}

internal sealed partial class AirTabletModule
{
    private Layout? scheduleEditor;
    private int targetPiece, targetGroup;
    private ulong targetValue;
    private string targetTime = DateTime.Now.AddMinutes(5).ToString("HH:mm", CultureInfo.InvariantCulture);
    private string optionSearch = "";
    private ScheduledChange? editingChange;
    private string scheduleReport = "";

    private void DrawScheduler()
    {
        ImGui.TextColored(TabletAppTheme.AccentHover,$"Daily schedule - {currentSlot.Name}");
        ImGui.TextWrapped($"Local time {DateTime.Now:HH:mm}. Save and apply to run these changes at the linked venue. Only the installed layout runs.");
        if (applied != Guid.Empty && snapshot != null && snapshot.Matches(here) && !incompatibleInstall)
            ImGui.TextWrapped($"Active stage - {snapshot.DisplayName ?? "Last applied"} ({snapshot.Pieces.Sum(p => p.Schedule.Count(c => c.Enabled))} enabled entries)");
        else ImGui.TextDisabled("No managed stage active here.");
        if (scheduleReport.Length > 0) ImGui.TextWrapped(scheduleReport);
        if (layout.Pieces.Count == 0)
        {
            ImGui.TextWrapped("Import a placeable on the Placeables page to schedule its settings.");
            return;
        }

        if (scheduleEditor != layout || targetPiece >= layout.Pieces.Count ||
            (editingChange != null && !layout.Pieces[targetPiece].Schedule.Contains(editingChange)))
        {
            scheduleEditor = layout;
            PickTarget(Math.Clamp(selected,0,layout.Pieces.Count-1));
        }
        string Label(int index) => $"{index+1:D2}  {layout.Pieces[index].Name}";
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * .7f);
        if (ImGui.BeginCombo("Placeable",Label(targetPiece)))
        {
            for (int i=0;i<layout.Pieces.Count;i++)
                if (ImGui.Selectable($"{Label(i)}##piece{i}",i==targetPiece)) PickTarget(i);
            ImGui.EndCombo();
        }
        TabletAppTheme.Tooltip("Select the specific copy of a placeable to change.");
        var piece = layout.Pieces[targetPiece];
        if (piece.Import is { } item && groupCache.TryGetValue(item.Package,out var groups) &&
            groups.Any(SelectableGroup))
        {
            if (targetGroup >= groups.Length || !SelectableGroup(groups[targetGroup])) PickTarget(targetPiece);
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * .7f);
            if (ImGui.BeginCombo("Setting",groups[targetGroup].Name))
            {
                for (int i=0;i<groups.Length;i++)
                    if (SelectableGroup(groups[i]) && ImGui.Selectable($"{groups[i].Name}##group{i}",i==targetGroup))
                        PickTarget(targetPiece,i);
                ImGui.EndCombo();
            }
            TabletAppTheme.Tooltip("Each entry changes one package setting. Schedule several at the same time to apply them together.");
            var group = groups[targetGroup];
            DrawChoices(group);
            ImGui.SetNextItemWidth(TabletAppTheme.Px(90));
            ImGui.InputText("##scheduleTime",ref targetTime,5);
            TabletAppTheme.Tooltip("Enter local time in 24-hour format, for example 21:30.");
            ImGui.SameLine();
            ImGui.TextUnformatted("HH:mm");
            var valid = TimeOnly.TryParseExact(targetTime,"HH:mm",CultureInfo.InvariantCulture,DateTimeStyles.None,out var time);
            var minute = time.Hour * 60 + time.Minute;
            var duplicate = piece.Schedule.Any(c => c != editingChange && c.Minute == minute && c.Group == targetGroup);
            Beside("Update entry");
            ImGui.BeginDisabled(!valid || duplicate || !group.Valid(targetValue));
            if (ImGui.Button(editingChange == null ? "Add entry" : "Update entry"))
            {
                if (editingChange != null) piece.Schedule.Remove(editingChange);
                piece.Schedule.Add(new(minute,targetGroup,targetValue,editingChange?.Enabled ?? true));
                editingChange = null;
                status = "Schedule edited. Save and apply to activate the changes.";
            }
            ImGui.EndDisabled();
            TabletAppTheme.Tooltip("Add this selection to the daily schedule for this layout.");
            if (editingChange != null)
            {
                Beside("Cancel edit");
                if (ImGui.Button("Cancel edit")) PickTarget(targetPiece,targetGroup);
            }
            if (!valid) ImGui.TextWrapped("Use 24-hour time, such as 09:30 or 22:15.");
            else if (duplicate) ImGui.TextWrapped("This setting already has an entry at that time. Edit it below or choose another time.");
        }
        else ImGui.TextWrapped("This piece has no adjustable package settings.");

        TabletSeparator.Draw();
        if (ImGui.Button("Save layout")) Run(SaveLayout);
        TabletAppTheme.Tooltip("Save the layout and schedule without changing the installed stage.");
        Beside("Save and apply");
        var conflict = layout.EffectConflict();
        ImGui.BeginDisabled(conflict != null || here == null || (!layout.FollowMinion && layout.OriginTerritory != 0 && !layout.Matches(here)));
        if (ImGui.Button("Save and apply")) Run(() => { SaveLayout(); Apply(); });
        ImGui.EndDisabled();
        TabletAppTheme.Tooltip(conflict ?? "Save this layout and install it with all edits and schedule changes in your current Penumbra collection.");
        DrawEntries();
    }

    private static bool SelectableGroup(PmpGroup group) => group.Multi || group.Options.Length > 1;

    private void PickTarget(int index, int? group = null)
    {
        targetPiece = index;
        targetGroup = 0;
        editingChange = null;
        optionSearch = "";
        if (layout.Pieces[index].Import is not { } item || !groupCache.TryGetValue(item.Package,out var groups)) return;
        targetGroup = group ?? Math.Max(0,Array.FindIndex(groups,SelectableGroup));
        if (targetGroup < item.Settings.Length) targetValue = item.Settings[targetGroup];
    }

    private static string Choice(PmpGroup g, int i) => (string?)g.Options[i]["Name"] ?? $"Option {i+1}";
    private static string Selection(PmpGroup g, ulong value)
    {
        if (!g.Valid(value)) return "Unavailable";
        if (!g.Multi) return Choice(g,(int)value);
        if (value == 0) return "None";
        return string.Join(", ",Enumerable.Range(0,g.Options.Length).Where(i => (value & (1UL<<i)) != 0).Select(i => Choice(g,i)));
    }

    private void DrawChoices(PmpGroup group)
    {
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * .7f);
        if (ImGui.BeginCombo("Selection",Selection(group,targetValue),ImGuiComboFlags.HeightLarge))
        {
            if (group.Options.Length > 10)
            {
                ImGui.SetNextItemWidth(-1);
                ImGui.InputTextWithHint("##filterSchedule","Filter options",ref optionSearch,100);
            }
            for (int i=0;i<group.Options.Length;i++)
            {
                var name = Choice(group,i);
                if (!name.Contains(optionSearch,StringComparison.OrdinalIgnoreCase)) continue;
                var chosen = group.Multi ? (targetValue & (1UL<<i)) != 0 : targetValue == (ulong)i;
                if (ImGui.Selectable($"{name.Replace('#',' ')}##v{i}",chosen,
                    group.Multi ? ImGuiSelectableFlags.DontClosePopups : ImGuiSelectableFlags.None))
                    targetValue = group.Multi ? targetValue ^ (1UL<<i) : (ulong)i;
                if (ImGui.IsItemHovered()) TabletAppTheme.Tooltip((string?)group.Options[i]["Description"] ?? name);
            }
            ImGui.EndCombo();
        }
        TabletAppTheme.Tooltip(group.Multi ? "Select all options that should be on at this time. Other options in this group turn off." : "Choose the option to apply at this time.");
    }

    private void DrawEntries()
    {
        var rows = layout.Pieces.SelectMany((p,i) => p.Schedule.Select(c => (piece:p,index:i,entry:c))).OrderBy(r => r.entry.Minute).ToArray();
        if (rows.Length == 0) ImGui.TextDisabled("No scheduled changes.");
        int row = 0;
        foreach (var (piece,index,entry) in rows)
        {
            TabletSeparator.Draw();
            ImGui.PushID(row++);
            bool enabled = entry.Enabled;
            if (ImGui.Checkbox(entry.Time,ref enabled))
            {
                var changed = entry with { Enabled = enabled };
                piece.Schedule[piece.Schedule.IndexOf(entry)] = changed;
                if (ReferenceEquals(editingChange,entry)) editingChange = changed;
            }
            TabletAppTheme.Tooltip("Enable or pause this daily change. Save and apply to update the active schedule.");
            var group = piece.Import is { } item && groupCache.TryGetValue(item.Package,out var groups) && entry.Group < groups.Length ? groups[entry.Group] : null;
            ImGui.SameLine();
            ImGui.BeginDisabled(group == null);
            if (ImGui.Button("Edit"))
            {
                PickTarget(index,entry.Group);
                editingChange = entry;
                targetTime = entry.Time;
                targetValue = entry.Value;
                ImGui.SetScrollY(0);
            }
            ImGui.EndDisabled();
            ImGui.SameLine();
            if (ImGui.Button("Remove"))
            {
                piece.Schedule.Remove(entry);
                if (ReferenceEquals(editingChange,entry)) editingChange = null;
            }
            var detail = group == null ? "Setting unavailable" : $"{group.Name} - {Selection(group,entry.Value)}";
            ImGui.TextWrapped($"{index+1:D2}  {piece.Name} / {detail}");
            ImGui.PopID();
        }
    }
}
