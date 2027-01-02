using System.Numerics;
using System.Text;

namespace VenueStudio;

// AVFX uses reversed four-character tags, unpadded byte lengths and four-byte alignment.
// Parse only known containers. Model buffers, texture strings and timeline clips are opaque.
internal sealed class AvfxGraph
{
    private sealed record Block(string Tag, byte[] Data, int Offset)
    {
        public int Number => Data.Length switch
        {
            1 => Data[0], 4 => BitConverter.ToInt32(Data),
            _ => throw new InvalidDataException($"Unexpected AVFX index size: {Tag}.")
        };
    }

    private static List<Block> Read(byte[] data, int start = 0, int basis = 0)
    {
        var blocks = new List<Block>();
        for (int i = start; i < data.Length;)
        {
            if (data.Length - i < 8 || blocks.Count > 4096) throw new InvalidDataException("Invalid AVFX table.");
            var length = BitConverter.ToInt32(data, i + 4);
            if (length < 0 || length > data.Length - i - 8) throw new InvalidDataException("Invalid AVFX block.");
            var name = Encoding.ASCII.GetString(data.AsSpan(i,4).ToArray().Reverse().ToArray()).Trim('\0');
            blocks.Add(new(name, data.AsSpan(i+8, length).ToArray(), basis+i+8));
            i += 8 + ((length+3) & ~3);
        }
        return blocks;
    }

    private readonly List<Block> root;
    public AvfxGraph(byte[] data)
    {
        if (data.Length < 8 || data.Length > 16 << 20 || !data.AsSpan(0,4).SequenceEqual("XFVA"u8))
            throw new InvalidDataException("Expected a supported minion effect.");
        root = Read(data,8);
    }

    private Block Field(string tag) => root.FirstOrDefault(b => b.Tag == tag)
        ?? throw new InvalidDataException($"Missing AVFX {tag}.");
    private Vector3 RootVector(string prefix) => new(BitConverter.ToSingle(Field(prefix+"x").Data),
        BitConverter.ToSingle(Field(prefix+"y").Data), BitConverter.ToSingle(Field(prefix+"z").Data));

    private static Vector3 Vector(Block source, float fallback)
    {
        var value = new Vector3(fallback);
        foreach (var axis in Read(source.Data))
        {
            var i = "XYZ".IndexOf(axis.Tag, StringComparison.Ordinal);
            if (axis.Tag.Length != 1 || i < 0) continue;
            var keys = Read(axis.Data).First(b => b.Tag == "Keys").Data;
            if (keys.Length != 16) throw new InvalidDataException("Animated transform cannot be used as a fixed placement.");
            value[i] = BitConverter.ToSingle(keys,12);
        }
        return value;
    }

    private static Quaternion Rotation(Vector3 radians) =>
        Quaternion.CreateFromYawPitchRoll(radians.Y, radians.X, radians.Z);

