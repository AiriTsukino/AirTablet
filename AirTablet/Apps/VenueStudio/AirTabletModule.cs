using AirTablet.Services;
using AirTablet.UI;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin;
using Newtonsoft.Json;
using Penumbra.Api.IpcSubscribers;
using Penumbra.Api.Enums;
using System.Numerics;
using S = AirTablet.DalamudServices;

namespace VenueStudio;

internal sealed class Configuration : Dalamud.Configuration.IPluginConfiguration
{
    public bool AutoRefresh { get; set; }
    public int Version { get; set; } = 1;
}

internal sealed partial class AirTabletModule : IAirTabletApp
{
    public string InternalName => "VenueStudio";
    private bool settingsOpen;
    public bool CanNavigateBack() => settingsOpen;
    public bool NavigateBack()
    {
        if (!settingsOpen) return false;
        settingsOpen = false;
        return true;
    }
    // Workers return a small commit action. Only Tick touches ImGui, live layouts and IPC.
    private readonly CancellationTokenSource lifetime = new();
    private Task<Action>? preparation;
    private string busyText = "";
    private Action<Exception>? preparationFailure;

    private void NextFrame(string message, Action action)
    {
        busyText = message;
        preparation = Task.FromResult(action);
    }

    private void Prepare(string message, Func<Action> work)
    {
        if (preparation != null) throw new InvalidOperationException("Please wait for the current update.");
        busyText = message;
        preparation = Task.Run(work,lifetime.Token);
    }

    private bool TickPreparation()
    {
        if (preparation is not { } task) return false;
        if (task.IsCompleted)
        {
            preparation = null;
            var failure = preparationFailure;
            preparationFailure = null;
            try { task.GetAwaiter().GetResult()(); }
            catch (Exception ex)
            {
                if (failure != null) failure(ex);
                else
                {
                    status = ex.Message;
                    S.Log.Warning(ex,"Venue Studio background operation failed.");
                }
            }
        }
        return true;
    }

    private string root = "";
    private string status = "";
    private Layout layout = new();
    private int selected;
    private bool loadInitialLayout;
    private Guid applied;
    private WorldLock? worldLock;
    private bool automaticPlacement = true;
    private ulong character;
    private uint territory;
    private bool preview = true;
    private string LastAppliedPath => Path.Combine(root, "last-applied.json");

    public void Initialize(IDalamudPluginInterface pi)
    {
        appInterface = pi;
        preferences = pi.GetPluginConfig() as Configuration ?? new();
        root = pi.ConfigDirectory.FullName;
        hasStage = Directory.Exists(root) && Directory.EnumerateFiles(root, "installed-*.json").Any();
        LoadCatalog();
        var paused = Path.Combine(root,"paused-stages.json");
        if (File.Exists(paused)) Run(() => pausedStages.UnionWith(
            JsonConvert.DeserializeObject<string[]>(File.ReadAllText(paused)) ?? []));
        loadInitialLayout = File.Exists(LayoutPath);
        LoadShares();
    }

    public void Tick()
    {
        dialogs.Draw();
        if (exportTask is { IsCompleted: true } finished)
        {
            exportTask = null;
            Run(() => status = finished.GetAwaiter().GetResult());
        }
        TrackVenue();
        var current = S.PlayerState.ContentId;
        if (S.ClientState.IsLoggedIn && S.ObjectTable.LocalPlayer == null) return;
        if (character != current || territory != S.ClientState.TerritoryType)
        {
            if (selectedShare != null) Run(ClearShare);
            if (applied != Guid.Empty) Run(PauseStage);
            ResetStage();
            anchor = null;
            editingWorld = false;
            drag = null;
            undo = null;
            character = current;
            territory = S.ClientState.TerritoryType;
        }
        if (loadInitialLayout && current != 0 && S.ClientState.IsLoggedIn)
        {
            loadInitialLayout = false;
            Run(LoadLayout);
        }
        // Keep location safety active, but avoid another writer while a stage is being built.
        if (TickPreparation()) return;
        if (hasStage && current != 0 && S.ClientState.IsLoggedIn && Environment.TickCount64 >= nextPoll)
        {
            nextPoll = Environment.TickCount64 + 750;
            try { SyncStage(); }
            catch (Exception ex)
            {
                nextPoll = Environment.TickCount64 + 10000;
                if (status != ex.Message) S.Log.Warning(ex, "Venue Studio option sync failed.");
                status = ex.Message;
            }
        }
        if (preparation != null) return;
        if (current != 0 && S.ClientState.IsLoggedIn)
        {
            TickShare();
            if (preparation != null) return;
            TickMinion();
        }
        if (automaticPlacement && snapshot?.Matches(here) == true && applied != Guid.Empty && worldLock != null && S.ClientState.IsLoggedIn && S.ObjectTable.LocalPlayer != null)
        {
            try
            {
                if (Environment.TickCount64 >= retryAlignment) RefreshWorldLock();
            }
            catch (IOException ex) when (++alignmentFailures <= 3)
            {
                // Penumbra may be replacing the manifest during import.
                retryAlignment = Environment.TickCount64 + 1000;
                S.Log.Warning(ex, "Venue Studio will retry alignment after the manifest update.");
            }
            catch (Exception ex)
            {
                worldLock = null;
                status = $"World lock paused. Update the applied mod to retry. {ex.Message}";
                S.Log.Warning(ex, "Venue Studio could not realign the stage.");
            }
        }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        if (preparation is { } task)
            _ = task.ContinueWith(t => _ = t.Exception,TaskContinuationOptions.OnlyOnFaulted);
        preparation = null;
        Run(ClearShare);
        dialogs.Reset();
        ResetStage();
    }

