using System.Numerics;

namespace VenueStudio;

// Positions in a layout are relative to its preview origin. Apply the relative
// transform to the final mesh, never to the editable pieces or to a previous bake.
internal readonly record struct StagePose(Vector3 Position, float Heading)
{
    // Keep the logical spawn pose for the preview. Mesh vertices are in
    // draw-object space, which may include a model offset, yaw or uniform scale.
    public Vector3? DrawPosition { get; init; }
    public float? DrawHeading { get; init; }
    public float? DrawScale { get; init; }
    private Vector3 MeshPosition => DrawPosition ?? Position;
    private float MeshHeading => DrawHeading ?? Heading;
    internal float Scale => DrawScale ?? 1f;

    public bool Valid => float.IsFinite(Position.LengthSquared()) && float.IsFinite(Heading) &&
        float.IsFinite(MeshPosition.LengthSquared()) && float.IsFinite(MeshHeading) && Scale is > .01f and < 100f;

    public bool Near(StagePose other) =>
        Vector3.DistanceSquared(MeshPosition, other.MeshPosition) < .015f * .015f &&
        MathF.Abs(MathF.IEEERemainder(MeshHeading - other.MeshHeading, MathF.Tau)) < .002f &&
        MathF.Abs(Scale - other.Scale) < .0001f;

    public StagePose RelativeTo(StagePose host)
    {
        var inverse = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -host.Heading);
        return new(Vector3.Transform(Position - host.Position, inverse), Heading - host.Heading);
    }

    public void AlignExport(Piece snapshot, StagePose host)
    {
        var offset = CheckedOffset(host);
        snapshot.Size /= host.Scale;
        snapshot.Position = offset.Position + Vector3.Transform(snapshot.Position / host.Scale,
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, offset.Heading));
        snapshot.Rotation.Y += offset.Heading * 180f / MathF.PI;
    }

    internal StagePose CheckedOffset(StagePose host)
    {
        var offset = RelativeTo(new StagePose(host.MeshPosition, host.MeshHeading));
        if (!host.Valid || !offset.Valid || offset.Position.LengthSquared() > 250 * 250)
            throw new InvalidOperationException("The saved preview is too far from the minion. Pin at your feet to relocate it.");
        return offset with { Position = offset.Position / host.Scale };
    }

    public byte[] Align(byte[] original, StagePose host)
    {
        var offset = CheckedOffset(host);
        if (Near(host)) return original;
        var bytes = (byte[])original.Clone();
        new PlaceableModel(bytes).Transform(offset.Position, Quaternion.CreateFromAxisAngle(Vector3.UnitY, offset.Heading),
            Vector3.Zero, Vector3.One / host.Scale);
        return bytes;
    }
}

internal sealed class WorldLock(StagePose origin, bool campfire, byte[] source, StagePose? appliedPose)
{
    public bool Campfire => campfire;
    private StagePose? candidate;
    private long stableSince;
    private long nextUpdate;

    public bool Aligned(StagePose pose) => appliedPose is { } last && last.Near(pose);

    public bool Ready(StagePose? current, long now)
    {
        if (current is not { Valid: true } pose || Aligned(pose))
        {
            candidate = null;
            return false;
        }
        if (candidate is not { } recent || !pose.Near(recent))
        {
            candidate = pose;
            stableSince = now;
            return false;
        }
        return now >= nextUpdate && now - stableSince >= 600;
    }

    public byte[] ModelAt(StagePose pose) => origin.Align(source, pose);

    public void Updated(StagePose pose, long now)
    {
        appliedPose = pose;
        candidate = null;
        nextUpdate = now + 2000;
    }
}
