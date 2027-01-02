using System.Numerics;

namespace VenueStudio;

// All picking and transforms use the same minion-relative coordinates as StageModel.
internal readonly record struct StageView(Matrix4x4 ToClip, Matrix4x4 FromClip, Vector2 Offset, Vector2 Size)
{
    public bool Project(Vector3 point, out Vector2 pixel)
    {
        var p = Vector4.Transform(new Vector4(point, 1), ToClip);
        pixel = default;
        if (p.W <= .01f) return false;
        pixel = Offset + Size * .5f * (Vector2.One + new Vector2(p.X, -p.Y) / p.W);
        return float.IsFinite(pixel.X) && float.IsFinite(pixel.Y);
    }

    public StageRay Ray(Vector2 pixel)
    {
        var ndc = (pixel - Offset) * 2 / Size - Vector2.One;
        // A perspective camera's eye maps to (0,0,z,0), including reversed depth.
        var eye = Vector4.Transform(Vector4.UnitZ, FromClip);
        var origin = new Vector3(eye.X, eye.Y, eye.Z) / eye.W;
        var point = Vector4.Transform(new Vector4(ndc.X, -ndc.Y, .5f, 1), FromClip);
        var delta = new Vector3(point.X, point.Y, point.Z) - origin * point.W;
        return new StageRay(origin, Vector3.Normalize(delta));
    }

    public float HandleLength(Vector3 point)
    {
        var w = Vector4.Transform(new Vector4(point, 1), ToClip).W;
        var projection = new Vector3(ToClip.M12, ToClip.M22, ToClip.M32).Length();
        return Math.Clamp(160 * w / (Size.Y * projection), .015f, 30f);
    }
}

internal readonly record struct StageRay(Vector3 Origin, Vector3 Direction)
{
    public float Hit(Piece piece)
    {
        var inverse = Quaternion.Conjugate(piece.Orientation);
        var origin = Vector3.Transform(Origin - piece.Position, inverse);
        var direction = Vector3.Transform(Direction, inverse);
        // The two machine meshes are offset from their shared pivot. Pick the
        // actual triangles, so the empty gap is available to other placeables.
        if (piece.Import is { EffectMesh: true } effect)
        {
            origin /= piece.Size;
            direction /= piece.Size;
            var nearest = float.PositiveInfinity;
            var points = effect.Preview;
            for (int i = 0; i < points.Length; i += 3)
            {
                var a = points[i];
                var ab = points[i+1] - a;
                var ac = points[i+2] - a;
                var normal = Vector3.Cross(direction, ac);
                var determinant = Vector3.Dot(ab,normal);
                if (Math.Abs(determinant) < 1e-10f) continue;
                var delta = origin-a;
                var u = Vector3.Dot(delta,normal)/determinant;
                if (u < 0 || u > 1) continue;
                var q = Vector3.Cross(delta,ab);
                var v = Vector3.Dot(direction,q)/determinant;
                if (v < 0 || u+v > 1) continue;
                var distance = Vector3.Dot(ac,q)/determinant;
                if (distance > 0) nearest = Math.Min(nearest,distance);
            }
            return nearest;
        }
        var half = piece.Size * .5f;
        float near = 0, far = float.PositiveInfinity;
        for (int i = 0; i < 3; i++)
        {
            if (Math.Abs(direction[i]) < 1e-6f)
            {
                if (Math.Abs(origin[i]) > half[i]) return float.PositiveInfinity;
                continue;
            }
            var a = (-half[i] - origin[i]) / direction[i];
            var b = (half[i] - origin[i]) / direction[i];
            near = Math.Max(near, Math.Min(a, b));
            far = Math.Min(far, Math.Max(a, b));
            if (far < near) return float.PositiveInfinity;
        }
        return near;
    }

    public bool Plane(Vector3 center, Vector3 normal, out Vector3 delta)
    {
        delta = default;
        var dot = Vector3.Dot(Direction, normal);
        if (Math.Abs(dot) < .015f) return false;
        var t = Vector3.Dot(center - Origin, normal) / dot;
        if (t <= 0) return false;
        delta = Origin + t * Direction - center;
        return float.IsFinite(delta.LengthSquared());
    }
}