    private void Run(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            status = ex.Message;
            S.Log.Warning(ex, "Venue Studio action failed.");
        }
    }

    private static readonly string[] Hosts = ["Wanderer's Campfire","Plush Cushion"];
    private int page;
    public void Draw()
    {
        stageVisible = false;
        if (preparation != null)
        {
            ImGui.TextColored(TabletAppTheme.AccentHover,busyText);
            ImGui.TextWrapped("You can close the tablet while VenueStudio finishes.");
            return;
        }
        if (settingsOpen)
        {
            ImGui.TextColored(TabletAppTheme.AccentHover,"Settings");
            TabletSeparator.Draw();
            DrawRefreshSetting();
            return;
        }
        var available = ImGui.GetContentRegionAvail().X;
        var settingsWidth = TabletAppTheme.Px(96);
        var right = ImGui.GetCursorPosX() + available - settingsWidth;
        var gap = ImGui.GetStyle().ItemSpacing.X;
        var stacked = available < TabletAppTheme.Px(460);
        var width = Math.Min(TabletAppTheme.Px(130), MathF.Floor((available - (stacked ? 2*gap : settingsWidth + 3*gap)) / 3));
        void Section(int index, string label)
        {
            if (index > 0) ImGui.SameLine();
            var active = page == index;
            if (active) ImGui.PushStyleColor(ImGuiCol.Button,TabletAppTheme.Accent);
            if (ImGui.Button(label,new Vector2(width,TabletAppTheme.Px(30)))) page = index;
            if (active) ImGui.PopStyleColor();
            TabletAppTheme.Tooltip(index == 0 ? "Arrange pieces and install your stage in Penumbra."
                : index == 1 ? "Send a layout and matching mod to staff or use a shared stage."
                : "Schedule daily package changes for this layout.");
        }
        Section(0,"Placeables");
        Section(1,"Shared layouts");
        Section(2,"Scheduler");
        if (stacked) ImGui.SetCursorPosX(right);
        else ImGui.SameLine(right,0);
        if (ImGui.Button("Settings",new Vector2(settingsWidth,TabletAppTheme.Px(30)))) settingsOpen = true;
        TabletAppTheme.Tooltip("Manage automatic minion refresh for managed and shared stages.");
        TabletSeparator.Draw();
        switch (page)
        {
            case 0: stageVisible = true; DrawStage(); break;
            case 1: DrawShares(); break;
            case 2: DrawScheduler(); break;
        }
        if (page != 0 && !string.IsNullOrEmpty(status)) ImGui.TextWrapped(status);
    }

    // Wrap the next control before it crosses the scaled tablet content edge.
    private static void Beside(string label, float extra = 0)
    {
        var needed = ImGui.CalcTextSize(label).X + 2*ImGui.GetStyle().FramePadding.X + extra;
        if (ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X + needed <=
            ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X) ImGui.SameLine();
    }

    private static readonly Vector4 EffectWarning = new(1f, .32f, .32f, 1f);

    private void DrawPieceList()
    {
        var conflict = layout.EffectConflict() != null;
        var draw = ImGui.GetWindowDrawList();
        var padding = TabletAppTheme.Px(3);
        var badgeWidth = ImGui.CalcTextSize("FX").X + 2 * padding;
        var height = ImGui.GetTextLineHeight();
        for (int i = 0; i < layout.Pieces.Count; i++)
        {
            var piece = layout.Pieces[i];
            var pos = ImGui.GetCursorScreenPos();
            var label = $"{i + 1}. {piece.Name}";
            var effects = piece.Import?.HasEffects == true;
            if (ImGui.Selectable($"##piece{i}",selected == i,ImGuiSelectableFlags.None,new Vector2(0,height)))
                selected = i;
            if (effects)
            {
                // Keep the badge visible even when a long package name is clipped.
                var color = conflict ? EffectWarning : TabletAppTheme.AccentHover;
                draw.AddRectFilled(pos,pos + new Vector2(badgeWidth,height),ImGui.GetColorU32(color),padding);
                draw.AddText(pos + new Vector2(padding,0),ImGui.GetColorU32(new Vector4(.04f,.04f,.06f,1)),"FX");
                pos.X += badgeWidth + padding;
            }
            draw.AddText(pos,ImGui.GetColorU32(ImGuiCol.Text),label);
            if (ImGui.IsItemHovered())
                TabletAppTheme.Tooltip(!effects ? label : label + (conflict
                    ? "\nEffect conflict. Keep only one FX piece per minion."
                    : "\nThis package includes effects, even if switched off."));
        }
    }

    private void DrawStage()
    {
        DrawLayoutPicker();
        ImGui.BeginDisabled(!File.Exists(LastAppliedPath));
        if (ImGui.Button("Load last applied")) Run(() => LoadLayoutFile(LastAppliedPath, "Last applied stage"));
        TabletAppTheme.Tooltip("Open the last installed stage in the editor. Save it to keep it in the selected layout.");
        ImGui.EndDisabled();
        Beside("World preview",ImGui.GetFrameHeight());
        ImGui.Checkbox("World preview", ref preview);
        TabletAppTheme.Tooltip("Show the editable layout in the game world. Hide it to check the installed mod.");
        Beside("Edit in world");
        ImGui.BeginDisabled(layout.Pieces.Count == 0);
        if (ImGui.Button("Edit in world"))
        {
            preview = true;
            editingWorld = true;
            wholeStage = false;
            drag = null;
        }
        ImGui.EndDisabled();
        TabletAppTheme.Tooltip("Use the in-game handles to move, rotate or scale a piece. Select Whole stage to edit everything together.");
        ImGui.SetNextItemWidth(TabletAppTheme.Px(185));
        int minion = layout.Campfire ? 0 : 1;
        if (ImGui.Combo("##minion",ref minion,Hosts,Hosts.Length)) layout.Campfire = minion == 0;
        TabletAppTheme.Tooltip("Choose which minion to summon for this stage.");
        DrawAnchorControls();
        if (layout.Pieces.Count == 0)
        {
            if (ImGui.Button("Import PMP / TTMP2",new Vector2(-1,TabletAppTheme.Px(38)))) Run(ImportDialog);
            TabletAppTheme.Tooltip("Add a supported minion replacement and its options. Each layout can contain up to 50 pieces and one FX piece.");
            ImGui.TextDisabled("Import a minion mod to start placing items.");
        }
        DrawTransform();
        var compact = ImGui.GetContentRegionAvail().X < TabletAppTheme.Px(700);
        if (layout.Pieces.Count > 0 && ImGui.BeginTable("##editor", compact ? 2 : 3, ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("Pieces", ImGuiTableColumnFlags.WidthStretch, 0.26f);
            ImGui.TableSetupColumn("Transform", ImGuiTableColumnFlags.WidthStretch, 0.37f);
            if (!compact) ImGui.TableSetupColumn("Live view", ImGuiTableColumnFlags.WidthStretch, 0.37f);
            ImGui.TableNextColumn();
            ImGui.TextColored(TabletAppTheme.AccentHover,$"Pieces   {layout.Pieces.Count} / {StageModel.Limit}");
            ImGui.BeginDisabled(layout.Pieces.Count >= StageModel.Limit);
            if (ImGui.Button("Import PMP / TTMP2", new Vector2(-1, 0))) Run(ImportDialog);
            TabletAppTheme.Tooltip("Add a supported minion replacement and its options. Each layout can contain up to 50 pieces and one FX piece.");
            ImGui.EndDisabled();
            if (ImGui.BeginChild("##pieces", TabletAppTheme.Px(new Vector2(0, 140)), true))
                DrawPieceList();
            ImGui.EndChild();
            ImGui.TableNextColumn();
            if (layout.Pieces.Count > 0)
            {
                var piece = layout.Pieces[selected];
                ImGui.TextColored(TabletAppTheme.AccentHover,"Selected piece");
                ImGui.PushItemWidth(ImGui.GetContentRegionAvail().X * .72f);
                ImGui.DragFloat3("Move", ref piece.Position, .02f, -30, 30, "%.2f", ImGuiSliderFlags.AlwaysClamp);
                TabletAppTheme.Tooltip("Adjust position along X, Y and Z. Y sets the height.");
                ImGui.DragFloat3("Size", ref piece.Size, .01f, .01f, 20, "%.2f", ImGuiSliderFlags.AlwaysClamp);
                TabletAppTheme.Tooltip("Adjust the selected piece along each axis.");
                ImGui.DragFloat3("Rotate", ref piece.Rotation, 1, -360, 360, "%.0f", ImGuiSliderFlags.AlwaysClamp);
                TabletAppTheme.Tooltip("Rotate the selected piece around X, Y and Z in degrees.");
                if (piece.Import == null) ImGui.ColorEdit3("Tint", ref piece.Tint);
                ImGui.PopItemWidth();
                ImGui.BeginDisabled(layout.Pieces.Count >= StageModel.Limit);
                if (ImGui.Button("Duplicate"))
                {
                    var copy = piece.Copy();
                    copy.Schedule.Clear();
                    Add(copy);
                }
                TabletAppTheme.Tooltip("Copy the selected piece and its options at the same position.");
                ImGui.EndDisabled();
                Beside("Delete piece");
                if (ImGui.Button("Delete piece"))
                {
                    layout.Pieces.RemoveAt(selected);
                    selected = Math.Max(0, selected - 1);
                }
                TabletAppTheme.Tooltip("Remove this piece from the editable layout. The imported package stays in your library.");
            }
            if (!compact)
            {
                ImGui.TableNextColumn();
                DrawLiveView();
            }
            ImGui.EndTable();
            if (compact && ImGui.CollapsingHeader("Model preview")) DrawLiveView();
        }
        var conflict = layout.EffectConflict();
        if (conflict != null)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, EffectWarning);
            ImGui.TextWrapped(conflict);
            ImGui.PopStyleColor();
        }
        ImGui.BeginDisabled(layout.Pieces.Count == 0 || conflict != null || here == null ||
            (!layout.FollowMinion && layout.OriginTerritory != 0 && !layout.Matches(here)));
        if (ImGui.Button(incompatibleInstall ? "Repair stage from layout" : installed == null ? "Generate & install in Penumbra" : "Update applied mod")) Run(Apply);
        ImGui.EndDisabled();
        TabletAppTheme.Tooltip(conflict ?? (here == null ? "Wait for the venue to finish loading." :
            !layout.FollowMinion && layout.OriginTerritory != 0 && !layout.Matches(here) ? "Return to the linked venue or link the layout here first." :
            "Apply the current layout and options to your Penumbra collection. Save layout separately to keep your edits."));
        var paused = installed != null && pausedStages.Contains(installed.DirectoryName);
        Beside(paused ? "Cancel automatic return" : "Disable stage");
        ImGui.BeginDisabled(applied == Guid.Empty && !paused);
        if (ImGui.Button(paused ? "Cancel automatic return" : "Disable stage")) Run(Remove);
        TabletAppTheme.Tooltip(paused ? "Keep this stage off when you return to the venue." : "Turn off the installed stage without deleting the mod or layout.");
        ImGui.EndDisabled();
        ImGui.BeginDisabled(applied == Guid.Empty);
        Beside("Export stage PMP");
        ImGui.BeginDisabled(exportTask != null);
        if (ImGui.Button("Export stage PMP")) Run(ExportStageDialog);
        TabletAppTheme.Tooltip("Export the last applied stage with fixed placement. Use Shared layouts for automatic positioning.");
        ImGui.EndDisabled();
        ImGui.EndDisabled();
        if (!string.IsNullOrEmpty(status) && status != conflict) ImGui.TextWrapped(status);
        if (worldLock is { } active)
            ImGui.TextDisabled(FindHost(active.Campfire) == null
                ? $"Waiting for {(active.Campfire ? "Wanderer's Campfire" : "Plush Cushion")} to align the stage."
                : "Applied stage - World lock active");
        if (layout.Pieces.Count > 0 && layout.Pieces[selected].Import != null)
            DrawPackageOptions(layout.Pieces[selected]);
    }

    private void Add(Piece piece)
    {
        selected = layout.Pieces.Count;
        layout.Pieces.Add(piece);
    }

    private void SaveLayout()
    {
        if (layout.Pieces.Count > 0 && !layout.FollowMinion && layout.OriginTerritory == 0) CaptureOrigin();
        layout.DisplayName = currentSlot.Name;
        layout.Validate();
        StoreLayout(LayoutPath);
        baseline = JsonConvert.SerializeObject(layout);
        status = $"{currentSlot.Name} saved.";
    }

    private void StoreLayout(string path)
    {
        File.WriteAllText(path + ".tmp", JsonConvert.SerializeObject(layout, Formatting.Indented));
        File.Move(path + ".tmp", path, true);
    }

    private void LoadLayout() => LoadLayoutFile(LayoutPath, currentSlot.Name);

    private void LoadLayoutFile(string path, string label)
    {
        if (!File.Exists(path)) { status = "This layout has not been saved yet."; return; }
        var loaded = JsonConvert.DeserializeObject<Layout>(File.ReadAllText(path)) ?? throw new InvalidDataException();
        loaded.Validate();
        RestorePackages(loaded);
        layout = loaded;
        if (path != LastAppliedPath) baseline = JsonConvert.SerializeObject(layout);
        selected = 0;
        anchor = null;
        status = $"{label} loaded.";
        ResetTransform();
        editingWorld = false;
        drag = null;
        undo = null;
        UpdateAnchor();
    }

    private void RedrawHost(Host host)
    {
        try { new RedrawObject(S.PluginInterface).Invoke(host.Index, RedrawType.Redraw); }
        catch (Exception ex)
        {
            status = "Redraw unavailable. Resummon the minion to refresh the stage.";
            S.Log.Warning(ex, "Venue Studio minion redraw failed.");
        }
    }

    private void QueueStageRedraw(bool campfire, Guid collection, WorldLock? tracker)
    {
        NextFrame("Refreshing the stage minion...", () =>
        {
            if (collection != applied || snapshot?.Matches(here) != true || tracker != worldLock) return;
            if (FindHost(campfire) is not { } host) return;
            // If a new pose still needs alignment, only redraw the final result.
            if (automaticPlacement && tracker != null && !tracker.Aligned(host.Pose)) return;
            refreshAt = 0;
            RedrawHost(host);
        });
    }

    private long retryAlignment;
    private int alignmentFailures;

    private void RefreshWorldLock()
    {
        if (worldLock is not { } active || installed == null || snapshot == null) return;
        var host = FindHost(active.Campfire);
        var now = Environment.TickCount64;
        if (!active.Ready(host?.Pose,now) || host is not { } current || snapshot.WorldOrigin is not { } origin) return;
        var mod = installed;
        var collection = applied;
        var pose = current.Pose;
        var token = lifetime.Token;
        bool Current()
        {
            if (active != worldLock || installed != mod || applied != collection || snapshot?.Matches(here) != true) return false;
            var (valid,_,actual) = new GetCollectionForObject(S.PluginInterface).Invoke(0);
            return valid && actual.Id == collection;
        }
        void Failed(Exception ex)
        {
            if (active != worldLock) return;
            if (ex is IOException && ++alignmentFailures <= 3)
            {
                retryAlignment = Environment.TickCount64 + 1000;
                S.Log.Warning(ex,"Venue Studio will retry alignment after the manifest update.");
                return;
            }
            worldLock = null;
            status = $"World lock paused. Update the applied mod to retry. {ex.Message}";
            S.Log.Warning(ex,"Venue Studio could not realign the stage.");
        }
        Prepare("Aligning the stage...", () =>
        {
            var publish = mod.PrepareAlignment(origin,pose,token);
            return () =>
            {
                if (!Current() || FindHost(active.Campfire) is not { } matched || !pose.Near(matched.Pose)) return;
                Prepare("Publishing aligned models...", () =>
                {
                    publish();
                    return () =>
                    {
                        if (!Current()) return;
                        ReloadManaged(mod,collection,controls);
                        active.Updated(pose,Environment.TickCount64);
                        alignmentFailures = 0;
                        status = "Stage aligned to the saved world preview.";
                        S.Log.Information($"Venue Studio aligned minion {matched.Index} at {pose.Position}, heading {pose.Heading:F3}.");
                        QueueStageRedraw(active.Campfire,collection,active);
                    };
                });
                preparationFailure = Failed;
            };
        });
        preparationFailure = Failed;
    }
}
