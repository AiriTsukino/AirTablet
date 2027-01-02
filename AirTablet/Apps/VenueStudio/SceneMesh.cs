using System.Numerics;
using System.Text;

namespace VenueStudio;

// Independent minion mods replace the same model. A combined scene needs a single
// mesh table, with each original vertex declaration and material assignment intact.
internal sealed class SceneMesh
{
    private readonly List<(PlaceableModel Source, PlaceableModel.Mesh Mesh, int Material)> meshes = [];
    private readonly List<string> materials = [];
    private Vector3 min = new(float.MaxValue);
    private Vector3 max = new(float.MinValue);

    public void Add(PlaceableModel source, string[] names)
    {
        min = Vector3.Min(min, source.Min);
        max = Vector3.Max(max, source.Max);
        foreach (var mesh in source.Meshes)
            meshes.Add((source, mesh, materials.Count + mesh.Material));
        materials.AddRange(names);
    }

    public byte[] Write()
    {
        int count = meshes.Count;
        if (count is 0 or > 64 || materials.Count > 64) throw new InvalidDataException("Too many meshes or materials to combine.");
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        void H(int value) => writer.Write(checked((ushort)value));
        void Z(int bytes) => writer.Write(new byte[bytes]);
        void Align() => Z((int)((8 - output.Position % 8) % 8));
        void Vec(Vector3 v) { writer.Write(v.X); writer.Write(v.Y); writer.Write(v.Z); writer.Write(1f); }
        var names = new[] { "n_body_a" }.Concat(materials).ToArray();
        var offsets = new List<int>();
        writer.Write(0x01000006);
        writer.Write(136 * count);
        Z(4);
        H(count); H(materials.Count);
        Z(48);
        writer.Write(0x101);
        foreach (var (source, mesh, _) in meshes) writer.Write(source.Data, mesh.Declaration, 136);

        H(names.Length); H(0); Z(4);
        int start = (int)output.Position;
        foreach (var name in names)
        {
            offsets.Add((int)output.Position - start);
            writer.Write(Encoding.UTF8.GetBytes(name));
            writer.Write((byte)0);
        }
        while (output.Position % 4 != 0) writer.Write((byte)0);
        int header = (int)output.Position;
        output.Position = start - 4;
        writer.Write(header - start);
        output.Position = header;
        writer.Write(Vector3.Max(Vector3.Abs(min), Vector3.Abs(max)).Length() + 1);
        H(count); H(0); H(count); H(materials.Count); H(1); H(count);
        Z(6); H(0x401); Z(20); H(2 * count); Z(10);
        // One LOD, one rigid submesh per material section.
        int lod = (int)output.Position;
        H(0); H(count); Z(4); writer.Write(100f);
        H(count); H(0); H(count); H(0); Z(4); H(count); H(0);
        Z(180 - 28);
        int table = (int)output.Position;
        Z(36 * count + 16 * count);
        for (int i = 1; i < names.Length; i++) writer.Write(offsets[i]);
        writer.Write(0);
        for (int i = 0; i < count; i++) { H(count); H(1); }
        Z(4 * count);
        writer.Write(count * 2);
        Z(count * 2);
        var pad = (int)((8 - (output.Position + 1) % 8) % 8);
        writer.Write((byte)pad); Z(pad);
        for (int i = 0; i < 5; i++)
        {
            if (i is 2 or 3) Z(32);
            else { Vec(min - new Vector3(.1f)); Vec(max + new Vector3(.1f)); }
        }
        var vertexStart = (int)output.Position;
        var streams = new (int First, int Second)[count];
        for (int i = 0; i < count; i++)
        {
            var (model, mesh, _) = meshes[i];
            streams[i].First = (int)output.Position - vertexStart;
            var first = model.Data.AsSpan(mesh.Position, mesh.Stride * mesh.Count).ToArray();
            // Bind rigid geometry to the selected host's body instead of retaining
            // indices into a different model's skeleton.
            for (int j = 0; j < mesh.Count; j++)
            {
                var skin = first.AsSpan((j + 1) * mesh.Stride - 8, 8);
                skin.Clear();
                skin[0] = 255;
            }
            writer.Write(first);
            streams[i].Second = (int)output.Position - vertexStart;
            writer.Write(model.Data, mesh.Attributes, mesh.AttributeStride * mesh.Count);
            Align();
        }

        int indexStart = (int)output.Position;
        for (int i = 0; i < count; i++)
        {
            var (model, mesh, material) = meshes[i];
            var index = ((int)output.Position - indexStart) / 2;
            writer.Write(model.Data, mesh.Indices, mesh.IndexCount * 2);
            Align();
            var end = output.Position;
            output.Position = table + 36*i;
            H(mesh.Count); H(0); writer.Write(mesh.IndexCount);
            H(material); H(i); H(1); H(i);
            writer.Write(index); writer.Write(streams[i].First); writer.Write(streams[i].Second); Z(4);
            writer.Write((byte)mesh.Stride); writer.Write((byte)mesh.AttributeStride); H(0x200);
            output.Position = table + 36*count + 16*i;
            writer.Write(index); writer.Write(mesh.IndexCount); Z(4); H(i); H(1);
            output.Position = end;
        }

        int length = (int)output.Length;
        output.Position = 8;
        writer.Write(vertexStart - 68 - 136 * count);
        output.Position = 16;
        writer.Write(vertexStart); writer.Write(length); writer.Write(length);
        writer.Write(indexStart); writer.Write(length); writer.Write(length);
        writer.Write(indexStart - vertexStart); Z(8);
        writer.Write(length - indexStart); Z(8);
        output.Position = lod + 32;
        writer.Write(indexStart); Z(8);
        writer.Write(indexStart - vertexStart); writer.Write(length - indexStart);
        writer.Write(vertexStart); writer.Write(indexStart);
        var result = output.ToArray();
        _ = new PlaceableModel(result);
        return result;
    }
}
