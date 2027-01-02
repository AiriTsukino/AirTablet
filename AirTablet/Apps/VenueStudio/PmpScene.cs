using System.Text;
using Newtonsoft.Json.Linq;

namespace VenueStudio;

// Only one placeable can redirect the shared MDL independently. Bake that
// placeable's variants against the remaining geometry, with per-piece materials.
internal sealed class PmpScene(Func<string,byte[]> gameFile, Action<string,byte[]> write)
{
    public Dictionary<string,string> Paths { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> PlacedEffects { get; } = [];
    public JArray Manipulations { get; } = [];
    public List<JObject> Manifests { get; } = [];
    private readonly List<(PlaceableModel Model, string[] Names)> parts = [];
    public Func<string,Stream,long>? WriteTexture { get; set; }
    private int assets, materials, textureIndex;
    private long bytes;
    private int owner = -1;

    private string Reserve(string key, long length)
    {
        if ((bytes += length) > PmpPackage.MaxArchive)
            throw new InvalidDataException("Combined variants exceed 512 MB. Split the layout into smaller stages.");
        return $"resource-{assets++:D4}{Path.GetExtension(key)}";
    }

    private string Put(string key, byte[] data)
    {
        var path = Reserve(key,data.Length);
        write(path, data);
        return path;
    }

    private byte[] Combine(PlaceableModel? variant = null)
    {
        var combined = new SceneMesh();
        for (var i = 0; i < parts.Count; i++)
        {
            var (model, names) = parts[i];
            if (i == owner && variant != null)
            {
                if (!variant.Materials.SequenceEqual(model.Materials))
                    throw new InvalidDataException("A shape changes its material slots. Generate this placeable separately.");
                model = variant;
            }
            combined.Add(model, names);
        }
        return combined.Write();
    }

    public void Build(Layout layout, Func<Guid,string> library, StageOption[]? controls = null)
    {
        layout.Validate();
        var target = layout.Campfire ? 8373 : 8058;
        var prefix = PmpPackage.Prefix(target);
        var primitives = new Layout { Campfire = layout.Campfire, Pieces = layout.Pieces.Where(p => p.Import == null).ToList() };
        if (primitives.Pieces.Count > 0)
        {
            var data = StageModel.Bake(gameFile(layout.Path), primitives);
            if (primitives.Pieces.Count == layout.Pieces.Count) { Paths.Add(layout.Path, Put(layout.Path, data)); return; }
            var stage = new PlaceableModel(data, true);
            parts.Add((stage, stage.Materials.Select(x => "/" + x).ToArray()));
        }

        var pieces = new List<(int Index, int Part, PmpSelection Selection)>();
        var largest = 0;
        Piece? effectOwner = null;
        for (var i = 0; i < layout.Pieces.Count; i++)
        {
            var piece = layout.Pieces[i];
            if (piece.Import is not { } item) continue;
            using var package = new PmpPackage(library(item.Package));
            // Recheck the library even for deserialized snapshots and direct exports.
            if (package.HasEffects)
            {
                if (effectOwner != null) throw new InvalidDataException(Layout.ConflictMessage(effectOwner,piece));
                effectOwner = piece;
            }
            var selected = package.Resolve(item.Settings, layout.Campfire);
            if (selected.Model.Length == 0)
            {
                pieces.Add((i, -1, selected));
                continue;
            }
            var model = new PlaceableModel(package.Read(selected.Model, 32 << 20));
            model.Transform(piece);
            var count = package.Groups.Sum(g => g.Options.Count(o => o["Files"] is JObject files &&
                files.Property(PmpPackage.ModelPath(selected.Source), StringComparison.OrdinalIgnoreCase) != null));
            if (count > largest) { owner = parts.Count; largest = count; }
            var names = new List<string>();
            foreach (var material in model.Materials)
            {
                if (++materials > 64) throw new InvalidDataException("A combined stage supports up to 64 materials.");
                var suffix = materials < 26 ? ((char)('a' + materials)).ToString() : $"vs{materials}";
                names.Add($"/mt_m{target}b0001_{suffix}.mtrl");
            }
            pieces.Add((i, parts.Count, selected));
            parts.Add((model, names.ToArray()));
        }
        var direct = layout.Pieces.Count == 1 && pieces[0].Selection.Source == target;
        var effects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (index, part, selected) in pieces)
        {
            var piece = layout.Pieces[index];
            using var package = new PmpPackage(library(piece.Import!.Package));
            var source = PmpPackage.Prefix(selected.Source);
            var other = PmpPackage.Prefix(selected.Source == 8373 ? 8058 : 8373);
            var modelKey = PmpPackage.ModelPath(selected.Source);

            var layers = package.Groups.Select(g => g.Options.Select(package.Layer).ToArray()).ToArray();
            var defaults = package.Layer(null);
            var keys = layers.SelectMany(a => a).Append(defaults).SelectMany(x => x.Files.Keys)
                .Where(k => !k.StartsWith(other, StringComparison.Ordinal)).Distinct().ToArray();
            var redirects = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            var textures = new Dictionary<string,string>();
            foreach (var key in keys)
            {
                if (key == modelKey) continue;
                if (key.EndsWith(".tex", StringComparison.Ordinal))
                {
                    if (direct) { redirects[key] = key; continue; }
                    if (part < 0) continue; // Never hide the other pieces with an effect-only minion's normal map.
                    var stem = prefix + $"texture/vs{textureIndex++:x4}";
                    if (stem.Length + 4 > key.Length) stem = $"chara/vs{textureIndex:x4}";
                    if (stem.Length + 4 > key.Length || !key.All(char.IsAscii))
                        throw new InvalidDataException("Texture path cannot be isolated.");
                    redirects[key] = textures[key] = stem.PadRight(key.Length - 4, '_') + ".tex";
                }
                else if (direct && key.StartsWith(source) && key.EndsWith(".mtrl")) redirects[key] = key;
                else if (key.StartsWith(source + "vfx/") && key.EndsWith(".avfx") || key.StartsWith("vfx/") && key.EndsWith(".atex"))
                {
                    var path = key.StartsWith(source) ? prefix + key[source.Length..] : key;
                    if (!effects.Add(path)) throw new InvalidDataException("Two pieces replace the same effect resource.");
                    redirects[key] = path;
                }
            }
            if (!direct && part >= 0)
            {
                var (baseModel, names) = parts[part];
                var slot = 0;
                foreach (var material in baseModel.Materials)
                {
                    var original = material.Contains('/') ? material : source + "material/v0001/" + material;
                    var path = prefix + "material/v0001" + names[slot++];
                    redirects[original] = path;
                    if (!keys.Contains(original, StringComparer.OrdinalIgnoreCase))
                        Paths[path] = Put(path, Rewrite(gameFile(original).ToArray(), textures));
                }
            }
            var cache = new Dictionary<string,string>();
            void Emit(PmpSelection layer, Action<string,string> map, JArray imc)
            {
                foreach (var (key, asset) in layer.Files)
                {
                    if (key == modelKey && part >= 0 && part == owner)
                    {
                        if (!cache.TryGetValue(asset, out var file))
                        {
                            var variant = new PlaceableModel(package.Read(asset, 32 << 20));
                            variant.Transform(piece);
                            cache[asset] = file = Put(layout.Path, direct ? variant.Data : Combine(variant));
                        }
                        map(layout.Path, file);
                    }
                    else if (redirects.TryGetValue(key, out var path))
                    {
                        if (!cache.TryGetValue(asset, out var file))
                        {
                            if (WriteTexture != null && key.EndsWith(".tex",StringComparison.Ordinal))
                            {
                                // Stream directly into the inactive bank instead of allocating
                                // a large managed byte array for every texture in every option.
                                var output = Reserve(key,package.TextureLength(asset));
                                package.StreamTexture(asset,output,WriteTexture);
                                cache[asset] = output;
                                map(path,output);
                                continue;
                            }
                            var data = package.Read(asset);
                            if (key.EndsWith(".mtrl")) Rewrite(data, textures);
                            var placed = part < 0 && key.EndsWith(".avfx");
                            if (placed) data = EffectPlacement.Place(data, piece);
                            cache[asset] = file = Put(path, data);
                            if (placed) PlacedEffects.Add(file);
                        }
                        map(path, file);
                    }
                }
                foreach (var token in layer.Imc)
                {
                    if ((int?)token["Manipulation"]?["PrimaryId"] != selected.Source) continue;
                    var copy = (JObject)token.DeepClone();
                    var meta = (JObject)copy["Manipulation"]!;
                    if ((int?)meta["SecondaryId"] != 1 || (int?)meta["Variant"] != 1)
                        throw new InvalidDataException("Only base minion IMC variants are supported.");
                    meta["PrimaryId"] = target;
                    imc.Add(copy);
                }
            }
            Emit(defaults, (k,v) => Paths[k] = v, Manipulations);
            if (controls == null) continue;
            foreach (var control in controls.Where(c => c.PieceIndex == index))
            {
                var g = package.Groups[control.GroupIndex];
                var options = layers[control.GroupIndex];
                control.NeedsStudio = part != owner && options.Any(o => o.Files.ContainsKey(modelKey));
                var manifest = control.Manifest();
                manifest["Priority"] = g.Priority;
                for (int j = 0; j < options.Length; j++)
                {
                    var option = manifest["Options"]![j]!;
                    option["Priority"] = (int?)g.Options[j]["Priority"] ?? 0;
                    Emit(options[j], (k,v) => option["Files"]![k] = v, (JArray)option["Manipulations"]!);
                }
                Manifests.Add(manifest);
            }
            if (controls == null)
                Emit(selected, (k,v) => Paths[k] = v, new JArray());
        }
        if (parts.Count > 0 && !Paths.ContainsKey(layout.Path))
            Paths[layout.Path] = Put(layout.Path, direct ? parts[0].Model.Data : Combine());
    }

    private static byte[] Rewrite(byte[] data, Dictionary<string,string> textures)
    {
        if (data.Length < 16) throw new InvalidDataException("Invalid material.");
        foreach (var (path, renamed) in textures)
        {
            var before = Encoding.ASCII.GetBytes(path + "\0");
            var after = Encoding.ASCII.GetBytes(renamed + "\0");
            Span<byte> remaining = data;
            int index;
            while ((index = remaining.IndexOf(before)) >= 0)
            {
                after.CopyTo(remaining[index..]);
                remaining = remaining[(index + after.Length)..];
            }
        }
        return data;
    }
}
