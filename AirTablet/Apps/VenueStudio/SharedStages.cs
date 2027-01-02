using AirTablet.UI;
using Dalamud.Bindings.ImGui;
using Newtonsoft.Json;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;
using S = AirTablet.DalamudServices;

namespace VenueStudio;

internal sealed partial class AirTabletModule
{
    private const string SharedTag = "AirTablet.VenueStudio.Shared";
    private const int SharedPriority = 100000;
    private readonly List<SharedLayout> shares = [];
    private SharedLayout? selectedShare;
    private (Guid Collection,string Directory)? pausedShare;
    private string shareStatus = "";
    private long shareCheck;
    private Guid overlayCollection;
    private string? shareDirectory, shareSettings;
    private Dictionary<string,byte[]>? sharedFiles;
    private WorldLock? shareLock;
    private bool nextBank;
    private string ShareRoot => Path.Combine(root,"Shared");

    private void LoadShares()
    {
        if (!Directory.Exists(ShareRoot)) return;
        foreach (var file in Directory.EnumerateFiles(ShareRoot,"*.venue.json"))
            try { shares.Add(SharedLayout.Load(file)); }
            catch (Exception ex) { S.Log.Warning(ex,"Could not open a shared Venue Studio layout."); }
    }

    private void DrawShares()
    {
        ImGui.TextWrapped("Export the applied world-locked stage. Send both files together. The recipient installs and enables the PMP in Penumbra, imports the matching .venue.json here and selects it before summoning.");
        ImGui.BeginDisabled(applied == Guid.Empty || snapshot?.WorldOrigin == null || exportTask != null);
        if (ImGui.Button("Export layout + PMP")) Run(() => ExportStageDialog(true));
        TabletAppTheme.Tooltip("Save the applied world-locked stage as a PMP and a matching .venue.json file. Send both files together.");
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Import layout")) dialogs.OpenFileDialog("Import .venue.json", ".json", (bool ok,List<string> paths) =>
        {
            if (!ok || paths.Count != 1) return;
            Run(() =>
            {
                var preset = SharedLayout.Load(paths[0]);
                Directory.CreateDirectory(ShareRoot);
                var file = Path.Combine(ShareRoot,$"{preset.Id:N}.venue.json");
                File.WriteAllText(file,JsonConvert.SerializeObject(preset));
                shares.RemoveAll(x => x.Id == preset.Id);
                shares.Add(preset);
                SelectShare(preset);
            });
        },1,Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),true);
        TabletAppTheme.Tooltip("Open the .venue.json file that came with your installed PMP.");
        if (ImGui.BeginCombo("Active shared layout", selectedShare?.ModName ?? "None"))
        {
            if (ImGui.Selectable("None",selectedShare == null)) Run(() => SelectShare(null));
            foreach (var share in shares)
                if (ImGui.Selectable(share.ModName,selectedShare == share)) Run(() => SelectShare(share));
            ImGui.EndCombo();
        }
        TabletAppTheme.Tooltip("Choose the layout that matches the installed PMP. Select None to stop alignment.");
        if (selectedShare is { } chosen)
        {
            ImGui.TextWrapped($"{chosen.Pieces} pieces · {chosen.HostName} · Territory {chosen.Territory}");
            ImGui.TextWrapped(shareStatus);
            if (chosen.Venue == null && here?.Territory == chosen.Territory &&
                ImGui.Button("Link shared layout to this venue"))
                Run(() =>
                {
                    var linked = chosen with { Venue = here };
                    var path = Path.Combine(ShareRoot,$"{chosen.Id:N}.venue.json");
                    File.WriteAllText(path+".tmp",JsonConvert.SerializeObject(linked));
                    File.Move(path+".tmp",path,true);
                    shares[shares.IndexOf(chosen)] = linked;
                    selectedShare = linked;
                    shareCheck = 0;
                });
            if (ImGui.Button("Stop shared alignment")) Run(() => SelectShare(null));
            TabletAppTheme.Tooltip("Stop positioning this layout. Disable the shared PMP in Penumbra to hide it.");
            ImGui.SameLine();
            if (ImGui.Button("Check installed PMP")) Run(() => SelectShare(chosen));
            TabletAppTheme.Tooltip("Find the matching mod again after installing or enabling it in Penumbra.");
        }
        ImGui.TextWrapped("While selected, a linked layout pauses its matching PMP outside the venue. Standalone Penumbra mods cannot check your location.");
    }

    private void ClearShare()
    {
        if (overlayCollection != Guid.Empty)
        {
            var result = new RemoveTemporaryMod(S.PluginInterface).Invoke(SharedTag,overlayCollection,SharedPriority);
            if (result is not (PenumbraApiEc.CollectionMissing or PenumbraApiEc.ModMissing)) Check(result);
            overlayCollection = Guid.Empty;
            if (S.Framework.IsInFrameworkUpdateThread && selectedShare != null && FindHost(selectedShare.Campfire) is { } host) RedrawHost(host);
        }
        shareDirectory = shareSettings = null;
        sharedFiles = null;
        shareLock = null;
    }

    private void PauseShare()
    {
        if (sharedCollection != Guid.Empty && shareDirectory != null && sharedFiles != null)
        {
            Check(new TrySetMod(S.PluginInterface).Invoke(sharedCollection,shareDirectory,false,""));
            pausedShare = (sharedCollection,shareDirectory);
        }
        ClearShare();
    }

    private void SelectShare(SharedLayout? preset)
    {
        ClearShare();
        if (preset?.Id != selectedShare?.Id) pausedShare = null;
        selectedShare = preset;
        shareStatus = "Checking Penumbra...";
        shareCheck = 0;
    }

    private void TickShare()
    {
        if (selectedShare is not { } preset) return;
        var now = Environment.TickCount64;
        try
        {
            if (now >= shareCheck)
            {
                shareCheck = now + 1200;
                bool outside = here == null || here != preset.Venue || territory != preset.Territory;
                if (outside && sharedFiles != null) PauseShare();
                var pi = S.PluginInterface;
                var (valid,_,collection) = new GetCollectionForObject(pi).Invoke(0);
                if (!valid || collection.Id == Guid.Empty) { ClearShare(); return; }
                if (overlayCollection != Guid.Empty && overlayCollection != collection.Id) ClearShare();
                if (shareDirectory == null)
                {
                    using var catalog = new GetModListAdapter(pi).Invoke();
                    foreach (var mod in catalog)
                    {
                        if (!string.Equals(mod.Name,preset.ModName,StringComparison.OrdinalIgnoreCase)) continue;
                        if (Path.GetFileName(mod.Identifier) != mod.Identifier || mod.Identifier is "." or "..") continue;
                        shareDirectory = mod.Identifier;
                        break;
                    }
                }
                if (shareDirectory == null)
                {
                    shareStatus = $"Install {preset.ModName} in Penumbra.";
                    shareCheck = now + 4000;
                    return;
                }
                var result = new GetCurrentModSettings(pi).Invoke(collection.Id,shareDirectory,"",false);
                if (outside || applied != Guid.Empty)
                {
                    if (result.Item1 == PenumbraApiEc.Success && result.Item2 is { Item1: true })
                    {
                        // Verify the share ID in the manifest before changing a matching display name.
                        var path = Path.Combine(new GetModDirectory(pi).Invoke(),shareDirectory);
                        preset.VerifyMarker(path);
                        Check(new TrySetMod(pi).Invoke(collection.Id,shareDirectory,false,""));
                        pausedShare = (collection.Id,shareDirectory);
                    }
                    ClearShare();
                    shareStatus = applied != Guid.Empty ? "Disable your own stage in Placeables first." :
                        preset.Venue == null ? "Enter the intended venue to link this shared layout." : "Waiting for the saved venue.";
                    return;
                }
                var returning = pausedShare == (collection.Id,shareDirectory);
                if (result.Item1 != PenumbraApiEc.Success || result.Item2 is not { } settings || (!settings.Item1 && !returning))
                {
                    ClearShare();
                    shareStatus = $"Enable {preset.ModName} for this character.";
                    return;
                }
                var key = JsonConvert.SerializeObject(settings.Item3);
                if (shareSettings != key || sharedFiles == null)
                {
                    var path = Path.Combine(new GetModDirectory(pi).Invoke(),shareDirectory);
                    var choices = settings.Item3.ToDictionary(pair => pair.Key,pair => pair.Value.ToList());
                    Prepare("Reading shared stage...", () =>
                    {
                        var assets = preset.ReadAssets(path,choices);
                        return () =>
                        {
                            if (selectedShare != preset || here != preset.Venue || applied != Guid.Empty) return;
                            if (assets.Count == 0)
                            {
                                ClearShare();
                                shareStatus = "The stage effect is off in Penumbra.";
                                return;
                            }
                            sharedFiles = assets;
                            shareSettings = key;
                            shareLock = new WorldLock(preset.Origin,preset.Campfire,[],null);
                            // Verify the live selection again before activation or alignment.
                            shareCheck = 0;
                        };
                    });
                    preparationFailure = SharedFailure;
                    return;
                }
                sharedCollection = collection.Id;
                if (returning)
                {
                    Check(new TrySetMod(pi).Invoke(collection.Id,shareDirectory,true,""));
                    pausedShare = null;
                }
            }
            if (shareLock == null || sharedFiles == null) return;
            var current = FindHost(preset.Campfire);
            if (current == null) shareStatus = $"PMP detected. Summon {preset.HostName}.";
            else if (overlayCollection != Guid.Empty) shareStatus = "PMP detected. Shared alignment active.";
            else shareStatus = "PMP detected. Waiting for the minion to settle.";
            if (!shareLock.Ready(current?.Pose,now) || current is not { } matched) return;
            var tracker = shareLock;
            var source = sharedFiles;
            var collectionId = sharedCollection;
            var pose = matched.Pose;
            var directory = Path.Combine(ShareRoot,nextBank ? "a" : "b");
            var token = lifetime.Token;
            Prepare("Aligning the shared stage...", () =>
            {
                Directory.CreateDirectory(directory);
                var files = new Dictionary<string,string>();
                foreach (var (key,bytes) in source)
                {
                    token.ThrowIfCancellationRequested();
                    var model = key == preset.Model;
                    var aligned = model ? preset.Origin.Align(bytes,pose) : EffectPlacement.Align(bytes,preset.Origin,pose);
                    var file = Path.Combine(directory,model ? "shared.mdl" : "shared.avfx");
                    File.WriteAllBytes(file,aligned);
                    files.Add(key,file);
                }
                return () =>
                {
                    if (shareLock != tracker || selectedShare != preset || here != preset.Venue ||
                        sharedCollection != collectionId || FindHost(preset.Campfire) is not { } host || !pose.Near(host.Pose)) return;
                    var (valid,_,active) = new GetCollectionForObject(S.PluginInterface).Invoke(0);
                    if (!valid || active.Id != collectionId) { shareCheck = 0; return; }
                    Check(new AddTemporaryMod(S.PluginInterface).Invoke(SharedTag,collectionId,files,"",SharedPriority));
                    overlayCollection = collectionId;
                    nextBank = !nextBank;
                    tracker.Updated(pose,Environment.TickCount64);
                    shareStatus = "PMP detected. Aligned to the shared layout.";
                    NextFrame("Refreshing the shared stage...", () =>
                    {
                        if (shareLock == tracker && overlayCollection == collectionId &&
                            FindHost(preset.Campfire) is { } ready && tracker.Aligned(ready.Pose)) RedrawHost(ready);
                    });
                };
            });
            preparationFailure = SharedFailure;
        }
        catch (Exception ex) { SharedFailure(ex); }
    }

    private void SharedFailure(Exception ex)
    {
        shareCheck = Environment.TickCount64 + 5000;
        if (shareStatus != ex.Message) S.Log.Warning(ex,"Shared Venue Studio alignment failed.");
        shareStatus = ex.Message;
        Run(ClearShare);
    }
    private Guid sharedCollection;
}
