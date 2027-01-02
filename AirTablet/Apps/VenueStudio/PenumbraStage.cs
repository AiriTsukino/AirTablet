using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;
using S = AirTablet.DalamudServices;

namespace VenueStudio;

internal sealed partial class AirTabletModule
{
    private StageMod? installed;
    private Layout? snapshot;
    private StageOption[] controls = [];
    private Guid watching;
    private long nextPoll;
    private bool hasStage;
    private bool incompatibleInstall;
    private string SnapshotPath => Path.Combine(root, $"installed-{watching:N}.json");

    private static void Check(PenumbraApiEc result)
    {
        if (result is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
            throw new InvalidOperationException($"Penumbra returned {result}. Check the stage in Mods and try again.");
    }

    private void ReloadManaged(StageMod mod, Guid collection, StageOption[] options)
    {
        var pi = S.PluginInterface;
        try { Check(new ReloadMod(pi).Invoke(mod.DirectoryName, "")); }
        catch (Exception ex) when (ex.GetBaseException() is NullReferenceException &&
            ex.GetBaseException().StackTrace?.Contains("CollectionStorage.OnModPathChange") == true)
        {
            // Penumbra can throw from its collection notification after replacing
            // the in-memory manifest. Only reactivate a verified managed stage.
            S.Log.Warning(ex, "Checking Penumbra stage settings after a failed collection notification.");
            var current = new GetCurrentModSettings(pi).Invoke(collection,mod.DirectoryName,"",true);
            if (current.Item1 != PenumbraApiEc.Success || current.Item2 is not { } state ||
                !state.Item1 || options.Any(g => (g.Multi || g.Choices.Length > 1) && !state.Item3.ContainsKey(g.Name)))
            {
                incompatibleInstall = true;
                worldLock = null;
                throw new InvalidOperationException("Penumbra could not reload this stage. Generate it again to create a fresh entry.",ex);
            }
            var set = new TrySetMod(pi);
            Check(set.Invoke(collection,mod.DirectoryName,false,""));
            Check(set.Invoke(collection,mod.DirectoryName,true,""));
        }
    }

    private static Layout Clone(Layout source) => new()
    {
        InstallRevision = source.InstallRevision, Campfire = source.Campfire, FollowMinion = source.FollowMinion,
        Venue = source.Venue, DisplayName = source.DisplayName, WorldOrigin = source.WorldOrigin, OriginTerritory = source.OriginTerritory,
        Pieces = source.Pieces.Select(p => p.Copy()).ToList(),
    };

    private void ResetStage()
    {
        ResetMinion();
        applied = watching = Guid.Empty;
        installed = null;
        incompatibleInstall = false;
        worldLock = null;
        snapshot = null;
        controls = [];
        alignmentFailures = 0;
        retryAlignment = 0;
        nextPoll = 0;
    }

    private void SaveSnapshot(Layout stage)
    {
        snapshot = stage;
        var json = JsonConvert.SerializeObject(stage, Formatting.Indented);
        foreach (var file in new[] { SnapshotPath, LastAppliedPath })
        {
            File.WriteAllText(file + ".tmp", json);
            File.Move(file + ".tmp", file, true);
        }
    }

    private Func<string,byte[]> GameFileReader(CancellationToken token)
    {
        var framework = S.Framework;
        return key =>
        {
            token.ThrowIfCancellationRequested();
            return framework.RunOnFrameworkThread(() =>
            {
                token.ThrowIfCancellationRequested();
                return S.DataManager.GetFile(key)?.Data ?? throw new InvalidDataException($"Missing game resource: {key}");
            }).WaitAsync(token).GetAwaiter().GetResult();
        };
    }

    private void RestoreStage(StageMod mod, Layout stage, Action finish)
    {
        var collection = watching;
        var pose = automaticPlacement ? FindHost(stage.Campfire)?.Pose ?? mod.Baked : mod.Baked;
        var groups = controls.Select(group => group with { }).ToArray();
        var token = lifetime.Token;
        var read = GameFileReader(token);
        bool Current()
        {
            if (watching != collection || installed != mod || !stage.Matches(here)) return false;
            var (ok,_,active) = new GetCollectionForObject(S.PluginInterface).Invoke(0);
            return ok && active.Id == collection;
        }
        void Failed(Exception error)
        {
            nextPoll = Environment.TickCount64 + 10000;
            status = error.Message;
            S.Log.Warning(error,"Venue Studio stage restoration failed.");
        }
        Prepare("Restoring stage assets...", () =>
        {
            var publish = mod.PrepareBuild(stage,groups,pose,LibraryPath,read,token);
            return () =>
            {
                if (!Current()) return;
                Prepare("Publishing restored stage...", () =>
                {
                    var tracker = publish();
                    return () =>
                    {
                        if (!Current()) return;
                        ReloadManaged(mod,collection,groups);
                        controls = groups;
                        worldLock = tracker;
                        alignmentFailures = 0;
                        retryAlignment = 0;
                        finish();
                    };
                });
                preparationFailure = Failed;
            };
        });
        preparationFailure = Failed;
    }

    private void Apply()
    {
        var pi = S.PluginInterface;
        var (valid, _, collection) = new GetCollectionForObject(pi).Invoke(0);
        if (!valid || collection.Id == Guid.Empty) throw new InvalidOperationException("Enable Penumbra and select a character collection.");
        if (selectedShare != null) SelectShare(null);
        CaptureOrigin();
        layout.Validate();
        if (layout.EffectConflict() is { } conflict) throw new InvalidOperationException(conflict);
        var stage = Clone(layout);
        // A mobile installation uses the current venue without erasing the
        // editable layout's previous world pin when tracking is toggled.
        if (stage.FollowMinion)
        {
            stage.Venue = here;
            stage.OriginTerritory = here!.Territory;
            stage.WorldOrigin = null;
        }
        var packages = new Dictionary<Guid,PmpGroup[]>(groupCache);
        var modRoot = new GetModDirectory(pi).Invoke();
        var save = Path.Combine(root, $"installed-{collection.Id:N}.json");
        var revision = watching == collection.Id ? snapshot?.InstallRevision : null;
        var pose = automaticPlacement && stage.Matches(here) ? FindHost(stage.Campfire)?.Pose : null;
        var owner = character;
        var token = lifetime.Token;
        var read = GameFileReader(token);
        Prepare("Building stage assets...", () =>
        {
            var groups = StageOption.Create(stage, id => packages[id]);
            var prior = revision;
            if (prior == null && File.Exists(save))
                prior = JsonConvert.DeserializeObject<Layout>(File.ReadAllText(save))?.InstallRevision;
            stage.InstallRevision = StageMod.FindRevision(modRoot,collection.Id,prior);
            var mod = new StageMod(modRoot,collection.Id,true,stage.InstallRevision);
            var schemaChanged = !mod.Matches(groups);
            var publish = mod.PrepareBuild(stage,groups,pose,LibraryPath,read,token);
            void CheckTarget()
            {
                var (ok,_,active) = new GetCollectionForObject(pi).Invoke(0);
                if (!ok || active.Id != collection.Id || character != owner || !stage.Matches(here) ||
                    !string.Equals(modRoot,new GetModDirectory(pi).Invoke(),StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The character, venue or Penumbra collection changed. Apply the layout again.");
            }
            return () =>
            {
                CheckTarget();
                // Renaming dozens of files can itself exceed a frame on slower disks.
                // Keep the switch together, then reload Penumbra on a later tick.
                Prepare("Publishing stage files...", () =>
                {
                    var tracker = publish();
                    return () =>
                    {
                        CheckTarget();
                        FinishApply(mod,stage,groups,collection.Id,collection.Name,schemaChanged,tracker);
                    };
                });
            };
        });
    }

    private void FinishApply(StageMod mod, Layout stage, StageOption[] groups, Guid collectionId,
        string collectionName, bool schemaChanged, WorldLock? tracker)
    {
        var pi = S.PluginInterface;
        var dir = mod.DirectoryName;
        var first = new GetModPath(pi).Invoke(dir, "").Item1 == PenumbraApiEc.ModMissing;
        var warning = "";
        if (first)
        {
            Check(new AddMod(pi).Invoke(dir));
            Check(new GetModPath(pi).Invoke(dir, "").Item1);
            try
            {
                var folder = ((string?)JObject.Parse(new GetConfiguration(pi).Invoke())["DefaultImportFolder"])?.Trim('/');
                if (!string.IsNullOrWhiteSpace(folder))
                    Check(new SetModPath(pi).Invoke(dir, folder + "/" + mod.Name, ""));
            }
            catch (Exception ex)
            {
                warning = " Could not set the default import folder. Search for AirTablet Venue Studio.";
                S.Log.Warning(ex, "Could not sort the installed stage.");
            }
            Check(new TrySetModPriority(pi).Invoke(collectionId, dir, 8901, ""));
        }
        else
        {
            // Suspend the entry while Penumbra reindexes a changed group list.
            // Reapply every selection by name before enabling it again.
            if (schemaChanged) Check(new TrySetMod(pi).Invoke(collectionId,dir,false,""));
            ReloadManaged(mod,collectionId,groups);
        }

        var set = new TrySetModSettings(pi);
        var current = new GetCurrentModSettings(pi).Invoke(collectionId,dir,"",true);
        foreach (var group in groups)
        {
            if (!group.Multi && group.Choices.Length <= 1) continue;
            var desired = group.Selected(group.Default);
            if (current.Item1 == PenumbraApiEc.Success && current.Item2 is { } settings &&
                settings.Item3.TryGetValue(group.Name,out var actual) &&
                actual.Count == desired.Length && actual.SequenceEqual(desired)) continue;
            Check(set.Invoke(collectionId,dir,group.Name,desired,""));
        }
        Check(new TrySetMod(pi).Invoke(collectionId, dir, true, ""));
        SetPaused(dir,false);
        incompatibleInstall = false;
        hasStage = true;
        ResetMinion();
        lastChecked = null;
        applied = watching = collectionId;
        installed = mod;
        controls = groups;
        alignmentFailures = 0;
        retryAlignment = 0;
        worldLock = tracker;
        SaveSnapshot(stage);
        status = $"{mod.Name} enabled in {collectionName}." + warning;
        var shared = groups.Where(g => g.NeedsStudio).Select(g => g.Name).ToArray();
        if (shared.Length != 0) status += " Shared shapes requiring Venue Studio: " + string.Join(", ", shared);
        if (FindHost(stage.Campfire) != null) QueueStageRedraw(stage.Campfire,collectionId,tracker);
        else status += " Summon the selected minion to see the stage.";
    }

    private void SyncStage()
    {
        var pi = S.PluginInterface;
        var (valid, _, collection) = new GetCollectionForObject(pi).Invoke(0);
        if (!valid || collection.Id == Guid.Empty) { ResetStage(); nextPoll = Environment.TickCount64 + 1500; return; }
        if (watching != collection.Id)
        {
            ResetStage();
            watching = collection.Id;
        }
        if (installed == null)
        {
            if (!File.Exists(SnapshotPath)) return;
            var modRoot = new GetModDirectory(pi).Invoke();
            var file = SnapshotPath;
            var id = watching;
            Prepare("Reading saved stage...", () =>
            {
                var saved = JsonConvert.DeserializeObject<Layout>(File.ReadAllText(file)) ?? throw new InvalidDataException();
                saved.Validate();
                if (!Directory.Exists(Path.Combine(modRoot,StageMod.Identifier(id,saved.InstallRevision))))
                    return () => nextPoll = Environment.TickCount64 + 5000;
                var groups = StageOption.Create(saved, key =>
                {
                    using var package = new PmpPackage(LibraryPath(key));
                    return package.Groups;
                });
                var loaded = new StageMod(modRoot,id,false,saved.InstallRevision);
                var incompatible = !loaded.Matches(groups);
                return () =>
                {
                    if (watching != id) return;
                    snapshot = saved;
                    installed = loaded;
                    controls = groups;
                    incompatibleInstall = incompatible;
                    if (incompatible) status = "Installed options have changed. Repair the stage from your saved layout before summoning.";
                    nextPoll = 0;
                };
            });
            preparationFailure = ex =>
            {
                nextPoll = Environment.TickCount64 + 10000;
                status = ex.Message;
                S.Log.Warning(ex,"Venue Studio could not read the installed stage.");
            };
            return;
        }
        var mod = installed;
        var result = new GetCurrentModSettings(pi).Invoke(watching, mod.DirectoryName, "", true);
        if (result.Item1 != PenumbraApiEc.Success || result.Item2 is not { } settings)
        {
            applied = Guid.Empty;
            worldLock = null;
            if (result.Item1 == PenumbraApiEc.ModMissing) installed = null;
            return;
        }

        var old = snapshot!;
        if (!old.Matches(here))
        {
            if (settings.Item1) PauseStage();
            return;
        }
        if (incompatibleInstall) return;
        var returning = pausedStages.Contains(mod.DirectoryName);
        if (!settings.Item1 && !returning)
        {
            applied = Guid.Empty;
            worldLock = null;
            return;
        }
        var values = settings.Item3;
        if (controls.Any(g => (g.Multi || g.Choices.Length > 1) && !values.ContainsKey(g.Name)))
        {
            incompatibleInstall = true;
            worldLock = null;
            status = "Penumbra has different options. Generate the selected layout to repair the stage.";
            return;
        }
        var scheduled = ScheduledValues(old,values,DateTime.Now);
        var resume = applied == Guid.Empty;
        var rebuild = resume;
        Layout? changed = null;
        foreach (var group in controls)
        {
            var planned = scheduled != null && scheduled.ContainsKey(group.Name);
            var value = planned ? scheduled![group.Name] : group.Read(values);
            if (!planned && value == group.Value(old)) continue;
            rebuild |= group.NeedsStudio;
            changed ??= Clone(old);
            changed.Pieces[group.PieceIndex].Import!.Settings[group.GroupIndex] = value;
        }
        if (!rebuild && changed == null) return;
        var edits = new List<(int Index, Piece Piece)>();
        if (changed != null)
        {
            for (var i = 0; i < changed.Pieces.Count; i++)
            {
                if (changed.Pieces[i].Import is not { } item) continue;
                var before = old.Pieces[i].Import!.Settings;
                if (before.SequenceEqual(item.Settings)) continue;
                using var package = new PmpPackage(LibraryPath(item.Package));
                package.Configure(changed.Pieces[i], item.Settings, changed.Campfire, false);
                if (layout.Pieces.Count != old.Pieces.Count || layout.Pieces[i].Import?.Package != item.Package) continue;
                var edit = layout.Pieces[i].Copy();
                var merged = edit.Import!.Settings;
                for (var j = 0; j < before.Length; j++)
                    if (before[j] != item.Settings[j]) merged[j] = item.Settings[j];
                package.Configure(edit, merged, layout.Campfire, false);
                edits.Add((i, edit));
            }
            // Validate the entire set of package selections before writing to Penumbra.
            if (scheduled != null)
            {
                var set = new TrySetModSettings(pi);
                foreach (var group in controls)
                    if (scheduled.TryGetValue(group.Name, out var choice))
                        Check(set.Invoke(watching,mod.DirectoryName,group.Name,group.Selected(choice),""));
            }
        }

        void Finish()
        {
            if (changed != null)
            {
                SaveSnapshot(changed);
                foreach (var edit in edits) layout.Pieces[edit.Index] = edit.Piece;
                status = "Updated the stage from Penumbra.";
            }
            if (returning)
            {
                Check(new TrySetMod(pi).Invoke(watching,mod.DirectoryName,true,""));
                SetPaused(mod.DirectoryName,false);
                status = "Stage restored at the saved venue.";
            }
            applied = watching;
            if (scheduled != null) RefreshScheduledStage(old.Campfire,scheduled.Count);
            else if (FindHost(old.Campfire) != null) QueueStageRedraw(old.Campfire,watching,worldLock);
        }
        if (rebuild) RestoreStage(mod,changed ?? old,Finish);
        else Finish();
    }

    private readonly HashSet<string> pausedStages = [];

    private void SetPaused(string name, bool paused)
    {
        if (paused == pausedStages.Contains(name)) return;
        var path = Path.Combine(root,"paused-stages.json");
        if (paused) pausedStages.Add(name);
        else pausedStages.Remove(name);
        File.WriteAllText(path+".tmp",JsonConvert.SerializeObject(pausedStages));
        File.Move(path+".tmp",path,true);
    }

    private void PauseStage()
    {
        if (installed == null || watching == Guid.Empty) return;
        var name = installed.DirectoryName;
        Check(new TrySetMod(S.PluginInterface).Invoke(watching,name,false,""));
        if (snapshot?.Venue != null) SetPaused(name,true);
        applied = Guid.Empty;
        worldLock = null;
        status = snapshot?.Venue == null
            ? "Stage paused. Link your saved layout to its original venue and update the mod."
            : "Stage paused until you return to the saved venue.";
    }

    private void Remove()
    {
        if (installed == null) return;
        SetPaused(installed.DirectoryName,false);
        if (applied == Guid.Empty) { status = "Automatic return cancelled."; return; }
        Check(new TrySetMod(S.PluginInterface).Invoke(applied, installed.DirectoryName, false, ""));
        applied = Guid.Empty;
        worldLock = null;
        status = "Stage disabled. It remains in Penumbra.";
        if (snapshot != null && FindHost(snapshot.Campfire) is { } host) RedrawHost(host);
    }
}