    // The rising cloud has only a Z channel in the source. Give it the same
    // static XYZ format as a machine while preserving its animated scale and color.
    private byte[] PlaceCloud(byte[] data, Block mist, Block machine, Vector3 center)
    {
        var props = Read(mist.Data,0,mist.Offset);
        if (props.FirstOrDefault(b => b.Tag == "PrVT")?.Number != 8 ||
            props.FirstOrDefault(b => b.Tag == "Pos") is not { } pos) return data;
        var template = Read(machine.Data).Single(b => b.Tag == "Pos").Data;
        if (template.Length != 264 || pos.Data.Length is not (104 or 264) ||
            !template.AsSpan(0,24).SequenceEqual(pos.Data.AsSpan(0,24))) return data;
        if (pos.Data.Length == 104 && Vector(pos,0) is not { X: 0, Y: 0, Z: > 11.85f and < 11.86f })
            return data;

        var emitter = Field("Emit");
        var items = Read(emitter.Data,0,emitter.Offset).Where(b => b.Tag == "ItPr").ToArray();
        // This package repeats the earlier spawn records in each successive item.
        // Validate the entire sequence so unrelated effects are left untouched.
        int[] targets = [1,0,3,6,8,9,10];
        if (items.Length != targets.Length) return data;
        var chances = new List<int>();
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            if (item.Data.Length != (i+1)*312 ||
                (i > 0 && !item.Data.AsSpan().StartsWith(items[i-1].Data))) return data;
            var entries = Read(item.Data,0,item.Offset);
            if (!entries.Where(b => b.Tag == "TgtB").Select(b => b.Number).SequenceEqual(targets.Take(i+1)))
                return data;
            var chance = entries.FirstOrDefault(b => b.Tag == "CrPr");
            if (chance == null || chance.Data.Length != 4 || chance.Number is not (0 or 100)) return data;
            chances.Add(chance.Offset);
        }
        if (BitConverter.ToInt32(data,4) != data.Length-8)
            throw new InvalidDataException("Unexpected fog effect length.");
        var axes = Read(template).Where(b => b.Tag is "X" or "Y" or "Z").ToArray();
        if (axes.Length != 3) throw new InvalidDataException("Missing machine position.");
        for (int i = 0; i < 3; i++)
        {
            var axis = axes.Single(b => b.Tag == "XYZ"[i].ToString());
            var keys = Read(axis.Data,0,axis.Offset).Single(b => b.Tag == "Keys");
            if (keys.Data.Length != 16) throw new InvalidDataException("Expected a fixed machine position.");
            BitConverter.TryWriteBytes(template.AsSpan(keys.Offset+12),center[i]);
        }

