using System.Numerics;
using AirTablet.UI;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Enums;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using S = AirTablet.DalamudServices;

namespace VenueStudio;

internal sealed partial class AirTabletModule
{
    private Vector3? anchor;
    private float heading;
    private readonly record struct Host(StagePose Pose, int Index);

    // Use the local character's actual companion pointer. Slot 1 can also hold
    // mounts or ornaments and may be empty while the companion is elsewhere.
    private static unsafe Host? FindHost(bool campfire)
    {
        if (S.ObjectTable.LocalPlayer is not { } player || player.Address == 0) return null;
        var address = (nint)((Character*)player.Address)->CompanionData.CompanionObject;
        if (address == 0) return null;
        var minion = S.ObjectTable.CreateObjectReference(address);
        if (minion is not { ObjectKind: ObjectKind.Companion } ||
            minion.BaseId != (campfire ? 414u : 66u) ||
            S.ObjectTable[minion.ObjectIndex]?.Address != address) return null;
        var pose = new StagePose(minion.Position, minion.Rotation);
        var draw = ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)address)->DrawObject;
        if (draw == null || !pose.Valid) return null;
        Vector3 position = draw->Position;
        Quaternion rotation = draw->Rotation;
        Vector3 scale = draw->Scale;
        // Ignore transient, uninitialized transforms during summon and redraw.
        if (Vector3.DistanceSquared(position, pose.Position) > 25f || rotation.LengthSquared() is < .95f or > 1.05f)
            return null;
        var forward = Vector3.Transform(Vector3.UnitZ, rotation);
        if (new Vector2(forward.X, forward.Z).LengthSquared() < .01f) return null;
        pose = pose with
        {
            DrawPosition = position,
            DrawHeading = MathF.Atan2(forward.X, forward.Z),
            DrawScale = Math.Abs(scale.X - scale.Y) < .001f && Math.Abs(scale.X - scale.Z) < .001f ? scale.X : 1f,
        };
        return pose.Valid ? new Host(pose, minion.ObjectIndex) : null;
    }
    private float azimuth = -.65f;
    private float elevation = .48f;
    private float zoom = 1;
    private readonly List<PreviewFace> faces = new(StageModel.Limit * 6);
    private readonly record struct PreviewFace(Vector2 A, Vector2 B, Vector2 C, Vector2 D,
        float Depth, Vector3 Color, bool Selected, bool Triangle = false);

    private void DrawAnchorControls()
    {
        Beside("Lock to world",ImGui.GetFrameHeight());
        DrawLockToggle();
        TabletAppTheme.Tooltip("Keep the stage at its saved venue position. Clear to make the layout follow your minion.");
        Beside("Pin at my feet");
        if (ImGui.Button("Pin at my feet")) PinHere();
        TabletAppTheme.Tooltip("Move the layout origin to your current position and facing. Save and update to keep this location.");
        Beside("Auto-align",ImGui.GetFrameHeight());
        ImGui.Checkbox("Auto-align",ref automaticPlacement);
        TabletAppTheme.Tooltip("Realign the installed stage when your minion appears or moves.");
        DrawVenueStatus();
        if (!layout.FollowMinion && layout.OriginTerritory != 0 && !layout.Matches(here)) return;
        UpdateAnchor();
        if (!automaticPlacement) ImGui.TextDisabled("Auto-align paused.");
    }

    private void DrawLiveView()
    {
        ImGui.TextColored(TabletAppTheme.AccentHover,"Preview");
        var size = new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X), TabletAppTheme.Px(140f));
        var start = ImGui.GetCursorScreenPos();
        var center = start + size * .5f;
        ImGui.InvisibleButton("##orbit-stage", size);
        TabletAppTheme.Tooltip("Drag to orbit the preview without moving the pieces.");
        if (ImGui.IsItemActive())
        {
            var delta = ImGui.GetIO().MouseDelta;
            azimuth += delta.X * .012f;
            elevation = Math.Clamp(elevation + delta.Y * .012f, -1.53f, 1.53f);
        }
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(start, start + size, ImGui.GetColorU32(new Vector4(.06f, .08f, .12f, 1)), TabletAppTheme.Px(8f));
        draw.PushClipRect(start, start + size, true);
        try
        {
            var rotation = Quaternion.CreateFromYawPitchRoll(0, elevation, 0) *
                           Quaternion.CreateFromAxisAngle(Vector3.UnitY, azimuth);
            // Keep the origin in the frame so moving even a single part is visible.
            var min = Vector3.Zero;
            var max = Vector3.Zero;
            foreach (var piece in layout.Pieces)
            {
                if (piece.Import is { EffectMesh: true } item)
                {
                    var orientation = piece.Orientation;
                    foreach (var vertex in item.Preview)
                    {
                        var world = piece.Position + Vector3.Transform(vertex * piece.Size, orientation);
                        min = Vector3.Min(min,world);
                        max = Vector3.Max(max,world);
                    }
                }
                for (int i = 0; i < 8; i++)
                {
                    var point = piece.Corner(i);
                    min = Vector3.Min(min, point);
                    max = Vector3.Max(max, point);
                }

            }
            var focus = (min + max) * .5f;
            var span = Math.Max(3f, (max - min).Length());
            var scale = .88f * Math.Min(size.X, size.Y) * zoom / span;
            Vector3 View(Vector3 p) => Vector3.Transform(p - focus, rotation);
            Vector2 Screen(Vector3 p) => center + new Vector2(p.X, -p.Y) * scale;
            var step = MathF.Max(1f, MathF.Ceiling(span / 12f));
            for (int i = -12; i <= 12; i++)
            {
                var grid = ImGui.GetColorU32(new Vector4(.42f, .58f, .72f, i == 0 ? .65f : .18f));
                draw.AddLine(Screen(View(new(i * step, 0, -12 * step))), Screen(View(new(i * step, 0, 12 * step))), grid);
                draw.AddLine(Screen(View(new(-12 * step, 0, i * step))), Screen(View(new(12 * step, 0, i * step))), grid);
            }

            faces.Clear();
            Span<Vector3> vertices = stackalloc Vector3[8];
            for (int n = 0; n < layout.Pieces.Count; n++)
            {
                var piece = layout.Pieces[n];
                if (DrawImportedGeometry(piece, n == selected, rotation, focus, center, scale, null)) continue;
                for (int i = 0; i < 8; i++) vertices[i] = View(piece.Corner(i));
                for (int f = 0; f < 24; f += 4)
                {
                    var indices = StageModel.Faces.Slice(f, 4);
                    var a = vertices[indices[0]];
                    var b = vertices[indices[1]];
                    var c = vertices[indices[2]];
                    var d = vertices[indices[3]];
                    var normal = Vector3.Normalize(Vector3.Cross(b - a, d - a));
                    if (normal.Z <= .0001f) continue;
                    faces.Add(new(Screen(a), Screen(d), Screen(c), Screen(b), (a.Z + c.Z) / 2,
                        Shade(piece, normal), n == selected));
                }
            }
            faces.Sort(static (a,b) => a.Depth.CompareTo(b.Depth));
            foreach (var face in faces)
                RenderFace(draw, face, 1);
            if (layout.Pieces.Count == 0)
            {
                const string hint = "Add a piece to preview";
                draw.AddText(center - ImGui.CalcTextSize(hint) * .5f, ImGui.GetColorU32(Vector4.One), hint);
            }
        }
        finally { draw.PopClipRect(); }

        ImGui.SetNextItemWidth(Math.Max(1,size.X - ImGui.CalcTextSize("Reset view").X - ImGui.GetStyle().ItemSpacing.X - ImGui.GetStyle().FramePadding.X * 2));
        ImGui.SliderFloat("##Zoom", ref zoom, .3f, 4f, "%.1fx", ImGuiSliderFlags.AlwaysClamp);
        TabletAppTheme.Tooltip("Change the preview magnification without resizing the stage.");
        ImGui.SameLine();
        if (ImGui.Button("Reset view"))
        {
            azimuth = -.65f;
            elevation = .48f;
            zoom = 1;
        }
        TabletAppTheme.Tooltip("Restore the preview angle and zoom.");
    }

    private bool DrawImportedGeometry(Piece piece, bool highlight, Quaternion rotation, Vector3 focus,
        Vector2 center, float scale, StageView? world)
    {
        if (piece.Import?.Preview is not { Length: > 0 } points || faces.Count + points.Length / 3 > 12000)
            return false;
        var orientation = rotation * piece.Orientation;
        var offset = Vector3.Transform(piece.Position - focus, rotation);
        Vector3 Point(int i) => offset + Vector3.Transform(points[i] * piece.Size, orientation);
        Vector2 Screen(Vector3 v) => center + new Vector2(v.X, -v.Y) * scale;
        for (int i = 0; i < points.Length; i += 3)
        {
            var a = Point(i);
            var b = Point(i+1);
            var c = Point(i+2);
            var normal = Vector3.Cross(b - a, c - a);
            if (normal.LengthSquared() < 1e-14f) continue;
            normal = Vector3.Normalize(normal);
            var midpoint = (a+b+c) / 3;
            float depth;
            Vector2 x, y, z;
            if (world is { } view)
            {
                if (!view.Project(a + focus, out x) || !view.Project(b + focus, out y) || !view.Project(c + focus, out z)) continue;
                depth = midpoint.LengthSquared();
                if (Vector3.Dot(normal, midpoint) > 0) normal = -normal;
            }
            else
            {
                x = Screen(a); y = Screen(b); z = Screen(c);
                depth = midpoint.Z;
                if (normal.Z < 0) normal = -normal;
            }
            var area = (y.X - x.X) * (z.Y - x.Y) - (y.Y - x.Y) * (z.X - x.X);
            if (Math.Abs(area) < .001f) continue;
            if (area < 0) (y,z) = (z,y);
            var color = Shade(piece, normal) * (highlight ? new Vector3(.33f, .9f, 1f) : Vector3.One);
            faces.Add(new(x,y,z,default,depth,color,highlight,true));
        }
        return true;
    }

    private static void RenderFace(ImDrawListPtr draw, PreviewFace face, float opacity)
    {
        if (face.Triangle)
            draw.AddTriangleFilled(face.A, face.B, face.C, ImGui.GetColorU32(new Vector4(face.Color, opacity)));
        else
            DrawFace(draw, face.A, face.B, face.C, face.D, face.Color, face.Selected, opacity);
    }

    private static Vector3 Shade(Piece piece, Vector3 normal)
    {
        var light = Math.Clamp(.65f + .28f * normal.Y - .16f * normal.X + .06f * normal.Z, .24f, 1);
        return Vector3.Max(piece.Tint, new Vector3(.07f)) * light;
    }

    private static void DrawFace(ImDrawListPtr draw, Vector2 a, Vector2 b, Vector2 c, Vector2 d,
        Vector3 color, bool highlighted, float opacity)
    {
        draw.AddQuadFilled(a, b, c, d, ImGui.GetColorU32(new Vector4(color, opacity)));
        var edge = highlighted ? new Vector4(.2f, .9f, 1, 1) : new Vector4(.35f, .48f, .62f, .75f);
        draw.AddQuad(a, b, c, d, ImGui.GetColorU32(edge), TabletAppTheme.Px(highlighted ? 1.6f : 1f));
    }
}
