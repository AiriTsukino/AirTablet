using System.Numerics;

namespace VenueStudio;

internal sealed class Piece
{
    public List<ScheduledChange> Schedule = [];
    public ImportedItem? Import;
    public string Name = "Platform";
    public Vector3 Position = new(0, .1f, 0);
    public Vector3 Size = new(2, .2f, 2);
    public Vector3 Rotation;
    public Vector3 Tint = Vector3.One;

    public Piece Copy() => new()
    {
        Schedule = [..Schedule], Name = Name, Size = Size, Rotation = Rotation, Tint = Tint, Position = Position, Import = Import?.Copy()
    };

    [Newtonsoft.Json.JsonIgnore]
    public Quaternion Orientation => Quaternion.CreateFromYawPitchRoll(
        Rotation.Y * MathF.PI / 180, Rotation.X * MathF.PI / 180, Rotation.Z * MathF.PI / 180);

    public Vector3 Corner(int index) => Position + Vector3.Transform(new Vector3(
        (index & 1) == 0 ? -Size.X : Size.X,
        (index & 2) == 0 ? -Size.Y : Size.Y,
        (index & 4) == 0 ? -Size.Z : Size.Z) * .5f, Orientation);
}

internal sealed record StageVenue(uint World, uint Territory, ulong House, int Room, int Ward)
{
    [Newtonsoft.Json.JsonIgnore] public bool Valid => World != 0 && Territory != 0 && Room >= 0 && Ward >= -1;
}

internal sealed class Layout
{
    public string? DisplayName;
    public StageVenue? Venue;
    public Guid InstallRevision;
    public bool Matches(StageVenue? here) => here != null && Venue == here &&
        OriginTerritory == here.Territory && (FollowMinion || WorldOrigin is { Valid: true });

    public static Vector3 Center(List<Piece> pieces) =>
        pieces.Aggregate(Vector3.Zero,(sum,p) => sum + p.Position) / pieces.Count;

    // Validate the complete transformation before committing any piece.
    public static List<Piece> TransformAll(List<Piece> source, Vector3 move, Vector3 degrees, float scale)
    {
        if (source.Count == 0 || !float.IsFinite(scale) || scale <= 0) throw new InvalidDataException("Invalid stage size.");
        var center = Center(source);
        var rotation = new Piece { Rotation = degrees }.Orientation;
        var result = new Layout();
        foreach (var old in source)
        {
            var p = old.Copy();
            p.Position = center + move + Vector3.Transform((old.Position - center) * scale,rotation);
            p.Size *= scale;
            if (degrees != Vector3.Zero)
            {
                var m = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(rotation * old.Orientation));
                var horizontal = MathF.Sqrt(m.M31*m.M31 + m.M33*m.M33);
                var pitch = MathF.Atan2(-m.M32,horizontal);
                var yaw = horizontal > .00001f ? MathF.Atan2(m.M31,m.M33) : MathF.Atan2(-m.M13,m.M11);
                var roll = horizontal > .00001f ? MathF.Atan2(m.M12,m.M22) : 0;
                p.Rotation = new Vector3(pitch,yaw,roll) * (180 / MathF.PI);
            }
            result.Pieces.Add(p);
        }
        result.Validate();
        return result.Pieces;
    }
    public bool Campfire = true;
    public bool FollowMinion;
    public StagePose? WorldOrigin;
    public uint OriginTerritory;
    public List<Piece> Pieces = [];
    [Newtonsoft.Json.JsonIgnore]
    public string Path => Campfire
        ? "chara/monster/m8373/obj/body/b0001/model/m8373b0001.mdl"
        : "chara/monster/m8058/obj/body/b0001/model/m8058b0001.mdl";

    public static string ConflictMessage(Piece first, Piece second) =>
        $"Only one PMP or TTMP2 with effects can be used per minion. {first.Name} and {second.Name} both contain effects. Remove extra effect pieces before generating or updating, even if their effects are switched off.";

    public string? EffectConflict()
    {
        Piece? first = null;
        foreach (var piece in Pieces)
        {
            if (piece.Import?.HasEffects != true) continue;
            if (first != null) return ConflictMessage(first,piece);
            first = piece;
        }
        return null;
    }

    public void Validate()
    {
        if (Venue != null && (!Venue.Valid || Venue.Territory != OriginTerritory) || WorldOrigin is { Valid: false } || Pieces == null || Pieces.Count > StageModel.Limit || Pieces.Any(p =>
            p == null || p.Schedule == null || p.Schedule.Any(c => c == null || c.Minute is < 0 or >= 1440 || c.Group < 0) || string.IsNullOrEmpty(p.Name) || p.Name.Length > 32 ||
            (p.Import != null && (p.Import.Package == Guid.Empty || p.Import.Settings == null ||
            !Within(p.Import.SourceCenter, -500, 500) || !Within(p.Import.SourceSize, .01f, 1000))) ||
            !Within(p.Position, -30, 30) || !Within(p.Size, .01f, 20) ||
            !Within(p.Rotation, -360, 360) || !Within(p.Tint, 0, 1)))
            throw new InvalidDataException("Invalid piece or layout size.");
    }

    internal static bool Within(Vector3 v, float min, float max) =>
        v.X >= min && v.X <= max && v.Y >= min && v.Y <= max && v.Z >= min && v.Z <= max;
}

