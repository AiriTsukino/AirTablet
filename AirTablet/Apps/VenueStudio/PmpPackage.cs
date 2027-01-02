using System.IO.Compression;
using System.Numerics;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VenueStudio;

internal sealed class ImportedItem
{
    [JsonIgnore] public Vector3[] Preview = [];
    [JsonIgnore] public bool EffectMesh;
    [JsonIgnore] public bool HasEffects;
    public Guid Package;
    public ulong[] Settings = [];
    public Vector3 SourceCenter;
    public Vector3 SourceSize;
    public ImportedItem Copy() => new()
    {
        Preview = Preview, HasEffects = HasEffects, EffectMesh = EffectMesh, Package = Package, Settings = (ulong[])Settings.Clone(), SourceCenter = SourceCenter, SourceSize = SourceSize,
    };
}

internal sealed record PmpGroup(string File, string Name, bool Multi, int Priority, ulong Default, JObject[] Options)
{
    public bool Valid(ulong value) => Multi ? Options.Length == 64 || (value >> Options.Length) == 0
        : value < (ulong)Options.Length;
}

internal sealed class PmpSelection
{
    public readonly Dictionary<string,string> Files = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<JObject> Imc = [];
    public string Model = "";
    public int Source;
}

// The archive is never unpacked into the filesystem. Only selected resources are
// read, and generated files receive application-owned names.
internal sealed class PmpPackage : IDisposable
{
    public const int MaxArchive = 512 * 1024 * 1024;
    private readonly ZipArchive zip;
    private readonly Dictionary<string,ZipArchiveEntry> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly JObject defaults;
    public readonly string Name;
    public readonly PmpGroup[] Groups;
    public readonly bool HasEffects;

    // All options are exported to Penumbra, including unselected alternatives.
    // Texture overrides alone do not start an effect.
    private static bool SuppliesEffect(JObject layer) =>
        layer["Files"] is JObject files && files.Properties().Any(file =>
            file.Name.EndsWith(".avfx",StringComparison.OrdinalIgnoreCase)) ||
        layer["Manipulations"] is JArray edits && edits.Any(edit =>
            (string?)edit["Type"] == "Imc" && (int?)edit["Manipulation"]?["Entry"]?["VfxId"] > 0);

    public PmpPackage(string path)
    {
        if (new FileInfo(path).Length > MaxArchive) throw new InvalidDataException("PMP exceeds 512 MB.");
        zip = ZipFile.OpenRead(path);
        try
        {
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                if (entry.Name.Length == 0) continue;
                if (entry.Length > 128L << 20 || (total += entry.Length) > 1L << 30 || entries.Count >= 8192)
                    throw new InvalidDataException("PMP exceeds the resource limits.");
                if (!entries.TryAdd(Normalize(entry.FullName), entry))
                    throw new InvalidDataException("Duplicate PMP entry.");
            }
            Name = (string?)Json("meta.json")["Name"] ?? "Imported item";
            defaults = Json("default_mod.json");
            Groups = entries.Keys.Where(x => !x.Contains('/') && x.StartsWith("group_", StringComparison.OrdinalIgnoreCase)
                && x.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Select(ParseGroup).ToArray();
            if (Groups.Length > 128) throw new InvalidDataException("Too many option groups.");
            HasEffects = SuppliesEffect(defaults) || Groups.Any(g => g.Options.Any(SuppliesEffect));
        }
        catch { zip.Dispose(); throw; }
    }

    public void Dispose() => zip.Dispose();

    private static string Normalize(string path)
    {
        path = path.Replace('\\', '/');
        if (path.Length > 512 || path.Contains(':') || path.Any(char.IsControl) ||
            path.Split('/').Any(p => p is "" or "." or ".." || p.EndsWith(' ') || p.EndsWith('.')))
            throw new InvalidDataException("Unsafe or invalid PMP path.");
        return path;
    }

    public long TextureLength(string asset) => entries[Normalize(asset)].Length;