internal enum EditTool { Move, Rotate, Scale }

internal sealed class StageDrag(Piece piece, EditTool tool, int axis, Vector3 direction, StageRay start, Vector2 mouse,
    List<Piece>? stage = null)
{
    private readonly List<Piece>? baseline = stage?.Select(p => p.Copy()).ToList();
    public Piece Target => piece;
    public bool AtLimit { get; private set; }

    private void SetTransforms(List<Piece> source)
    {
        if (stage == null || stage.Count != source.Count) return;
        for (int i = 0; i < stage.Count; i++)
        {
            stage[i].Position = source[i].Position;
            stage[i].Rotation = source[i].Rotation;
            stage[i].Size = source[i].Size;
        }
    }

    private readonly Vector3 position = piece.Position;
    private readonly Vector3 rotation = piece.Rotation;
    private readonly Vector3 size = piece.Size;

    public void Restore()
    {
        if (baseline != null) SetTransforms(baseline);
        piece.Position = position;
        piece.Size = size;
        piece.Rotation = rotation;
    }

    public void Update(StageRay ray, Vector2 pixel)
    {
        if (baseline == null) { UpdateHandle(ray,pixel); return; }
        var previous = (piece.Position,piece.Rotation,piece.Size);
        UpdateHandle(ray,pixel);
        // A stage can contain arbitrarily rotated models. Keep their proportions
        // and spacing by applying a single factor even when pulling an axis box.
        if (tool == EditTool.Scale && axis != 3) piece.Size = new Vector3(piece.Size[axis]);
        try
        {
            SetTransforms(Layout.TransformAll(baseline,piece.Position-position,piece.Rotation,piece.Size.X));
            AtLimit = false;
        }
        catch (InvalidDataException)
        {
            (piece.Position,piece.Rotation,piece.Size) = previous;
            AtLimit = true;
        }
    }

    private void UpdateHandle(StageRay ray, Vector2 pixel)
    {
        if (tool == EditTool.Scale && axis == 3)
        {
            var factor = MathF.Exp((mouse.Y - pixel.Y) * .009f);
            var min = .01f / Math.Min(size.X, Math.Min(size.Y, size.Z));
            var max = 20f / Math.Max(size.X, Math.Max(size.Y, size.Z));
            piece.Size = Vector3.Clamp(size * Math.Clamp(factor, min, max), new(.01f), new(20));
            return;
        }
        if (tool == EditTool.Rotate)
        {
            if (!start.Plane(position, direction, out var from) || !ray.Plane(position, direction, out var to)) return;
            var angle = MathF.Atan2(Vector3.Dot(direction, Vector3.Cross(from, to)), Vector3.Dot(from, to));
            piece.Rotation = rotation;
            piece.Rotation[axis] = (rotation[axis] + angle * 180 / MathF.PI) % 360;
            return;
        }
        // Choose a plane containing the axis and facing the camera for the entire drag.
        var normal = axis == 3 ? Vector3.UnitY : Vector3.Cross(direction, Vector3.Cross(start.Direction, direction));
        if (normal.LengthSquared() < .001f) return;
        normal = Vector3.Normalize(normal);
        if (!start.Plane(position, normal, out var a) || !ray.Plane(position, normal, out var b)) return;
        var distance = Vector3.Dot(b - a, direction);
        if (tool == EditTool.Scale)
        {
            piece.Size = size;
            piece.Size[axis] = Math.Clamp(size[axis] + 2 * distance, .01f, 20f);
        }
        else
        {
            var delta = axis == 3 ? new Vector3(b.X - a.X, 0, b.Z - a.Z) : direction * distance;
            piece.Position = Vector3.Clamp(position + delta, new(-30), new(30));
        }
    }
}
