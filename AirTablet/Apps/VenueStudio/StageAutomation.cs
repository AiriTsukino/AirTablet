using AirTablet.UI;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Shell;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;
using System.Numerics;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using S = AirTablet.DalamudServices;

namespace VenueStudio;

internal sealed partial class AirTabletModule
{
    private IDalamudPluginInterface appInterface = null!;
    private Configuration preferences = new();
    private (Guid Collection, DateTime Minute)? lastChecked;
    private long refreshAt, nextMinionCheck;
    private (Guid Collection, bool Campfire, StageVenue Venue, string Directory)? trackedStage;
    private readonly MinionWatch minionWatch = new();

    private Dictionary<string,ulong>? ScheduledValues(Layout stage,IReadOnlyDictionary<string,List<string>> settings,DateTime now)
    {
        var key = (watching,now.Date.AddHours(now.Hour).AddMinutes(now.Minute));
        if (lastChecked == key || !stage.Pieces.Any(piece => piece.Schedule.Count > 0)) return null;
        lastChecked = key;
        var minute = now.Hour * 60 + now.Minute;
        Dictionary<string,ulong>? due = null;
        foreach (var group in controls)
        {
            var change = stage.Pieces[group.PieceIndex].Schedule.Find(c => c.Enabled && c.Minute == minute && c.Group == group.GroupIndex);
            if (change == null || change.Value == group.Read(settings)) continue;
            if (group.Multi ? group.Choices.Length < 64 && change.Value >> group.Choices.Length != 0
                : change.Value >= (ulong)group.Choices.Length || group.Choices.Length < 2)
                throw new InvalidDataException($"Check the scheduled selection for {group.Name}.");
            (due ??= new())[group.Name] = change.Value;
        }
        return due;
    }

    private void RefreshScheduledStage(bool campfire, int count)
    {
        scheduleReport = $"{DateTime.Now:HH:mm} - Applied {count} scheduled setting(s).";
        status = scheduleReport;
        var refreshHost = FindHost(campfire) != null;
        try { new RedrawObject(S.PluginInterface).Invoke(0,RedrawType.Redraw); }
        finally
        {
            if (refreshHost) refreshAt = Environment.TickCount64 + 1500;
        }
    }

    private void DrawRefreshSetting()
    {
        var enabled = preferences.AutoRefresh;
        if (ImGui.Checkbox("Auto-refresh minion",ref enabled))
        {
            preferences.AutoRefresh = enabled;
            minionWatch.Reset();
            Run(() => appInterface.SavePluginConfig(preferences));
        }
        TabletAppTheme.Tooltip("Summon your stage minion once to start. If you walk away and it disappears, VenueStudio tries to summon it again. Turn this off before dismissing it remotely.");
        if (enabled) ImGui.TextWrapped("Applies to your active stage or shared layout. Summon the matching minion first.");
    }

    private void ResetMinion()
    {
        trackedStage = null;
        refreshAt = 0;
        minionWatch.Reset();
    }

    private static bool CanSummon() =>
        !S.Condition[ConditionFlag.InCombat] && !S.Condition[ConditionFlag.Mounted] &&
        !S.Condition[ConditionFlag.Casting] && !S.Condition[ConditionFlag.Occupied] &&
        !S.Condition[ConditionFlag.OccupiedInEvent] && !S.Condition[ConditionFlag.WatchingCutscene] &&
        !S.Condition[ConditionFlag.WatchingCutscene78] && !S.Condition[ConditionFlag.Unconscious] &&
        !S.Condition[ConditionFlag.BetweenAreas] && !S.Condition[ConditionFlag.BetweenAreas51];

    private unsafe void TickMinion()
    {
        long now = Environment.TickCount64;
        if (now < nextMinionCheck || (!preferences.AutoRefresh && refreshAt == 0)) return;
        nextMinionCheck = now + 250;
        if (here == null || S.ObjectTable.LocalPlayer is not { } player || player.Address == 0)
        {
            ResetMinion();
            return;
        }
        (Guid Collection,bool Campfire,StageVenue Venue,string Directory) active;
        if (applied != Guid.Empty && snapshot?.Matches(here) == true && installed != null && !incompatibleInstall)
            active = (applied,snapshot.Campfire,here,installed.DirectoryName);
        else if (applied == Guid.Empty && selectedShare?.Venue == here && sharedCollection != Guid.Empty && shareDirectory != null && shareLock != null)
            active = (sharedCollection,selectedShare.Campfire,here,shareDirectory);
        else
        {
            ResetMinion();
            return;
        }
        if (trackedStage != active)
        {
            minionWatch.Reset();
            trackedStage = active;
        }
        var host = FindHost(active.Campfire);
        if (refreshAt != 0)
        {
            if (now < refreshAt) return;
            if (host != null && applied == active.Collection)
            {
                refreshAt = 0;
                if (!automaticPlacement || worldLock == null || worldLock.Aligned(host.Value.Pose))
                    RedrawHost(host.Value);
                return;
            }
            if (now < refreshAt + 5000) return;
            refreshAt = 0;
        }
        if (!preferences.AutoRefresh) return;
        // A missing draw object during a redraw is not a dismissed minion.
        var companion = ((Character*)player.Address)->CompanionData.CompanionObject;
        if (companion != null && host == null)
        {
            var other = S.ObjectTable.CreateObjectReference((nint)companion);
            if (other != null && other.BaseId != (active.Campfire ? 414u : 66u)) minionWatch.Reset();
            return;
        }
        if (!minionWatch.ShouldSummon(now,player.Position,host?.Pose.Position,CanSummon())) return;
        Run(() =>
        {
            var pi = S.PluginInterface;
            var (valid,_,collection) = new GetCollectionForObject(pi).Invoke(0);
            if (!valid || collection.Id != active.Collection) return;
            var settings = new GetCurrentModSettings(pi).Invoke(active.Collection,active.Directory,"",true);
            if (settings.Item1 != PenumbraApiEc.Success || settings.Item2?.Item1 != true) return;
            var name = Hosts[active.Campfire ? 0 : 1];
            var shell = RaptureShellModule.Instance();
            var ui = UIModule.Instance();
            if (shell == null || ui == null) return;
            using var command = new Utf8String($"/minion \"{name}\"");
            shell->ExecuteCommandInner(&command,ui);
            status = $"Requested {name} after leaving minion range.";
        });
    }
}
