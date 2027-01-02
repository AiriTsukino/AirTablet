using System.Numerics;
using Dalamud.Bindings.ImGui;
using Control = FFXIVClientStructs.FFXIV.Client.Game.Control.Control;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;

namespace VenueStudio;

internal sealed partial class AirTabletModule
{
    private bool stageVisible;
    private bool editingWorld;
    private bool wholeStage;
    private Piece EditTarget() => wholeStage
        ? drag?.Target ?? new Piece { Position = Layout.Center(layout.Pieces), Size = Vector3.One }
        : layout.Pieces[selected];
    private EditTool tool;
    private StageDrag? drag;
    private StageDrag? undo;
    private static readonly Vector3[] Axes = [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
    private static readonly uint[] AxisColors = [0xff6666ff, 0xff80e86a, 0xffffaa52];

    public bool DrawWorldEditor()
    {
        if (!stageVisible || !preview || layout.Pieces.Count == 0)
            return false;

        try
        {
            var following = UpdateAnchor();
            var viewport = ImGui.GetMainViewport();
            if (anchor is not { } origin || !TryView(origin, heading, viewport.Pos, out var view))
            {
                editingWorld = false;
                drag = null;
                return false;
            }

            var mouse = ImGui.GetMousePos();
            var ray = view.Ray(mouse);
            if (drag != null)
            {
                if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                {
                    drag.Restore();
                    drag = null;
                }
                else if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
                {
                    undo = drag;
                    drag = null;
                }
                else drag.Update(ray, mouse);
            }

            // Use the game viewport explicitly even when the tablet is on another monitor.
            if (!editingWorld)
            {
                DrawStageOverlay(ImGui.GetBackgroundDrawList(viewport), view, ray.Origin);
                return false;
            }

            var piece = EditTarget();
            bool onScreen = view.Project(piece.Position, out var center) &&
                center.X >= viewport.Pos.X && center.Y >= viewport.Pos.Y &&
                center.X <= viewport.Pos.X + viewport.Size.X && center.Y <= viewport.Pos.Y + viewport.Size.Y;
            int handle = -1;
            Vector3 axis = default;
            // A transparent, non-interactive canvas keeps the geometry in the game
            // viewport without intercepting clicks on the rest of the game.
            ImGui.SetNextWindowViewport(viewport.ID);
            ImGui.SetNextWindowPos(viewport.Pos);
            ImGui.SetNextWindowSize(viewport.Size);
            const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoInputs |
                ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoDocking |
                ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus;
            var visible = ImGui.Begin("##VenueStudioCanvas", flags);
            try
            {
                if (visible)
                {
                    var draw = ImGui.GetWindowDrawList();
                    DrawStageOverlay(draw, view, ray.Origin);
                    if (onScreen)
                        handle = DrawHandles(draw, view, piece, center, mouse, ray, out axis);
                }
            }
            finally { ImGui.End(); }
            DrawEditBar(viewport, following, onScreen);
            if (!editingWorld) return false;

            if (drag != null)
            {
                ImGui.SetNextFrameWantCaptureMouse(true);
                return true;
            }

            if (ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) || ImGui.IsAnyItemActive() ||
                ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel) ||
                !ImGui.IsMouseHoveringRect(viewport.Pos, viewport.Pos + viewport.Size, false))
                return true;

            var hit = -1;
            var nearest = float.PositiveInfinity;
            for (var i = 0; i < layout.Pieces.Count; i++)
            {
                var depth = ray.Hit(layout.Pieces[i]);
                if (depth >= nearest) continue;
                nearest = depth;
                hit = i;
            }
            if (handle < 0 && hit < 0) return true;

            ImGui.SetNextFrameWantCaptureMouse(true);
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (!ImGui.IsMouseClicked(ImGuiMouseButton.Left)) return true;
            if (handle < 0)
            {
                if (!wholeStage) selected = hit;
                if (tool != EditTool.Move) return true;
                handle = 3;
            }
            drag = new StageDrag(EditTarget(),tool,handle,axis,ray,mouse,wholeStage ? layout.Pieces : null);
            return true;
        }
        catch
        {
            editingWorld = false;
            drag = null;
            preview = false;
            status = "World preview unavailable. Toggle World preview to retry.";
            throw;
        }
    }

    private static unsafe bool TryView(Vector3 origin, float heading, Vector2 offset, out StageView view)
    {
        view = default;
        var control = Control.Instance();
        var device = Device.Instance();
        if (control == null || device == null || device->Width == 0 || device->Height == 0) return false;
        Matrix4x4 camera = control->ViewProjectionMatrix;
        var matrix = Matrix4x4.CreateRotationY(heading) * Matrix4x4.CreateTranslation(origin) * camera;
        if (!Matrix4x4.Invert(matrix, out var inverse) || !float.IsFinite(inverse.M34) || inverse.M34 == 0)
            return false;
        view = new StageView(matrix, inverse, offset, new Vector2(device->Width, device->Height));
        return true;
    }

    private void DrawEditBar(ImGuiViewportPtr viewport, bool following, bool onScreen)
    {
        ImGui.SetNextWindowViewport(viewport.ID);
        ImGui.SetNextWindowPos(viewport.WorkPos + new Vector2(viewport.WorkSize.X / 2, 30),
            ImGuiCond.Appearing, new Vector2(.5f, 0));
        var flags = ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings |
                    ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking;
        if (ImGui.Begin("Venue Studio • World editor###AirTabletWorldEditor", ref editingWorld, flags))
        {
            if (ImGui.RadioButton("Move", tool == EditTool.Move)) tool = EditTool.Move;
            ImGui.SameLine();
            if (ImGui.RadioButton("Rotate", tool == EditTool.Rotate)) tool = EditTool.Rotate;
            ImGui.SameLine();
            if (ImGui.RadioButton("Scale", tool == EditTool.Scale)) tool = EditTool.Scale;
            ImGui.SameLine();
            ImGui.BeginDisabled(undo == null);
            if (ImGui.Button("Undo")) { undo?.Restore(); undo = null; }
            ImGui.EndDisabled();
            ImGui.SameLine();
            if (ImGui.Button("Done")) editingWorld = false;

            ImGui.Checkbox("Whole stage",ref wholeStage);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(175);
            if (ImGui.BeginCombo("##piece",wholeStage ? $"All {layout.Pieces.Count} pieces" : $"{selected + 1}. {layout.Pieces[selected].Name}"))
            {
                for (int i = 0; i < layout.Pieces.Count; i++)
                    if (ImGui.Selectable($"{i + 1}. {layout.Pieces[i].Name}", !wholeStage && selected == i)) { selected = i; wholeStage = false; }
                ImGui.EndCombo();
            }
            ImGui.SameLine();
            if (ImGui.Button("Pin at my feet")) PinHere();
            ImGui.SameLine();
            DrawLockToggle();
            ImGui.TextDisabled(following ? "Following minion" : "Pinned preview");
            ImGui.SameLine();
            ImGui.TextUnformatted(drag?.AtLimit == true ? "Stage size or position limit reached." :
                !onScreen ? "Turn toward the selection." : tool switch
            {
                EditTool.Move when wholeStage => "Drag any piece or pull an arrow to move all.",
                EditTool.Scale when wholeStage => "Pull any box or the center to resize all uniformly.",
                EditTool.Move => "Drag a piece on XZ or pull an arrow.",
                EditTool.Rotate => "Drag a colored ring.",
                _ => "Drag a box or pull the center up to grow.",
            });
            var p = EditTarget();
            var v = tool == EditTool.Move ? p.Position : tool == EditTool.Rotate ? p.Rotation : p.Size;
            ImGui.TextUnformatted($"X {v.X:0.00}     Y {v.Y:0.00}     Z {v.Z:0.00}     •     Right-click cancels a drag");
        }
        ImGui.End();
        if (!editingWorld) { drag = null; undo = null; wholeStage = false; }
    }

    private void DrawStageOverlay(ImDrawListPtr draw, StageView view, Vector3 eye)
    {
        faces.Clear();
        Span<Vector3> corners = stackalloc Vector3[8];
        Span<Vector2> pixels = stackalloc Vector2[8];
        Span<bool> front = stackalloc bool[8];
        for (int n = 0; n < layout.Pieces.Count; n++)
        {
            var piece = layout.Pieces[n];
            if (DrawImportedGeometry(piece, (editingWorld && wholeStage) || n == selected, Quaternion.Identity, eye, default, 1, view)) continue;
            for (int i = 0; i < 8; i++)
            {
                corners[i] = piece.Corner(i);
                front[i] = view.Project(corners[i], out pixels[i]);
            }
            for (int f = 0; f < 24; f += 4)
            {
                var indices = StageModel.Faces.Slice(f, 4);
                var a = indices[0];
                var b = indices[1];
                var c = indices[2];
                var d = indices[3];
                if (!front[a] || !front[b] || !front[c] || !front[d]) continue;
                var normal = Vector3.Normalize(Vector3.Cross(corners[b] - corners[a], corners[d] - corners[a]));
                if (Vector3.Dot(eye - corners[a], normal) <= 0) continue;
                var depth = Vector3.DistanceSquared(eye, (corners[a] + corners[c]) * .5f);
                var ab = pixels[b] - pixels[a];
                var ad = pixels[d] - pixels[a];
                if (ab.X * ad.Y < ab.Y * ad.X) (b, d) = (d, b);
                faces.Add(new(pixels[a], pixels[b], pixels[c], pixels[d], depth, Shade(piece, normal), (editingWorld && wholeStage) || n == selected));
            }
        }
        faces.Sort(static (a,b) => b.Depth.CompareTo(a.Depth));
        foreach (var face in faces)
            RenderFace(draw, face, .69f);
    }

    private int DrawHandles(ImDrawListPtr draw, StageView view, Piece piece, Vector2 center,
        Vector2 mouse, StageRay ray, out Vector3 axis)
    {
        var length = view.HandleLength(piece.Position);
        var best = 10f;
        int handle = -1;
        axis = default;
        for (var i = 0; i < 3; i++)
        {
            var direction = Axes[i];
            var color = AxisColors[i];
            if (tool == EditTool.Scale) direction = Vector3.Transform(direction, piece.Orientation);
            if (tool == EditTool.Rotate)
            {
                // Rotation fields are yaw (Y), pitch (X), then roll (Z).
                if (i == 0) direction = Vector3.Transform(direction, Quaternion.CreateFromAxisAngle(Vector3.UnitY, piece.Rotation.Y * MathF.PI / 180));
                if (i == 2) direction = Vector3.Transform(direction, piece.Orientation);
                var u = Vector3.Normalize(Vector3.Cross(direction, Math.Abs(direction.Y) < .9f ? Vector3.UnitY : Vector3.UnitX));
                var v = Vector3.Cross(direction, u);
                Vector2 last = default;
                bool wasVisible = false;
                for (int k = 0; k <= 64; k++)
                {
                    var angle = MathF.Tau * k / 64;
                    var point = piece.Position + length * (MathF.Cos(angle) * u + MathF.Sin(angle) * v);
                    bool visible = view.Project(point, out var pixel);
                    if (visible && wasVisible)
                    {
                        draw.AddLine(last, pixel, color, 3);
                        var dist = DistanceToLine(mouse, last, pixel);
                        if (dist < best && Math.Abs(Vector3.Dot(ray.Direction, direction)) > .015f)
                        {
                            best = dist;
                            handle = i;
                            axis = direction;
                        }
                    }
                    last = pixel;
                    wasVisible = visible;
                }
                continue;
            }
            if (!view.Project(piece.Position + direction * length, out var end) ||
                Vector2.DistanceSquared(center, end) < 225) continue;
            var along = Vector2.Normalize(end - center);
            var side = new Vector2(-along.Y, along.X);
            var distance = DistanceToLine(mouse, center + along * 12, end);
            if (distance < best) { best = distance; handle = i; axis = direction; }
            draw.AddLine(center, end, 0xbe101010, 6);
            draw.AddLine(center, end, color, 3);
            if (tool == EditTool.Move)
                draw.AddTriangleFilled(end + along * 6, end - along * 10 + side * 7, end - along * 10 - side * 7, color);
            else
                draw.AddRectFilled(end - new Vector2(6), end + new Vector2(6), color, 2);
            draw.AddText(end + along * 16 - new Vector2(4, 8), color, i == 0 ? "X" : i == 1 ? "Y" : "Z");
        }
        if (tool != EditTool.Rotate)
        {
            draw.AddCircleFilled(center, 9, 0xff202028);
            draw.AddCircleFilled(center, 6, 0xffffffff);
            if (Vector2.Distance(mouse, center) < 11) handle = 3;
        }
        return handle;
    }

    private static float DistanceToLine(Vector2 mouse, Vector2 a, Vector2 b)
    {
        var edge = b - a;
        var t = Math.Clamp(Vector2.Dot(mouse - a, edge) / Math.Max(.001f, edge.LengthSquared()), 0, 1);
        return Vector2.Distance(mouse, a + t * edge);
    }
}
