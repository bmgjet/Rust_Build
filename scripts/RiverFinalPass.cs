extern alias wg;
using Godot;
using System;
using System.Linq;
using System.Collections.Generic;
using RF = wg::RustWorldGen.RiverFix;
using RDF = wg::RustWorldGen.RoadFix;
using SN = System.Numerics;

namespace RustBuild;

// river55: the last river pass of a generation (after Bridges, Road Clear and every other step that reshapes the ground):
// RiverFix (libs/RustWorldGen) on the editor's maps. The game's water map only gets the river meshes' own cells, and none
// where an embankment stood over the river when it was baked (a bridge dug the channel back later): you walk through those
// rivers dry. Every cell up to one past the river mesh edge gets the river's water level, and banks cut below the water
// (the mesh edge floating over dry ground) are raised back, never on rails, monuments or the sea. Then RoadFix: the game
// snaps a road mesh to the ground at its edges, so ground bulging above the edge-to-edge line (steep climbs, cliff sides)
// is lowered to it inside the road. One undo step.
public partial class Main
{
    public static bool RiverFinalPassOn = true;
    public string RiverFinalPassLast = "";

    public string RiverFinalPass(string tag)
    {
        RiverFinalPassLast = "";
        if (!RiverFinalPassOn || _world?.paths == null || _heightRaw == null || _heightRes < 2) return "";
        var rivers = _world.paths.Where(p => p?.nodes != null && p.nodes.Length >= 2 && (p.name ?? "").StartsWith("River", StringComparison.OrdinalIgnoreCase))
            .Select(p => new RF.River { Nodes = PathDrawNodes(p).Select(n => new SN.Vector3(n.x, n.y, n.z)).ToArray(), Width = p.width, RandomScale = p.randomScale, MeshOffset = p.meshOffset })
            .ToList();
        var roads = _world.paths.Where(p => p?.nodes != null && p.nodes.Length >= 2 && p.hierarchy < 2 && (p.name ?? "").StartsWith("Road", StringComparison.OrdinalIgnoreCase))
            .Select(p => new RDF.Road { Nodes = PathDrawNodes(p).Select(n => new SN.Vector3(n.x, n.y, n.z)).ToArray(), Width = p.width, RandomScale = p.randomScale })
            .ToList();
        if (rivers.Count == 0 && roads.Count == 0) return "";
        int res = _heightRes; var raw = _heightRaw; float half = _heightSize * 0.5f, mps = _heightSize / (res - 1f);
        var wb = PftWaterBlob(); bool water = wb?.data != null && wb.data.Length == res * res * 2;
        int Ed(int c) => (res - 1 - c / res) * res + c % res;   // Unity row-major -> editor rows (north first)
        float H(int c) => YOff + raw[Ed(c)] / 32766f * MaxH;
        float W(int c) => water ? YOff + BitConverter.ToInt16(wb.data, c * 2) / 32766f * MaxH : float.MaxValue;
        const int keep = 524288 | 1024 | 128;   // Rail, Monument, Ocean
        bool Keep(int c) { int t = TopoAtWorld(-half + (c % res) * mps, -(-half + (c / res) * mps)); return t > 0 && (t & keep) != 0; }
        const int keepBed = 524288 | 1024 | 2048 | 4096;   // gen58: the bed under the water keeps Rail, Monument, Road, Roadside ground (a ford stays a ford)
        bool KeepBed(int c) { int t = TopoAtWorld(-half + (c % res) * mps, -(-half + (c / res) * mps)); return t > 0 && (t & keepBed) != 0; }
        var fix = RF.Run(rivers, res, _heightSize, H, W, Keep, KeepBed);
        static short S(float h) => (short)Math.Clamp(MathF.Ceiling((h - YOff) / MaxH * 32766f), short.MinValue, short.MaxValue);
        static short SF(float h) => (short)Math.Clamp(MathF.Floor((h - YOff) / MaxH * 32766f), short.MinValue, short.MaxValue);
        var ops = new List<IUndoable>();
        int banks = RailTrackBedSculpt(fix.Height.ToDictionary(kv => Ed(kv.Key), kv => S(kv.Value)), ops, true);
        int beds = RailTrackBedSculpt(fix.Lower.ToDictionary(kv => Ed(kv.Key), kv => SF(kv.Value)), ops, true);
        int wet = 0;
        if (water && fix.Water.Count > 0)
        {
            var idx = new List<int>(); var ol = new List<byte>(); var nw = new List<byte>();
            foreach (var kv in fix.Water)
            {
                short s = S(kv.Value); int bi = kv.Key * 2;
                if (BitConverter.ToInt16(wb.data, bi) >= s) continue;
                idx.Add(bi); ol.Add(wb.data[bi]); nw.Add((byte)(s & 0xff));
                idx.Add(bi + 1); ol.Add(wb.data[bi + 1]); nw.Add((byte)((s >> 8) & 0xff));
                wet++;
            }
            if (idx.Count > 0) { var op = new PlanePaintOp(this, wb, "river water", idx.ToArray(), ol.ToArray(), nw.ToArray(), res); op.DoRedo(); ops.Add(op); }
        }
        // gen60: water standing over the open sea (a leftover river / lake stamp 20 m up over a −30 m sea bed): in the game the
        // sea there turned see-through and you were wet flying 20 m above it. Ocean ground well under the sea gets no water.
        int seaFix = 0;
        if (water)
        {
            var idx = new List<int>(); var ol = new List<byte>(); var nw = new List<byte>();
            short dry = S(YOff);
            for (int c = 0; c < res * res; c++)
            {
                if (W(c) <= 1.5f || H(c) > -1f || fix.Covered.Contains(c)) continue;   // a river's own mouth keeps its water
                int t = TopoAtWorld(-half + (c % res) * mps, -(-half + (c / res) * mps));
                if (t <= 0 || (t & 128) == 0 || (t & 1024) != 0) continue;   // ocean topology, not a monument
                int bi = c * 2;
                idx.Add(bi); ol.Add(wb.data[bi]); nw.Add((byte)(dry & 0xff));
                idx.Add(bi + 1); ol.Add(wb.data[bi + 1]); nw.Add((byte)((dry >> 8) & 0xff));
                seaFix++;
            }
            if (idx.Count > 0) { var op = new PlanePaintOp(this, wb, "water over the sea", idx.ToArray(), ol.ToArray(), nw.ToArray(), res); op.DoRedo(); ops.Add(op); }
            if (seaFix > 0) GD.Print($"[rivers] {seaFix} water texels over the open sea cleared");
        }
        const int keepRoad = 524288 | 1024;   // Rail, Monument
        var low = RDF.Run(roads, res, _heightSize, H, (x, z) => HeightAt(x, -z), c => { int t = TopoAtWorld(-half + (c % res) * mps, -(-half + (c / res) * mps)); return t > 0 && (t & keepRoad) != 0; }, out float lowMost);
        int roadTex = RailTrackBedSculpt(low.ToDictionary(kv => Ed(kv.Key), kv => SF(kv.Value)), ops, true);
        if (ops.Count > 0) Push(new CompositeOp("river water and banks, road surfaces", ops));
        RiverFinalPassLast = $"{tag}: {rivers.Count} rivers, {wet} water texels filled, {banks} bank texels raised (up to {fix.Most:0.00} m), {beds} bed texels put under the water (up to {fix.Deepest:0.00} m); {roads.Count} roads, {roadTex} texels lowered to the road surface (up to {lowMost:0.00} m)";
        GD.Print("[riverfinal] " + RiverFinalPassLast);
        var msg = new List<string>();
        if (wet + banks + beds > 0) msg.Add($"rivers: {wet} water texels filled, {banks} bank texels raised" + (beds > 0 ? $", {beds} bed texels under the water" : ""));
        if (roadTex > 0) msg.Add($"roads: {roadTex} texels lowered to the road surface");
        if (seaFix > 0) msg.Add($"water over the open sea cleared ({seaFix} texels)");
        return string.Join(" | ", msg);
    }
}
