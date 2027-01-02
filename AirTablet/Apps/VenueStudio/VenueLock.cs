using System.Numerics;
using AutoGreet.Services;
using AirTablet.UI;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using S = AirTablet.DalamudServices;

namespace VenueStudio;

internal sealed partial class AirTabletModule
{
    private StageVenue? here;
    private uint checkedTerritory;
    private bool housingInterior;

    private unsafe StageVenue? ReadVenue()
    {
        if (!S.ClientState.IsLoggedIn || S.ObjectTable.LocalPlayer is not { } player ||
            S.Condition[ConditionFlag.BetweenAreas] || S.Condition[ConditionFlag.BetweenAreas51]) return null;
        uint zone = S.ClientState.TerritoryType;
        var world = player.CurrentWorld.RowId;
        if (zone == 0 || world == 0) return null;
        if (checkedTerritory != zone)
        {
            housingInterior = HousingDetector.IsHousingInterior(zone) ||
                S.DataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRow(zone).TerritoryIntendedUse.RowId == 14;
            checkedTerritory = zone;
        }
        var manager = HousingManager.Instance();
        if (manager == null) return null;
        if (manager->IsInside())
        {
            var house = manager->GetCurrentIndoorHouseId();
            if (house.Id == 0) house = manager->GetCurrentHouseId();
            if (house.Id == 0 || house.WardIndex >= 30) return null;
            var room = manager->GetCurrentRoom();
            return new(world,zone,unchecked((ulong)house.Id),room > 0 ? room : house.RoomNumber,house.WardIndex);
        }
        if (housingInterior) return null;
        // Outdoor housing has a shared coordinate space per ward. Crossing a
        // plot boundary within that space must not move the stage.
        int ward = manager->GetCurrentWard();
        return new(world,zone,0,0,ward is >= 0 and < 30 ? ward : -1);
    }

    private void TrackVenue()
    {
        StageVenue? current;
        try { current = ReadVenue(); }
        catch (Exception ex)
        {
            if (here != null) S.Log.Warning(ex,"Pausing Venue Studio until location data is available.");
            current = null;
        }
        if (current == here) return;
        ResetMinion();
        here = current;
        anchor = null;
        editingWorld = false;
        drag = null;
        undo = null;
        nextPoll = shareCheck = 0;
        if (selectedShare is { } share && share.Venue != here) Run(PauseShare);
        if (snapshot != null && !snapshot.Matches(here))
        {
            worldLock = null;
            if (applied != Guid.Empty) Run(PauseStage);
        }
    }

    private bool UpdateAnchor()
    {
        if (here == null || S.ObjectTable.LocalPlayer is not { } player)
        {
            anchor = null;
            return false;
        }
        if (!layout.FollowMinion && layout.OriginTerritory != 0)
        {
            if (!layout.Matches(here)) { anchor = null; return false; }
            var saved = layout.WorldOrigin!.Value;
            anchor = saved.Position;
            heading = saved.Heading;
            return false;
        }
        var host = FindHost(layout.Campfire);
        if (host is { } current && (layout.FollowMinion || anchor == null))
        {
            anchor = current.Pose.Position;
            heading = current.Pose.Heading;
        }
        else if (anchor == null)
        {
            anchor = player.Position;
            heading = player.Rotation;
        }
        if (!layout.FollowMinion && layout.Pieces.Count > 0) SetOrigin(anchor.Value,heading);
        return layout.FollowMinion && host != null;
    }

    private void SetOrigin(Vector3 point, float facing)
    {
        if (here == null) throw new InvalidOperationException("Wait for the venue to finish loading.");
        layout.FollowMinion = false;
        layout.Venue = here;
        layout.OriginTerritory = here.Territory;
        layout.WorldOrigin = new StagePose(point,facing);
        anchor = point;
        heading = facing;
    }

    private void CaptureOrigin()
    {
        UpdateAnchor();
        if (here == null || anchor == null)
            throw new InvalidOperationException("Return to the saved venue or explicitly pin a new location.");
        if (!layout.FollowMinion && layout.OriginTerritory == 0) SetOrigin(anchor.Value,heading);
    }

    private void PinHere()
    {
        if (here != null && S.ObjectTable.LocalPlayer is { } player) SetOrigin(player.Position,player.Rotation);
    }

    private void DrawLockToggle()
    {
        var locked = !layout.FollowMinion;
        if (!ImGui.Checkbox("Lock to world", ref locked)) return;
        if (locked && layout.WorldOrigin == null && anchor is { } current && here != null)
        {
            SetOrigin(current,heading);
            return;
        }
        layout.FollowMinion = !locked;
        anchor = null;
        UpdateAnchor();
    }

    private void DrawVenueStatus()
    {
        if (layout.FollowMinion || layout.OriginTerritory == 0) return;
        if (layout.Venue == null && layout.WorldOrigin is { } saved)
        {
            ImGui.TextWrapped($"Enter the venue in territory {layout.OriginTerritory} to link this layout at its saved position and facing.");
            ImGui.BeginDisabled(here == null || here.Territory != layout.OriginTerritory);
            if (ImGui.Button("Link this venue and keep position"))
            {
                SetOrigin(saved.Position,saved.Heading);
                status = "Venue linked. Save the layout and update the stage to keep this link.";
            }
            TabletAppTheme.Tooltip("Bind this layout to the current venue at its saved position and facing.");
            ImGui.EndDisabled();
        }
        else if (!layout.Matches(here))
            ImGui.TextWrapped(layout.WorldOrigin == null ? "Missing position. Load last applied or pin the stage explicitly."
                : "Outside the saved venue. World preview and installation are paused. Pin at my feet relocates the layout.");
        else ImGui.TextDisabled($"Venue locked · World {here!.World} · Territory {here.Territory}" +
            (here.Ward >= 0 ? $" · Ward {here.Ward+1}" : "") + (here.Room > 0 ? $" · Room {here.Room}" : ""));
    }
}
