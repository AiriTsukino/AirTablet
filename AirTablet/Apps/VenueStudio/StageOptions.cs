using Newtonsoft.Json.Linq;

namespace VenueStudio;

// Multiple pieces share a single minion model. Penumbra stores the selections,
// Venue Studio composes them together instead of letting one MDL override another.
internal sealed record StageOption(int PieceIndex, int GroupIndex, string Name, bool Multi,
    string[] Choices, string[] Descriptions, ulong Default)
{
    public bool NeedsStudio { get; set; }
    public static StageOption[] Create(Layout stage, Func<Guid,PmpGroup[]> groups)
    {
        var result = new List<StageOption>();
        for (var i = 0; i < stage.Pieces.Count; i++)
        {
            var piece = stage.Pieces[i];
            if (piece.Import is not { } item) continue;
            var list = groups(item.Package);
            for (var j = 0; j < list.Length; j++)
            {
                var g = list[j];
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var choices = g.Options.Select((o, index) =>
                {
                    var label = ((string?)o["Name"] ?? "").Trim();
                    if (label.Length == 0) label = $"Option {index + 1}";
                    while (!used.Add(label)) label += $" ({index + 1})";
                    return label;
                }).ToArray();
                result.Add(new(i, j, $"{i+1:D2}.{j+1:D2} {piece.Name} - {g.Name}", g.Multi, choices,
                    g.Options.Select(o => (string?)o["Description"] ?? "").ToArray(), item.Settings[j]));
            }
        }
        return result.ToArray();
    }

    public ulong Value(Layout stage) => stage.Pieces[PieceIndex].Import!.Settings[GroupIndex];

    public string[] Selected(ulong value) => Multi
        ? Choices.Where((_, i) => (value & (1UL << i)) != 0).ToArray()
        : [Choices[(int)value]];

    public ulong Read(IReadOnlyDictionary<string,List<string>> values)
    {
        if (!values.TryGetValue(Name, out var names))
        {
            if (!Multi && Choices.Length == 1) return 0;
            throw new InvalidDataException($"Missing Penumbra group {Name}. Regenerate the stage.");
        }
        if (!Multi && names.Count != 1) throw new InvalidDataException($"Invalid selection for {Name}.");
        ulong value = 0;
        foreach (var name in names)
        {
            var index = Array.IndexOf(Choices, name);
            if (index < 0) throw new InvalidDataException($"Unknown choice in {Name}.");
            if (!Multi) return (ulong)index;
            value |= 1UL << index;
        }
        return value;
    }

    public JObject Manifest() => JObject.FromObject(new
    {
        Version = 0, Name, Description = NeedsStudio
            ? "Venue Studio required for this shape. Another placeable owns the minion model variants."
            : "Venue Studio - native Penumbra option.",
        Priority = 0, Type = Multi ? "Multi" : "Single", DefaultSettings = Default,
        Options = Choices.Select((name, index) => new
        {
            Name = name, Description = Descriptions[index], Priority = index,
            Files = new JObject(), FileSwaps = new JObject(), Manipulations = new JArray(),
        }).ToArray(),
    });
}
