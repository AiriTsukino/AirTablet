using System.Numerics;
using System.Text;

namespace VenueStudio;

// Static, skinned v6 minion models with standard position and normal streams.
internal sealed class PlaceableModel
{
    public readonly byte[] Data;
    public readonly List<Mesh> Meshes = [];
    public readonly string[] Materials;
    public Vector3 Min { get; private set; } = new(float.MaxValue);
    public Vector3 Max { get; private set; } = new(float.MinValue);
    private readonly int header, bounds;
    public sealed record Mesh(int Declaration, int Count, int Position, int Stride, int Attributes, int AttributeStride,
        int Indices, int IndexCount, int Material, int PositionFormat, int NormalFormat);

    private int I(int p) => BitConverter.ToInt32(Data, p);
    private int H(int p) => BitConverter.ToUInt16(Data, p);
    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("Unsupported or invalid minion mesh. Expected standard v6 position, skin and normal streams.");
    }

    public PlaceableModel(byte[] data, bool stage = false)
    {
        Data = data;
        Require(data.Length >= 512 && I(0) == 0x01000006 && H(12) is > 0 and <= 128 && data[64] is >= 1 and <= 3);
        var strings = 68 + 136 * H(12);
        var names = strings + 8;
        header = checked(names + I(strings + 4));
        Require(header >= names && header < data.Length - 236 && H(header + 4) == H(12) &&
            H(header + 16) == 0 && H(header + 18) == 0 && H(header + 20) == 0);
        var count = H(12);
        var materialOffsets = header + 236 + count * 36 + H(header + 6) * 4 + H(header + 8) * 16;
        bounds = checked(I(16) - (4 + H(header + 12)) * 32);
        Require(bounds >= materialOffsets && I(16) < data.Length && H(header + 10) is > 0 and <= 128);
        Materials = new string[H(header + 10)];
        for (int i = 0; i < Materials.Length; ++i)
        {
            var start = checked(names + I(materialOffsets + 4 * i));
            Require(start >= names && start < header);
            var end = Array.IndexOf(data, (byte)0, start, header - start);
            Require(end > start);
            Materials[i] = Encoding.UTF8.GetString(data, start, end - start).TrimStart('/').ToLowerInvariant();
        }
        for (int lod = 0; lod < (stage ? 1 : data[64]); lod++)
        {
            var at = header + 56 + lod * 60;
            Require(H(at + 2) > 0 && H(at) + H(at + 2) <= count);
            for (int i = H(at); i < H(at) + H(at + 2); i++)
            {
                var decl = 68 + i * 136;
                var m = header + 236 + i * 36;
                int normal = -1;
                for (int j = decl; j < decl + 136 && data[j] != 255; j += 8)
                    if (data[j + 3] == 3 && data[j] == 1 && data[j+1] == 0) normal = data[j+2];
                var pos = data[decl + 2];
                var stride = data[m + 32];
                var stride2 = data[m + 33];
                Require(data[decl] == 0 && data[decl+1] == 0 && data[decl+3] == 0 &&
                    pos is 2 or 14 && normal is 2 or 14 && data[m+35] == 2 &&
                    stride == (pos == 2 ? 20 : 16) && stride2 >= (normal == 2 ? 16 : 12) &&
                    H(m+8) < Materials.Length && H(m) > 0 && I(m+4) > 0 && I(m+4) % 3 == 0);
                var mesh = new Mesh(decl, H(m), checked(I(16+lod*4) + I(m+20)), stride,
                    checked(I(16+lod*4) + I(m+24)), stride2, checked(I(28+lod*4) + I(m+16)*2),
                    I(m+4), H(m+8), pos, normal);
                Require(mesh.Position >= I(16) && mesh.Position + mesh.Count * (long)stride <= mesh.Attributes &&
                    mesh.Attributes + mesh.Count * (long)stride2 <= I(28+lod*4) &&
                    mesh.Indices >= I(28+lod*4) && mesh.Indices + 2L * mesh.IndexCount <= data.Length);
                for (int j = 0; j < mesh.IndexCount; j++) Require(H(mesh.Indices + 2*j) < mesh.Count);
                for (int j = 0; j < mesh.Count; j++)
                {
                    var p = Get(mesh.Position + stride*j, pos);
                    Require(Layout.Within(p, -500, 500));
                    Min = Vector3.Min(Min, p);
                    Max = Vector3.Max(Max, p);
                }
                if (lod == 0) Meshes.Add(mesh);
                else lower.Add(mesh);
            }
        }
        if (!stage) Require(Meshes.Count + lower.Count == count);
    }

    private readonly List<Mesh> lower = [];
    private Vector3 Get(int at, int format) => format == 2
        ? new(BitConverter.ToSingle(Data, at), BitConverter.ToSingle(Data, at+4), BitConverter.ToSingle(Data, at+8))
        : new((float)BitConverter.ToHalf(Data, at), (float)BitConverter.ToHalf(Data, at+2), (float)BitConverter.ToHalf(Data, at+4));

    private void Put(int at, int format, Vector3 value)
    {
        for (int i = 0; i < 3; i++)
            if (format == 2) BitConverter.TryWriteBytes(Data.AsSpan(at + 4*i), value[i]);
            else BitConverter.TryWriteBytes(Data.AsSpan(at + 2*i), (Half)value[i]);
    }

    public Vector3[] Preview()
    {
        // Cache normalized triangles, never archive handles or large texture buffers.
        var count = Meshes.Sum(m => m.IndexCount);
        if (count > 12000) return [];
        var center = (Min + Max) * .5f;
        var extent = Vector3.Max(Max - Min, new(.02f));
        var points = new Vector3[count];
        int p = 0;
        foreach (var mesh in Meshes)
            for (int i = 0; i < mesh.IndexCount; i++)
            {
                var index = H(mesh.Indices + i * 2);
                points[p++] = (Get(mesh.Position + mesh.Stride * index, mesh.PositionFormat) - center) / extent;
            }
        return points;
    }

    public void Transform(Piece piece)
    {
        var item = piece.Import!;
        Transform(piece.Position, piece.Orientation, item.SourceCenter, piece.Size / item.SourceSize);
    }

    public void Transform(Vector3 position, Quaternion rotation, Vector3 center, Vector3 scale)
    {
        Min = new(float.MaxValue);
        Max = new(float.MinValue);
        foreach (var mesh in Meshes.Concat(lower))
        {
            for (int i = 0; i < mesh.Count; i++)
            {
                int v = mesh.Position + mesh.Stride*i;
                var point = position + Vector3.Transform((Get(v, mesh.PositionFormat) - center) * scale, rotation);
                Require(Layout.Within(point, -1000, 1000));
                Put(v, mesh.PositionFormat, point);
                Min = Vector3.Min(Min, point);
                Max = Vector3.Max(Max, point);
                var attr = mesh.Attributes + mesh.AttributeStride*i;
                var normal = Vector3.Transform(Get(attr, mesh.NormalFormat) / scale, rotation);
                if (normal.LengthSquared() > .000001f) Put(attr, mesh.NormalFormat, Vector3.Normalize(normal));
                var tangent = attr + (mesh.NormalFormat == 2 ? 12 : 8);
                var packed = new Vector3(Data[tangent], Data[tangent+1], Data[tangent+2]) / 127.5f - Vector3.One;
                var value = Vector3.Normalize(Vector3.Transform(packed * scale, rotation));
                for (int k = 0; k < 3; k++) Data[tangent+k] = (byte)Math.Clamp((int)MathF.Round((value[k]+1)*127.5f), 0, 255);
            }
        }
        BitConverter.TryWriteBytes(Data.AsSpan(header), Vector3.Max(Vector3.Abs(Min), Vector3.Abs(Max)).Length() + 1);
        for (int i = bounds; i < I(16); i += 32)
        {
            if (i == bounds+64 || i == bounds+96) continue;
            Put(i, 2, Min - new Vector3(.1f));
            Put(i+16, 2, Max + new Vector3(.1f));
        }
    }
}