        // Older exports suppressed this cloud. Restore only its spawn records.
        foreach (var offset in chances) BitConverter.TryWriteBytes(data.AsSpan(offset),100);
        var extra = template.Length - pos.Data.Length;
        if (extra != 0)
        {
            var expanded = new byte[data.Length+extra];
            data.AsSpan(0,pos.Offset).CopyTo(expanded);
            data.AsSpan(pos.Offset+pos.Data.Length).CopyTo(expanded.AsSpan(pos.Offset+template.Length));
            data = expanded;
            BitConverter.TryWriteBytes(data.AsSpan(4),data.Length-8);
            BitConverter.TryWriteBytes(data.AsSpan(mist.Offset-4),mist.Data.Length+extra);
            BitConverter.TryWriteBytes(data.AsSpan(pos.Offset-4),template.Length);
        }
        template.CopyTo(data,pos.Offset);
        return data;
    }

    // The twin machines use separate timeline binders. Bake their offsets into
    // existing fixed keys, leaving all tables, bindings and animated curves intact.
    public byte[]? PlaceMachines(byte[] data, Vector3 translation, Quaternion orientation, float yaw, Vector3 scale)
    {
        var particles = root.Where(b => b.Tag == "Ptcl").ToArray();
        var models = root.Where(b => b.Tag == "Modl").ToArray();
        if (particles.Length != 11 || models.Length != 4 || root.Count(b => b.Tag == "Emit") != 4 ||
            root.Count(b => b.Tag == "Bind") != 3 ||
            !Read(models[2].Data).Any(b => b.Tag == "VDrw" && b.Data.Length == 275400) ||
            RootVector("RvP") != Vector3.Zero || RootVector("RvR") != Vector3.Zero) return null;
        var original = RootVector("RvS");
        var resized = original * scale;
        if (!Layout.Within(resized,.00001f,1000)) throw new InvalidDataException("Invalid fog scale.");
        static List<Block> Children(Block b) => Read(b.Data,0,b.Offset);
        static Block Key(List<Block> props, string channel, string axis)
        {
            var curve = Children(props.Single(b => b.Tag == channel)).Single(b => b.Tag == axis);
            var keys = Children(curve).Single(b => b.Tag == "Keys");
            if (keys.Data.Length != 16) throw new InvalidDataException("Expected a fixed fog key.");
            return keys;
        }
        var center = Vector3.Zero;
        var writes = new List<(int Offset,float Value)>();
        foreach (var index in new[] { 0,3,5,6,7,8,9,10 })
        {
            var props = Children(particles[index]);
            if (index is 5 or 7 && (props.Single(p => p.Tag == "PrVT").Number != 5 ||
                Children(props.Single(p => p.Tag == "Data")).Single(b => b.Tag == "MdNo").Number != 2))
                throw new InvalidDataException("Unexpected fog machine model.");
            var point = Vector(props.Single(b => b.Tag == "Pos"),0);
            point = (translation + Vector3.Transform(point * resized,orientation)) / resized;
            if (index is 5 or 7) center += point * .5f;
            for (int a = 0; a < 3; a++)
                writes.Add((Key(props,"Pos","XYZ"[a].ToString()).Offset+12,point[a]));
            var turn = Key(props,"Rot","Y");
            writes.Add((turn.Offset+12,BitConverter.ToSingle(turn.Data,12) + yaw * MathF.PI / 180));
        }
        for (var a = 0; a < 3; a++) writes.Add((Field("RvS"+"xyz"[a]).Offset,resized[a]));
        if (writes.Any(w => !float.IsFinite(w.Value) || Math.Abs(w.Value) > 100000))
            throw new InvalidDataException("Fog placement exceeds the supported range.");
        foreach (var (offset,value) in writes) BitConverter.TryWriteBytes(data.AsSpan(offset),value);
        return PlaceCloud(data,particles[1],particles[5],center);
    }

    public static Vector3[] Preview(byte[] data)
    {
        try
        {
            var graph = new AvfxGraph(data);
            return graph.Machines();
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException)
        { return []; }
    }

    private Vector3[] Machines()
    {
        var output = new List<Vector3>();
        var models = root.Where(b => b.Tag == "Modl").ToArray();
        // Appended machine models stay at the end of the table on re-import.
        if (models.Length < 4 || !Read(models[^2].Data).Any(b => b.Tag == "VDrw" && b.Data.Length == 275400))
            return [];
        var rootScale = RootVector("RvS");
        var rootRotation = Rotation(RootVector("RvR") * (MathF.PI / 180f));
        var origin = RootVector("RvP");
        foreach (var particle in root.Where(b => b.Tag == "Ptcl").TakeLast(11))
        {
            var props = Read(particle.Data);
            if (props.FirstOrDefault(p => p.Tag == "PrVT")?.Number != 5) continue;
            var slot = Read(props.First(p => p.Tag == "Data").Data).First(p => p.Tag == "MdNo").Number;
            if (slot != models.Length - 2) continue;
            var mesh = Read(models[slot].Data);
            var vertices = mesh.First(b => b.Tag == "VDrw").Data;
            var indices = mesh.First(b => b.Tag == "VIdx").Data;
            if (indices.Length % 6 != 0 || output.Count + indices.Length/2 > 24000) return [];
            var position = Vector(props.First(p => p.Tag == "Pos"),0);
            var size = Vector(props.First(p => p.Tag == "Scl"),1);
            var rotation = Rotation(Vector(props.First(p => p.Tag == "Rot"),0));
            for (int i = 0; i < indices.Length; i += 2)
            {
                var offset = BitConverter.ToUInt16(indices,i) * 36;
                if (offset + 6 > vertices.Length) return [];
                float Coordinate(int axis) => (float)BitConverter.ToHalf(vertices,offset + 2*axis);
                var point = new Vector3(Coordinate(0),Coordinate(1),Coordinate(2));
                point = position + Vector3.Transform(point * size, rotation);
                point = origin + Vector3.Transform(point * rootScale, rootRotation);
                if (!Layout.Within(point,-500,500)) return [];
                output.Add(point);
            }
        }
        return output.ToArray();
    }
}