internal static class StageModel
{
    // Both supported models have a single two-stream mesh at each of three LODs.
    // Keep buffer sizes, skeleton, material and submesh ranges unchanged.
    public const int Limit = 50;
    // The cushion's smallest LOD has 292 vertices, allowing 12 boxes of 24 vertices.
    private const int Batch = 12;
    internal static ReadOnlySpan<int> Faces => [0,4,6,2, 1,3,7,5, 0,1,5,4, 2,6,7,3, 0,2,3,1, 4,5,7,6];
    private static readonly int[] Triangles = [0,1,2, 0,2,3];

    public static byte[] Bake(byte[] template, Layout layout)
    {
        layout.Validate();
        if (layout.Pieces.Count == 0) throw new InvalidOperationException("Add a piece first.");
        if (layout.Pieces.Count > Batch)
        {
            var combined = new SceneMesh();
            foreach (var batch in layout.Pieces.Chunk(Batch))
            {
                var part = new PlaceableModel(Bake(template, new Layout { Campfire = layout.Campfire, Pieces = batch.ToList() }), true);
                combined.Add(part, part.Materials.Select(x => "/" + x).ToArray());
            }
            return combined.Write();
        }
        var data = (byte[])template.Clone();
        int Int(int at) => BitConverter.ToInt32(data, at);
        int Short(int at) => BitConverter.ToUInt16(data, at);
        void Require(bool ok)
        {
            if (!ok) throw new InvalidDataException("Unsupported minion model revision. No mod was applied.");
        }
        Require(data.Length == (layout.Campfire ? 114620 : 80492) && Int(0) == 0x01000006 &&
            Short(12) == 3 && data[64] == 3 && Int(480) == 40 && Short(528) == 3 &&
            Short(532) == (layout.Campfire ? 6 : 3) && Int(16) == (layout.Campfire ? 1180 : 1164));

        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        for (int lod = 0; lod < 3; lod++)
        {
            var mesh = 760 + 36 * lod;
            var declaration = 68 + 136 * lod;
            var count = Short(mesh);
            var indices = Int(mesh + 4);
            var positions = Int(16 + lod * 4);
            var attributes = positions + Int(mesh + 24);
            var indexStart = Int(28 + lod * 4);
            var submesh = (layout.Campfire ? 872 : 868) + Short(mesh + 10) * 16;
            Require(Int(declaration) == 0x000e0000 && Int(declaration + 24) == 0x030e0001 &&
                Int(mesh + 32) == 0x02001810 && Int(mesh + 16) == 0 && Int(mesh + 20) == 0 &&
                positions >= Int(16) && count >= Batch * 24 && attributes == positions + count * 16 &&
                attributes + count * 24 <= indexStart && indices >= Batch * 36 &&
                Int(submesh) == 0 && Int(submesh + 4) >= Batch * 36 &&
                indexStart + (long)indices * 2 <= data.Length);
            // Unused indices form degenerate triangles, including the campfire's optional detail submesh.
            Array.Clear(data, indexStart, indices * 2);
            var vertex = 0;
            var index = indexStart;
            foreach (var piece in layout.Pieces)
            {
                for (int face = 0; face < 24; face += 4)
                {
                    var start = piece.Corner(Faces[face]);
                    var tangent = Vector3.Normalize(piece.Corner(Faces[face + 1]) - start);
                    var bitangent = Vector3.Normalize(piece.Corner(Faces[face + 3]) - start);
                    var normal = Vector3.Cross(tangent, bitangent);
                    foreach (var i in Triangles)
                    {
                        BitConverter.TryWriteBytes(data.AsSpan(index), (ushort)(vertex + i));
                        index += 2;
                    }
                    for (int i = 0; i < 4; i++, vertex++)
                    {
                        var point = piece.Corner(Faces[face + i]);
                        min = Vector3.Min(min, point);
                        max = Vector3.Max(max, point);
                        var pos = positions + 16 * vertex;
                        var attr = attributes + 24 * vertex;
                        Half4(data, pos, point, 1);
                        data.AsSpan(pos + 8, 8).Clear();
                        data[pos + 8] = 255; // rigid weight on the first body bone
                        Half4(data, attr, normal, 0);
                        Color(data, attr + 8, bitangent * .5f + new Vector3(.5f));
                        Color(data, attr + 12, piece.Tint);
                        // Sample a small opaque region of the original material.
                        var uv = layout.Campfire ? new Vector2(.857f, .314f) : new Vector2(.794f, .49f);
                        uv += new Vector2(i is 1 or 2 ? .01f : 0, i >= 2 ? .01f : 0);
                        Half4(data, attr + 16, new Vector3(uv, -1), 2);
                    }
                }
            }
        }

        BitConverter.TryWriteBytes(data.AsSpan(524), Vector3.Max(Vector3.Abs(min), Vector3.Abs(max)).Length() + 1);
        var bounds = layout.Campfire ? 1020 : 972;
        foreach (var offset in new[] { bounds, bounds + 32, bounds + 128 })
        {
            WriteBounds(data, offset, min - Vector3.One);
            WriteBounds(data, offset + 16, max + Vector3.One);
        }
        return data;
    }

    private static void WriteBounds(byte[] data, int offset, Vector3 value)
    {
        BitConverter.TryWriteBytes(data.AsSpan(offset), value.X);
        BitConverter.TryWriteBytes(data.AsSpan(offset + 4), value.Y);
        BitConverter.TryWriteBytes(data.AsSpan(offset + 8), value.Z);
    }

    private static void Half4(byte[] data, int offset, Vector3 value, float w)
    {
        BitConverter.TryWriteBytes(data.AsSpan(offset), (Half)value.X);
        BitConverter.TryWriteBytes(data.AsSpan(offset + 2), (Half)value.Y);
        BitConverter.TryWriteBytes(data.AsSpan(offset + 4), (Half)value.Z);
        BitConverter.TryWriteBytes(data.AsSpan(offset + 6), (Half)w);
    }

    private static void Color(byte[] data, int offset, Vector3 v)
    {
        data[offset] = (byte)(255 * Math.Clamp(v.X, 0, 1));
        data[offset + 1] = (byte)(255 * Math.Clamp(v.Y, 0, 1));
        data[offset + 2] = (byte)(255 * Math.Clamp(v.Z, 0, 1));
        data[offset + 3] = 255;
    }
}
