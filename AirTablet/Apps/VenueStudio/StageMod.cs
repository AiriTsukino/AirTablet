using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VenueStudio;

internal sealed class StageMod
{
    public readonly string DirectoryName;
    public readonly string Name;
    private readonly string folder;
    public Dictionary<string,byte[]> GameFiles { get; private set; } = [];
    private string Meta => Path.Combine(folder, "meta.json");
    private JObject? Unified()
    {
        if (!File.Exists(Meta)) return null;
        var data = JObject.Parse(File.ReadAllText(Meta));
        if ((int?)data["FileVersion"] is null or <= 3) return null;
        if ((int?)data["FileVersion"] != 4 || data["DefaultData"] is not JObject || data["Groups"] is not JArray)
            throw new InvalidDataException("Unrecognized Penumbra manifest. Stage left unchanged.");
        return data;
    }

    private string Defaults => Path.Combine(folder, "default_mod.json");
    private string Marker => Path.Combine(folder, ".airtablet-stage");

    public static string Identifier(Guid collection, Guid revision = default) =>
        $"AirTablet_VenueStudio_{collection:N}" + (revision == Guid.Empty ? "" : $"_{revision:N}");

    public static Guid FindRevision(string root, Guid collection, Guid? preferred)
    {
        var prefix = Identifier(collection);
        if (preferred is { } known && Directory.Exists(Path.Combine(root,Identifier(collection,known))))
            return known; // Constructor verifies ownership before any write.
        foreach (var path in Directory.EnumerateDirectories(root,prefix+"*").OrderByDescending(Directory.GetLastWriteTimeUtc))
        {
            var name = Path.GetFileName(path);
            var revision = Guid.Empty;
            if (name != prefix && (!name.StartsWith(prefix+"_",StringComparison.Ordinal) ||
                !Guid.TryParseExact(name[(prefix.Length+1)..],"N",out revision))) continue;
            var marker = Path.Combine(path,".airtablet-stage");
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) || !File.Exists(marker) ||
                File.GetAttributes(marker).HasFlag(FileAttributes.ReparsePoint) || File.ReadAllText(marker) != name) continue;
            return revision;
        }
        return Guid.Empty;
    }

    public bool Matches(StageOption[] groups)
    {
        var current = Unified()?["Groups"] is JArray list ? list.Cast<JObject>().ToArray()
            : Directory.GetFiles(folder,"group_*.json").OrderBy(x => x,StringComparer.OrdinalIgnoreCase)
                .Select(file => JObject.Parse(File.ReadAllText(file))).ToArray();
        if (current.Length != groups.Length) return false;
        for (int i = 0; i < groups.Length; i++)
        {
            var expected = groups[i];
            var actual = current[i];
            if ((string?)actual["Name"] != expected.Name ||
                (string?)actual["Type"] != (expected.Multi ? "Multi" : "Single") ||
                actual["Options"] is not JArray options ||
                !options.Select(o => (string?)o["Name"]).SequenceEqual(expected.Choices)) return false;
        }
        return true;
    }

    public StageMod(string root, Guid collection, bool create, Guid revision = default)
    {
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root))
            throw new InvalidOperationException("Set a mod directory in Penumbra first.");
        DirectoryName = Identifier(collection, revision);
        Name = $"AirTablet Venue Studio ({(revision == Guid.Empty ? collection : revision).ToString("N")[..6]})";
        folder = Path.Combine(root, DirectoryName);
        if (create && !Directory.Exists(folder))
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Marker, DirectoryName);
        }
        EnsureOwner();
        var saved = Path.Combine(folder, ".airtablet-pose");
        if (File.Exists(saved)) Baked = JObject.Parse(File.ReadAllText(saved))["Pose"]?.ToObject<StagePose?>();
    }

    private void EnsureOwner()
    {
        if (!File.Exists(Marker) || File.GetAttributes(Marker).HasFlag(FileAttributes.ReparsePoint) || File.ReadAllText(Marker) != DirectoryName ||
            File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("Venue Studio cannot find its managed mod. Generate it again or check the Penumbra directory.");
    }

    public WorldLock? Build(Layout stage, StageOption[]? groups, StagePose? host,
        Func<Guid,string> library, Func<string,byte[]> gameFile)
        => PrepareBuild(stage,groups,host,library,gameFile,CancellationToken.None)();

    // Prepare the inactive bank first. Only switch manifests after the caller has
    // rechecked the active collection, character and venue on the game thread.
    public Func<WorldLock?> PrepareBuild(Layout stage, StageOption[]? groups, StagePose? host,
        Func<Guid,string> library, Func<string,byte[]> gameFile, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        EnsureOwner();
        var unified = Unified();
        var previous = unified?["DefaultData"] ?? (File.Exists(Defaults) ? JObject.Parse(File.ReadAllText(Defaults)) : null);
        var current = (previous?["Files"] as JObject)?.Properties().Select(p => (string?)p.Value)
            .FirstOrDefault(name => name?.StartsWith("aligned-", StringComparison.Ordinal) == false);
        var bank = current?.StartsWith("a", StringComparison.Ordinal) == true ? "b" : "a";
        var assets = Directory.CreateDirectory(Path.Combine(folder, bank));
        if (assets.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Invalid mod asset directory.");
        var models = new Dictionary<string,byte[]>();
        StagePose? baked = !stage.FollowMinion ? host ?? stage.WorldOrigin : null;
        var gameFiles = new Dictionary<string,byte[]>();
        var pendingEffects = new Dictionary<string,byte[]>();
        var scene = new PmpScene(key => gameFiles[key] = gameFile(key), (name, bytes) =>
        {
            token.ThrowIfCancellationRequested();
            if (name.EndsWith(".mdl", StringComparison.Ordinal) && !stage.FollowMinion && stage.WorldOrigin is { } origin)
            {
                models.Add(name, bytes);
                if (host is { } pose) bytes = origin.Align(bytes, pose);
            }
            if (name.EndsWith(".avfx") && !stage.FollowMinion && stage.WorldOrigin != null)
                pendingEffects.Add(name, bytes);
            else File.WriteAllBytes(Path.Combine(assets.FullName, name), bytes);
        });
        scene.WriteTexture = (name, input) =>
        {
            token.ThrowIfCancellationRequested();
            using var output = File.Create(Path.Combine(assets.FullName,name));
            input.CopyTo(output);
            return output.Position;
        };
        groups ??= StageOption.Create(stage, id =>
        {
            using var package = new PmpPackage(library(id));
            return package.Groups;
        });
        scene.Build(stage, library, groups);
        foreach (var (name, data) in pendingEffects)
        {
            var bytes = data;
            if (scene.PlacedEffects.Contains(name))
            {
                models.Add(name, data);
                if (host is { } pose) bytes = EffectPlacement.Align(data, stage.WorldOrigin!.Value, pose);
            }
            File.WriteAllBytes(Path.Combine(assets.FullName, name), bytes);
        }

        foreach (var manifest in scene.Manifests)
            foreach (var entry in (JArray)manifest["Options"]!)
                foreach (var file in ((JObject)entry["Files"]!).Properties())
                    file.Value = Path.Combine(bank, (string)file.Value!);
        var defaults = JObject.FromObject(new
        {
            Version = 0, Files = scene.Paths.ToDictionary(x => x.Key, x => Path.Combine(bank, x.Value)),
            FileSwaps = new JObject(), Manipulations = scene.Manipulations,
        });
        var description = groups.Any(g => g.NeedsStudio)
            ? "Native options except shared shapes marked as requiring Venue Studio. Enable Venue Studio for automatic positioning."
            : "Native Penumbra options. Enable Venue Studio only for automatic positioning.";
        var publish = new List<Action>();
        void StageFile(string destination, object value)
        {
            token.ThrowIfCancellationRequested();
            var pending = Path.Combine(assets.FullName,Path.GetFileName(destination)+".pending");
            File.WriteAllText(pending,JsonConvert.SerializeObject(value,Formatting.Indented));
            publish.Add(() => File.Move(pending,destination,true));
        }
        if (unified != null)
        {
            // Penumbra migrates v3 installs to a single file. Keep the identities
            // used by its collections when rebuilding a previously installed stage.
            var old = (JArray)unified["Groups"]!;
            foreach (var group in scene.Manifests)
            {
                var prior = old.FirstOrDefault(g => (string?)g["Name"] == (string?)group["Name"] &&
                    (string?)g["Type"] == (string?)group["Type"]);
                group["Id"] = prior?["Id"] ?? Guid.NewGuid().ToString();
                group.Remove("Version");
                var known = (prior?["Options"] as JArray)?.ToLookup(x => (string?)x["Name"]);
                foreach (var option in (JArray)group["Options"]!)
                    option["Id"] = known?[(string?)option["Name"]].FirstOrDefault()?["Id"] ?? Guid.NewGuid().ToString();
            }
            defaults.Remove("Version");
            unified["Description"] = description;
            unified["DefaultData"] = defaults;
            unified["Groups"] = new JArray(scene.Manifests);
            unified["LastWrite"] = DateTime.UtcNow;
            StageFile(Meta, unified);
        }
        else
        {
            StageFile(Meta, new { FileVersion = 3, Name, Author = "AirTablet", Version = "1.0", Description = description });
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < groups.Length; ++i)
            {
                var file = Path.Combine(folder, $"group_{i+1:D3}_placeable.json");
                keep.Add(file);
                StageFile(file, scene.Manifests[i]);
            }
            foreach (var file in Directory.GetFiles(folder, "group_*.json"))
                if (!keep.Contains(file) && ((string?)JObject.Parse(File.ReadAllText(file))["Description"])?.StartsWith("Venue Studio ", StringComparison.Ordinal) == true)
                    publish.Add(() => File.Move(file, file + ".old", true));
            StageFile(Defaults, defaults);
        }
        StageFile(Path.Combine(folder,".airtablet-pose"),new { Pose = baked });
        var tracker = !stage.FollowMinion && stage.WorldOrigin is { } originPose
            ? new WorldLock(originPose, stage.Campfire, models.Values.First(), host) : null;
        return () =>
        {
            token.ThrowIfCancellationRequested();
            EnsureOwner();
            foreach (var commit in publish) commit();
            GameFiles = gameFiles;
            originals = models;
            activeBank = bank;
            Baked = baked;
            return tracker;
        };
    }

    private Dictionary<string,byte[]> originals = [];
    private string activeBank = "";
    private bool alternate;
    public StagePose? Baked { get; private set; }
    // Prepare one model variant at a time in the unused pose slot. Until the
    // returned action runs, every active Penumbra redirect remains untouched.
    public Action PrepareAlignment(StagePose origin, StagePose host, CancellationToken token)
    {
        EnsureOwner();
        if (originals.Count == 0) throw new InvalidOperationException("Regenerate the stage to restore world lock.");
        var prefix = alternate ? "pose1-" : "pose2-";
        var folderPath = Path.Combine(folder, activeBank);
        if (File.GetAttributes(folderPath).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Invalid mod asset directory.");
        foreach (var (name, source) in originals)
        {
            token.ThrowIfCancellationRequested();
            var bytes = name.EndsWith(".avfx") ? EffectPlacement.Align(source,origin,host) : origin.Align(source,host);
            File.WriteAllBytes(Path.Combine(folderPath, prefix + name), bytes);
        }
        var pending = new List<(string Source,string Destination)>();
        void Stage(string destination, object value)
        {
            var path = Path.Combine(folderPath,Path.GetFileName(destination)+".aligning");
            File.WriteAllText(path,JsonConvert.SerializeObject(value,Formatting.Indented));
            pending.Add((path,destination));
        }
        // Change every model reference together so switching a Penumbra variant
        // after a respawn cannot snap the geometry back to its previous location.
        var changed = 0;
        bool Redirect(JObject layer)
        {
            if (layer["Files"] is not JObject files) return false;
            var before = changed;
            foreach (var entry in files.Properties())
            {
                var name = Path.GetFileName((string)entry.Value!);
                if (name.StartsWith("pose1-") || name.StartsWith("pose2-")) name = name[6..];
                if (!originals.ContainsKey(name)) continue;
                entry.Value = Path.Combine(activeBank, prefix + name);
                changed++;
            }
            return changed != before;
        }
        if (Unified() is { } meta)
        {
            Redirect((JObject)meta["DefaultData"]!);
            foreach (var group in (JArray)meta["Groups"]!)
                if (group["Options"] is JArray options)
                    foreach (var option in options.Cast<JObject>()) Redirect(option);
            meta["LastWrite"] = DateTime.UtcNow;
            if (changed > 0) Stage(Meta, meta);
        }
        else
        {
            foreach (var file in Directory.GetFiles(folder, "group_*.json").Append(Defaults))
            {
                var data = JObject.Parse(File.ReadAllText(file));
                var before = changed;
                if (data["Options"] is JArray options)
                    foreach (var layer in options.Cast<JObject>()) Redirect(layer);
                else Redirect(data);
                if (changed != before) Stage(file, data);
            }
        }
        if (changed == 0) throw new InvalidDataException("No managed model or effect references found. Update the applied stage.");
        Stage(Path.Combine(folder,".airtablet-pose"),new { Pose = host });
        return () =>
        {
            token.ThrowIfCancellationRequested();
            EnsureOwner();
            foreach (var (source,destination) in pending) File.Move(source,destination,true);
            alternate = !alternate;
            Baked = host;
        };
    }
}
