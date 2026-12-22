using System;
using System.Collections.Generic;
using System.IO;

namespace RustBuild;

// Reader for "<map>_oceanpatrol_1.dat" (newer servers cache BaseBoat.GenerateOceanPatrolPath(200) = TerrainMeta.Path.OceanPatrolFar,
// the cargo ship's loop around the island, next to the map). Protocol buffer: repeated field 1 = VectorData { 1: x, 2: y, 3: z }
// as 32-bit floats (fields at 0 are left out), Unity world space, normally y = 0. Plain C#.
public sealed class ServerOceanPatrol
{
    public const int CacheVersion = 1;
    public string Path;
    public readonly List<(float x, float y, float z)> Points = new();
    public float Length;

    public static string FileNameFor(string mapPath) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(mapPath) ?? "", System.IO.Path.GetFileNameWithoutExtension(mapPath) + "_oceanpatrol_" + CacheVersion + ".dat");

    public static ServerOceanPatrol Load(string path)
    {
        var p = Parse(File.ReadAllBytes(path));
        p.Path = path;
        return p;
    }

    static ulong Varint(byte[] d, ref int o, int end)
    {
        ulong v = 0; int shift = 0;
        while (true)
        {
            if (o >= end || shift > 63) throw new InvalidDataException("not an ocean patrol file (broken varint)");
            byte b = d[o++]; v |= (ulong)(b & 0x7f) << shift;
            if (b < 0x80) return v;
            shift += 7;
        }
    }

    static void Skip(byte[] d, ref int o, int end, int wire)
    {
        switch (wire)
        {
            case 0: Varint(d, ref o, end); break;
            case 1: o += 8; break;
            case 2: o += (int)Varint(d, ref o, end); break;
            case 5: o += 4; break;
            default: throw new InvalidDataException($"not an ocean patrol file (wire type {wire})");
        }
        if (o > end) throw new InvalidDataException("not an ocean patrol file (field runs past the end)");
    }

    public static ServerOceanPatrol Parse(byte[] d)
    {
        var r = new ServerOceanPatrol();
        int o = 0;
        while (o < d.Length)
        {
            ulong tag = Varint(d, ref o, d.Length);
            int field = (int)(tag >> 3), wire = (int)(tag & 7);
            if (field != 1 || wire != 2) { Skip(d, ref o, d.Length, wire); continue; }
            int len = (int)Varint(d, ref o, d.Length), end = o + len;
            if (len < 0 || end > d.Length) throw new InvalidDataException("not an ocean patrol file (point runs past the end)");
            float x = 0, y = 0, z = 0;
            while (o < end)
            {
                ulong t = Varint(d, ref o, end);
                int f = (int)(t >> 3), w = (int)(t & 7);
                if (w == 5 && f is >= 1 and <= 3)
                {
                    if (o + 4 > end) throw new InvalidDataException("not an ocean patrol file (short float)");
                    float v = BitConverter.ToSingle(d, o); o += 4;
                    if (f == 1) x = v; else if (f == 2) y = v; else z = v;
                }
                else Skip(d, ref o, end, w);
            }
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || Math.Abs(x) > 1e6 || Math.Abs(z) > 1e6) throw new InvalidDataException("not an ocean patrol file (point out of range)");
            r.Points.Add((x, y, z));
        }
        if (r.Points.Count < 2) throw new InvalidDataException($"not an ocean patrol file ({r.Points.Count} points)");
        for (int i = 0; i < r.Points.Count; i++)
        {
            var a = r.Points[i]; var b = r.Points[(i + 1) % r.Points.Count];
            r.Length += MathF.Sqrt((a.x - b.x) * (a.x - b.x) + (a.y - b.y) * (a.y - b.y) + (a.z - b.z) * (a.z - b.z));
        }
        return r;
    }
}