    public void StreamTexture(string asset, string file, Func<string,Stream,long> write)
    {
        var entry = entries[Normalize(asset)];
        using var stream = entry.Open();
        if (write(file,stream) != entry.Length) throw new InvalidDataException($"Invalid texture length: {asset}");
    }

    public byte[] Read(string name, int limit = 128 << 20)
    {
        if (!entries.TryGetValue(Normalize(name), out var entry) || entry.Length > limit)
            throw new InvalidDataException($"Missing or oversized PMP resource: {name}");
        using var input = entry.Open();
        var bytes = new byte[checked((int)entry.Length)];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException("Invalid compressed size.");
        return bytes;
    }

    private JObject Json(string name)
    {
        var text = Encoding.UTF8.GetString(Read(name, 8 << 20)).TrimStart('\uFEFF');
        using var reader = new JsonTextReader(new StringReader(text)) { MaxDepth = 32, DateParseHandling = DateParseHandling.None };
        return JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
    }

    private PmpGroup ParseGroup(string file)
    {
        var g = Json(file);
        if ((string?)g["Name"] == "Skybox and fog")
            throw new InvalidDataException("This earlier merged effect may crash the game. Disable the old PMP and use a new stage export.");
        var type = (string?)g["Type"];
        if (type is not ("Single" or "Multi") || g["Options"] is not JArray list ||
            list.Count is < 1 or > 4096 || (type == "Multi" && list.Count > 64))
            throw new InvalidDataException($"Unsupported group {g["Name"]} ({type}). Use Single or Multi option groups.");
        var group = new PmpGroup(file, (string?)g["Name"] ?? file, type == "Multi", (int?)g["Priority"] ?? 0,
            (ulong?)g["DefaultSettings"] ?? 0, list.Cast<JObject>().ToArray());
        if (!group.Valid(group.Default)) throw new InvalidDataException($"Invalid default for {group.Name}.");
        return group;
    }

    public static string Prefix(int id) => $"chara/monster/m{id:D4}/obj/body/b0001/";
    public static string ModelPath(int id) => Prefix(id) + $"model/m{id:D4}b0001.mdl";

