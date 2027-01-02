using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VenueStudio;

// A placement preset references a matching, origin-relative PMP. No library
// paths, collection IDs, scripts or third-party source packages are imported.
internal sealed record SharedLayout(int Version, Guid Id, string Name, uint Territory,
    StagePose Origin, bool Campfire, int Pieces, bool MoveEffects)
{
    public StageVenue? Venue { get; init; }
    // Accept previous shares without enabling their retired overlay.
    [JsonProperty("LocalFog")] private string? LegacyOverlay { set { } }
    [JsonIgnore] public string Marker => $"Venue Studio layout {Id:N}";
    [JsonIgnore] public string ModName => $"{Name} [{Id.ToString("N")[..8]}]";
    [JsonIgnore] public string HostName => Campfire ? "Wanderer's Campfire" : "Plush Cushion";
    [JsonIgnore] public string Model => PmpPackage.ModelPath(Campfire ? 8373 : 8058);
    [JsonIgnore] public string Effect => PmpPackage.Prefix(Campfire ? 8373 : 8058) + "vfx/eff/vm0001.avfx";

    public static SharedLayout Load(string file)
    {
        if (new FileInfo(file).Length > 8192) throw new InvalidDataException("Layout file too large.");
        var value = JsonConvert.DeserializeObject<SharedLayout>(File.ReadAllText(file),
            new JsonSerializerSettings { MaxDepth = 8, MissingMemberHandling = MissingMemberHandling.Error });
        if (value is not { Version: 1, Pieces: >= 1 and <= StageModel.Limit } || value.Id == Guid.Empty ||
            value.Venue != null && (!value.Venue.Valid || value.Venue.Territory != value.Territory) ||
            value.Territory == 0 || !value.Origin.Valid || value.Origin.DrawPosition != null ||
            value.Origin.DrawScale != null || value.Origin.DrawHeading != null ||
            !Layout.Within(value.Origin.Position,-10000,10000) || Math.Abs(value.Origin.Heading) > 7 ||
            string.IsNullOrWhiteSpace(value.Name) || value.Name.Length > 100 || value.Name.Any(char.IsControl))
            throw new InvalidDataException("Invalid Venue Studio placement layout.");
        return value;
    }

    public static void Export(string path, Layout layout, Func<Guid,string> library, Func<string,byte[]> gameFile)
    {
        if (layout.FollowMinion || layout.WorldOrigin is not { Valid: true } origin || layout.OriginTerritory == 0)
            throw new InvalidOperationException("Apply the stage with Lock to world before sharing.");
        var name = Path.GetFileNameWithoutExtension(path);
        if (name.Length > 100 || name.Contains("##")) throw new InvalidDataException("Choose a shorter filename without ##.");
        var preset = new SharedLayout(1,Guid.NewGuid(),name,layout.OriginTerritory,
            new StagePose(origin.Position,origin.Heading),layout.Campfire,layout.Pieces.Count,false) { Venue = layout.Venue };
        var json = Path.ChangeExtension(path,".venue.json");
        if (File.Exists(json) || File.Exists(path)) throw new IOException("Choose a new filename for the layout and PMP.");
        var temp = json + "." + preset.Id.ToString("N") + ".tmp";
        try
        {
            // Leave the assets in preview space so recipients align from the
            // original geometry on every summon, independent of the sender's pose.
            StagePmp.Export(path,layout,null,library,gameFile,preset,moveEffects =>
                File.WriteAllText(temp,JsonConvert.SerializeObject(preset with { MoveEffects = moveEffects },Formatting.Indented)));
            File.Move(temp,json,false);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static string LocalFile(string directory, string relative)
    {
        var components = relative.Replace('\\','/').Split('/');
        if (components.Length > 32 || components.Any(x => x is "" or "." or ".." ||
            x.Contains(':') || x.EndsWith('.') || x.EndsWith(' ') || x.Any(char.IsControl)))
            throw new InvalidDataException("Invalid installed asset path.");
        var path = directory;
        foreach (var part in components)
        {
            path = Path.Combine(path,part);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Linked stage assets are not supported.");
        }
        return path;
    }

    public void VerifyMarker(string directory)
    {
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Linked stage directories are not supported.");
        var meta = LocalFile(directory,"meta.json");
        if (new FileInfo(meta).Length > 16 << 20 || (string?)JObject.Parse(File.ReadAllText(meta))["Description"] != Marker)
            throw new InvalidDataException("The installed PMP does not match this layout.");
    }

    public Dictionary<string,byte[]> ReadAssets(string directory, IReadOnlyDictionary<string,List<string>> values)
    {
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Linked stage directories are not supported.");
        JObject Json(string file)
        {
            var path = LocalFile(directory,file);
            if (new FileInfo(path).Length > 16 << 20) throw new InvalidDataException("Stage manifest too large.");
            return JObject.Parse(File.ReadAllText(path));
        }
        var meta = Json("meta.json");
        if ((string?)meta["Description"] != Marker)
            throw new InvalidDataException("The installed PMP does not match this layout. Install the matching export.");
        var files = new Dictionary<string,string>();
        void Merge(JToken layer)
        {
            if (layer["Files"] is not JObject paths) return;
            foreach (var file in paths.Properties())
                if (file.Name == Model || (MoveEffects && file.Name == Effect))
                    files[file.Name] = (string)file.Value!;
        }
        Merge(meta["DefaultData"] ?? Json("default_mod.json"));
        var groups = meta["Groups"] is JArray unified ? unified.Cast<JObject>().ToArray() :
            Directory.EnumerateFiles(directory,"group_*.json").OrderBy(x => x,StringComparer.OrdinalIgnoreCase)
                .Select(x => Json(Path.GetFileName(x))).ToArray();
        if (groups.Any(g => (string?)g["Name"] == "Skybox and fog"))
            throw new InvalidDataException("Disable this old merged PMP in Penumbra before summoning. Request a new stage export.");
        foreach (var group in groups.Reverse().OrderBy(g => (int?)g["Priority"] ?? 0))
        {
            var name = (string)group["Name"]!;
            if (group["Options"] is not JArray list) continue;
            if (!values.TryGetValue(name,out var active))
            {
                if (list.Count == 1 && (string?)group["Type"] == "Single") Merge(list[0]);
                else if (list.Any(o => o["Files"]?[Model] != null || o["Files"]?[Effect] != null))
                    throw new InvalidDataException($"Waiting for Penumbra settings for {name}.");
                continue;
            }
            foreach (var choice in list.Reverse().Where(o => active.Contains((string)o["Name"]!))
                .OrderBy(o => (int?)o["Priority"] ?? 0)) Merge(choice);
        }
        if (files.Count == 0 && !MoveEffects) throw new InvalidDataException("The installed stage has no movable models or effects.");
        var result = new Dictionary<string,byte[]>();
        foreach (var (key,relative) in files)
        {
            var path = LocalFile(directory,relative);
            if (!Path.GetExtension(path).Equals(Path.GetExtension(key),StringComparison.OrdinalIgnoreCase) ||
                new FileInfo(path).Length > 64 << 20) throw new InvalidDataException("Invalid installed stage resource.");
            result.Add(key,File.ReadAllBytes(path));
        }
        return result;
    }
}
