namespace VenueStudio;

internal sealed partial class AirTabletModule
{
    // A different library ID isolates other copies, saved layouts and the live stage.
    private static int PrepareUpdate(Piece previous, Piece next, PmpPackage package, PmpGroup[] original, bool campfire)
    {
        var old = previous.Import!;
        var groups = package.Groups;
        var values = groups.Select(g => g.Default).ToArray();
        var unmatched = 0;
        for (int i=0;i<original.Length;i++)
        {
            var before = original[i];
            var target = MatchByName(original,groups,i,g => g.Name);
            var events = previous.Schedule.Where(c => c.Group == i).ToList();
            if (target < 0 || before.Multi != groups[target].Multi)
            {
                if (events.Count > 0) throw ScheduleMismatch(before.Name);
                unmatched++;
                continue;
            }
            var after = groups[target];
            ulong? Remap(ulong value, bool partial = false)
            {
                if (!before.Valid(value)) return null;
                ulong result = 0;
                for (int j=0;j<before.Options.Length;j++)
                {
                    if (before.Multi ? (value & (1UL << j)) == 0 : value != (ulong)j) continue;
                    int choice = MatchByName(before.Options,after.Options,j,o => (string?)o["Name"] ?? "");
                    if (choice < 0)
                    {
                        if (!partial || !before.Multi) return null;
                        unmatched++;
                        continue;
                    }
                    if (!before.Multi) return (ulong)choice;
                    result |= 1UL << choice;
                }
                return result;
            }
            if (Remap(old.Settings[i],true) is { } selection) values[target] = selection;
            else unmatched++;
            foreach (var change in events)
            {
                var choice = Remap(change.Value) ?? throw ScheduleMismatch(before.Name);
                next.Schedule.Add(change with { Group = target, Value = choice });
            }
        }
        if (next.Schedule.Count != previous.Schedule.Count) throw ScheduleMismatch(previous.Name);
        package.Configure(next,values,campfire,true);
        next.Position = previous.Position;
        next.Rotation = previous.Rotation;
        next.Tint = previous.Tint;
        next.Size = next.Import!.SourceSize == old.SourceSize ? previous.Size :
            previous.Size / old.SourceSize * next.Import.SourceSize;
        return unmatched;
    }

    private void CommitUpdate(Piece previous, Piece next, PmpGroup[] groups, int unmatched)
    {
        var index = layout.Pieces.IndexOf(previous);
        if (index < 0 || previous.Import is not { } old)
            throw new InvalidOperationException("The selected piece changed. Select it again and retry.");
        var candidate = new Layout { Pieces = [..layout.Pieces] };
        candidate.Pieces[index] = next;
        candidate.Validate();
        if (!old.HasEffects && next.Import!.HasEffects && candidate.EffectConflict() is { } conflict) throw new InvalidOperationException(conflict);
        groupCache[next.Import!.Package] = groups;
        layout.Pieces[index] = next;
        selected = index;
        undo = null;
        drag = null;
        scheduleEditor = null;
        status = $"{next.Name} updated. " + (unmatched == 0 ? "" :
            $"{unmatched} unmatched settings could not be carried over. Review the package defaults. ") +
            "Save the layout and update the applied mod.";
    }

    private static InvalidOperationException ScheduleMismatch(string name) =>
        new($"Update cancelled. A scheduled choice for {name} is missing. Edit or remove that entry first.");

    private static int MatchByName<T>(T[] from,T[] to,int index,Func<T,string> label)
    {
        var key = label(from[index]).Trim();
        bool Matches(T entry) => string.Equals(label(entry).Trim(),key,StringComparison.OrdinalIgnoreCase);
        var occurrence = from.Take(index).Count(Matches);
        for (var i=0;i<to.Length;i++)
            if (Matches(to[i]) && occurrence-- == 0) return i;
        return -1;
    }
}