    private void Merge(JObject option, PmpSelection result)
    {
        if (option["FileSwaps"] is JObject swaps && swaps.Count > 0)
            throw new InvalidDataException("File swaps are not supported for placeables.");
        if (option["Files"] is JObject files)
            foreach (var file in files.Properties())
            {
                var path = Normalize(file.Name).ToLowerInvariant();
                var asset = Normalize((string?)file.Value ?? "");
                if (!entries.ContainsKey(asset) || Path.GetExtension(path) is not (".tex" or ".mtrl" or ".mdl" or ".atex" or ".avfx")
                    || !Path.GetExtension(path).Equals(Path.GetExtension(asset), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Missing or unsupported placeable resource: {path}");
                result.Files[path] = asset;
            }
        if (option["Manipulations"] is JArray array)
            foreach (var value in array.Cast<JObject>())
            {
                if ((string?)value["Type"] != "Imc" || (string?)value["Manipulation"]?["ObjectType"] != "Monster")
                    throw new InvalidDataException("Only minion IMC metadata is supported.");
                result.Imc.Add(value);
            }
    }

    public PmpSelection Layer(JObject? option)
    {
        var layer = new PmpSelection();
        Merge(option ?? defaults, layer);
        return layer;
    }

    public PmpSelection Resolve(ulong[] settings, bool campfire)
    {
        if (settings.Length != Groups.Length) throw new InvalidDataException("Package options no longer match the layout.");
        var result = new PmpSelection();
        Merge(defaults, result);
        foreach (var i in Enumerable.Range(0, Groups.Length).OrderBy(i => Groups[i].Priority).ThenByDescending(i => i))
        {
            var g = Groups[i];
            var value = settings[i];
            if (!g.Valid(value)) throw new InvalidDataException($"Invalid selection in {g.Name}.");
            if (!g.Multi) Merge(g.Options[(int)value], result);
            else
                foreach (var j in Enumerable.Range(0, g.Options.Length).Where(j => (value & (1UL << j)) != 0)
                    .OrderBy(j => (int?)g.Options[j]["Priority"] ?? 0).ThenByDescending(j => j))
                    Merge(g.Options[j], result);
        }
        foreach (int id in campfire ? new[] { 8373, 8058 } : new[] { 8058, 8373 })
        {
            if (!result.Files.TryGetValue(ModelPath(id), out var model)) continue;
            result.Model = model;
            result.Source = id;
            return result;
        }
        foreach (int id in campfire ? new[] { 8373, 8058 } : new[] { 8058, 8373 })
            if (result.Files.Keys.Any(k => k.StartsWith(Prefix(id) + "vfx/") && k.EndsWith(".avfx")))
            {
                result.Source = id;
                return result;
            }
        throw new InvalidDataException("This selection needs a Plush Cushion or Wanderer's Campfire model or effect.");
    }

    public void Configure(Piece piece, ulong[] settings, bool campfire, bool initial)
    {
        var item = piece.Import!;
        var selected = Resolve(settings, campfire);
        var model = selected.Model.Length == 0 ? null : new PlaceableModel(Read(selected.Model, 32 << 20));
        var size = model == null ? Vector3.One : Vector3.Max(model.Max - model.Min, new(.02f));
        var center = model == null ? Vector3.Zero : (model.Max + model.Min) / 2;
        var scale = initial ? Vector3.One : piece.Size / item.SourceSize;
        var position = initial ? center : piece.Position + Vector3.Transform((center - item.SourceCenter) * scale, piece.Orientation);
        var dimensions = size * scale;
        if (!Layout.Within(position, -30, 30) || !Layout.Within(dimensions, .01f, 20))
            throw new InvalidDataException("This model exceeds the placement limits. Reduce its size or move it closer to the origin.");
        item.Preview = model?.Preview() ?? [];
        if (model == null && selected.Files.TryGetValue(Prefix(selected.Source) + "vfx/eff/vm0001.avfx", out var effect))
            item.Preview = AvfxGraph.Preview(Read(effect));
        item.HasEffects = HasEffects;
        item.EffectMesh = model == null && item.Preview.Length > 0;
        item.Settings = settings;
        item.SourceSize = size;
        item.SourceCenter = center;
        piece.Position = position;
        piece.Size = dimensions;
    }

    // Export one positioned item with all alternatives, not just the resolved files.
    public void Export(string path, Piece piece)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        Export(file, piece);
    }

    internal void Export(Stream file, Piece piece)
    {
        var settings = piece.Import!.Settings;
        var effect = Resolve(settings, true).Model.Length == 0;
        using var output = new ZipArchive(file, ZipArchiveMode.Create, true);
        foreach (var (key, entry) in entries)
        {
            var index = Array.FindIndex(Groups, g => g.File == key);
            var ext = Path.GetExtension(key).ToLowerInvariant();
            if (index < 0 && ext is not (".mdl" or ".mtrl" or ".tex" or ".atex" or ".avfx" or ".png" or ".jpg")
                && key is not ("meta.json" or "default_mod.json")) continue;
            var data = Read(key);
            if (index >= 0 || key == "meta.json")
            {
                var json = Json(key);
                if (index >= 0) json["DefaultSettings"] = settings[index];
                else json["Name"] = Name + " (Venue Studio)";
                data = Encoding.UTF8.GetBytes(json.ToString(Formatting.Indented));
            }
            else if (effect && ext == ".avfx") data = EffectPlacement.Place(data, piece);
            else if (ext == ".mdl") new PlaceableModel(data).Transform(piece);
            using var stream = output.CreateEntry(key, CompressionLevel.Fastest).Open();
            stream.Write(data);
        }
    }
}
