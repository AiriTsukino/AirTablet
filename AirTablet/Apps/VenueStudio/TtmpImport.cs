using System.IO.Compression;
using Lumina.Data;
using Lumina.Data.Structs;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VenueStudio;

internal static class TtmpImport
{
    public static void Convert(Stream input, Stream output)
    {
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, true);
        ZipArchiveEntry Entry(string name, long max)
        {
            var entry = zip.Entries.SingleOrDefault(e => e.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (entry == null || entry.Length < 1 || entry.Length > max)
                throw new InvalidDataException($"Missing or oversized {name} in TTMP2.");
            return entry;
        }
        using var reader = new StreamReader(Entry("TTMPL.mpl", 8 << 20).Open());
        var meta = JObject.Parse(reader.ReadToEnd());
        var payload = Entry("TTMPD.mpd", PmpPackage.MaxArchive);
        var packed = new byte[(int)payload.Length];
        using (var stream = payload.Open()) stream.ReadExactly(packed);
        using var pmp = new ZipArchive(output, ZipArchiveMode.Create, true);
        var cache = new Dictionary<(int,int,string),string>();
        long total = 0;
        void Json(string name, object data)
        {
            using var writer = new StreamWriter(pmp.CreateEntry(name).Open());
            writer.Write(JsonConvert.SerializeObject(data));
        }
        JObject Layer(JToken? list)
        {
            var files = new JObject();
            if (list is JArray entries)
            foreach (var mod in entries)
            {
                var path = ((string?)mod["FullPath"] ?? "").Replace('\\','/').ToLowerInvariant();
                var ext = Path.GetExtension(path);
                if (ext is not (".avfx" or ".atex" or ".tex" or ".mdl" or ".mtrl"))
                    throw new InvalidDataException($"Unsupported TTMP2 resource: {path}");
                var offset = (int?)mod["ModOffset"] ?? -1;
                var size = (int?)mod["ModSize"] ?? 0;
                if (offset < 0 || size < 24 || offset > packed.Length - size) throw new InvalidDataException("Invalid TTMP2 range.");
                var key = (offset, size, ext);
                if (!cache.TryGetValue(key, out var name))
                {
                    var header = BitConverter.ToUInt32(packed, offset);
                    var type = BitConverter.ToUInt32(packed, offset+4);
                    var raw = BitConverter.ToUInt32(packed, offset+8);
                    var blocks = BitConverter.ToUInt32(packed, offset+20);
                    if (header < 24 || header >= size || type is < 2 or > 4 || raw == 0 || raw > 128 << 20 ||
                        (total += raw) > PmpPackage.MaxArchive || cache.Count >= 8192 ||
                        (type != 3 && blocks > (header - 24) / (type == 4 ? 20 : 8)))
                        throw new InvalidDataException("Invalid or oversized TTMP2 data block.");
                    using var sq = new SqPackStream(new MemoryStream(packed, offset, size, false), PlatformId.Win32);
                    var data = sq.ReadFile<FileResource>(0).Data;
                    if (data.Length != raw) throw new InvalidDataException($"Incomplete TTMP2 resource: {path}");
                    cache[key] = name = $"assets/{cache.Count:D4}{ext}";
                    using var asset = pmp.CreateEntry(name, CompressionLevel.Fastest).Open();
                    asset.Write(data);
                }
                files[path] = name;
            }
            return new JObject { ["Files"] = files, ["FileSwaps"] = new JObject(), ["Manipulations"] = new JArray() };
        }
        Json("meta.json", new { FileVersion = 3, Name = (string?)meta["Name"] ?? "TTMP2 placeable",
            Author = (string?)meta["Author"], Description = (string?)meta["Description"], Version = (string?)meta["Version"] });
        Json("default_mod.json", Layer(meta["SimpleModsList"]));
        var index = 0;
        foreach (var group in meta.SelectTokens("ModPackPages[*].ModGroups[*]"))
        {
            var type = (string?)group["SelectionType"];
            if (type is not ("Single" or "Multi") || group["OptionList"] is not JArray options ||
                options.Count is 0 or > 4096 || (type == "Multi" && options.Count > 64) || ++index > 128)
                throw new InvalidDataException("Unsupported TTMP2 choice group.");
            var choices = new JArray();
            ulong selected = 0;
            for (var i = 0; i < options.Count; i++)
            {
                var option = options[i];
                var layer = Layer(option["ModsJsons"]);
                layer["Name"] = (string?)option["Name"] ?? $"Option {i+1}";
                layer["Description"] = (string?)option["Description"] ?? "";
                layer["Priority"] = i;
                choices.Add(layer);
                if ((bool?)option["IsChecked"] == true)
                    selected = type == "Single" ? (ulong)i : selected | (1UL << i);
            }
            Json($"group_{index:D3}_options.json", new { Name = (string?)group["GroupName"] ?? $"Group {index}",
                Type = type, Priority = index, DefaultSettings = selected, Options = choices });
        }
        if (cache.Count == 0) throw new InvalidDataException("No supported minion assets in this TTMP2.");
    }
}
