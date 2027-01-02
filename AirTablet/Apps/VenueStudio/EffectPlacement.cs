using System.Numerics;

namespace VenueStudio;

// Prefer fixed keys for anchored fog machines. Other effects use root revision channels.
internal static class EffectPlacement
{
    public static byte[] Place(byte[] data, Piece piece) =>
        Transform(data, piece.Position, piece.Orientation, piece.Rotation, piece.Size);

    public static byte[] Align(byte[] source, StagePose origin, StagePose host)
    {
        var offset = origin.CheckedOffset(host);
        var bytes = source.ToArray();
        return Transform(bytes, offset.Position, Quaternion.CreateFromAxisAngle(Vector3.UnitY, offset.Heading),
            new Vector3(0, offset.Heading * 180 / MathF.PI, 0), Vector3.One / host.Scale);
    }

    private static byte[] Transform(byte[] data, Vector3 translation, Quaternion orientation, Vector3 angles, Vector3 scale)
    {
        if (data.Length < 8 || !data.AsSpan(0,4).SequenceEqual("XFVA"u8))
            throw new InvalidDataException("Invalid AVFX header.");
        var particles = 0;
        var fields = new int[9];
        for (int i = 8; i <= data.Length - 8;)
        {
            var size = BitConverter.ToInt32(data, i+4);
            if (size < 0 || size > data.Length - i - 8) throw new InvalidDataException("Invalid AVFX section.");
            if (data.AsSpan(i,4).SequenceEqual("lctP"u8)) particles++;
            if (size == 4 && data[i+2] == 'v' && data[i+3] == 'R')
            {
                int channel = "PRS".IndexOf((char)data[i+1]);
                int axis = "xyz".IndexOf((char)data[i]);
                if (channel >= 0 && axis >= 0) fields[channel*3 + axis] = i + 8;
            }
            i += 8 + ((size + 3) & ~3);
        }
        if (fields.Contains(0)) throw new InvalidDataException("This effect has no editable root transform.");
        if (particles == 11 && new AvfxGraph(data).PlaceMachines(data,translation,orientation,angles.Y,scale) is { } placed) return placed;
        float Read(int i) => BitConverter.ToSingle(data, fields[i]);
        var point = translation + Vector3.Transform(new Vector3(Read(0), Read(1), Read(2)) * scale, orientation);
        for (var i = 0; i < 3; i++)
        {
            BitConverter.TryWriteBytes(data.AsSpan(fields[i]), point[i]);
            BitConverter.TryWriteBytes(data.AsSpan(fields[3+i]), Read(3+i) + angles[i]);
            BitConverter.TryWriteBytes(data.AsSpan(fields[6+i]), Read(6+i) * scale[i]);
        }
        return data;
    }
}
