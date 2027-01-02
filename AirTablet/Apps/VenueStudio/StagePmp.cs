using System.IO.Compression;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VenueStudio;

internal static class StagePmp
{
    // Rebuild from the applied snapshot rather than archiving an installed folder
    // that Penumbra or automatic alignment might be changing during the export.
    public static void Export(string path, Layout stage, StagePose? pose, Func<Guid,string> library,
        Func<string,byte[]> gameFile, SharedLayout? shared = null, Action<bool>? onEffects = null)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                void Json(string name, object value)
                {
                    using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                    writer.Write(JsonConvert.SerializeObject(value, Formatting.Indented));
                }
                var controls = StageOption.Create(stage, id =>
                {
                    using var package = new PmpPackage(library(id));
                    return package.Groups;
                });
                var effects = new Dictionary<string,byte[]>();
                var scene = new PmpScene(gameFile, (name, data) =>
                {
                    if (name.EndsWith(".avfx")) { effects.Add(name, data); return; }
                    WriteAsset(name, data);
                });
                void WriteAsset(string name, byte[] data)
                {
                    if (name.EndsWith(".mdl") && !stage.FollowMinion && stage.WorldOrigin is { } origin && pose is { } host)
                        data = origin.Align(data, host);
                    using var output = archive.CreateEntry(name, CompressionLevel.Fastest).Open();
                    output.Write(data);
                }
                scene.Build(stage, library, controls);
                onEffects?.Invoke(scene.PlacedEffects.Count > 0);
                foreach (var (name, data) in effects)
                    WriteAsset(name, scene.PlacedEffects.Contains(name) && !stage.FollowMinion &&
                        stage.WorldOrigin is { } origin && pose is { } host ? EffectPlacement.Align(data, origin, host) : data);
                Json("meta.json", new
                {
                    FileVersion = 3, Name = shared?.ModName ?? Path.GetFileNameWithoutExtension(path), Author = "AirTablet", Version = "1.0",
                    Description = shared?.Marker ?? "Static Venue Studio stage. Place the minion at the original position and facing.",
                });
                var count = 0;
                for (int i = 0; i < controls.Length; i++)
                {
                    var group = scene.Manifests[i];
                    if (controls[i].NeedsStudio)
                    {
                        // Freeze conflicting geometry and any accompanying resources
                        // instead of shipping an empty or misleading shape selector.
                        var selected = controls[i].Selected(controls[i].Default);
                        foreach (var option in group["Options"]!.Cast<JObject>()
                            .Where(o => selected.Contains((string)o["Name"]!))
                            .OrderBy(o => (int?)o["Priority"] ?? 0))
                        {
                            foreach (var file in ((JObject)option["Files"]!).Properties())
                                scene.Paths[file.Name] = (string)file.Value!;
                            foreach (var meta in (JArray)option["Manipulations"]!) scene.Manipulations.Add(meta);
                        }
                        continue;
                    }
                    Json($"group_{++count:D3}_placeable.json", group);
                }
                Json("default_mod.json", new { Version = 0, Files = scene.Paths, FileSwaps = new JObject(), Manipulations = scene.Manipulations });
            }
            File.Move(temp, path, false);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
