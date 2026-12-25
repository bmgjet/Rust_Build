using System;
using System.Linq;
using System.Text.Json.Nodes;

namespace RustBuild;

// AI assistant tool (Mcp.cs): read a painted layer (splat, biome, topology, alpha) over an area as a grid, the counterpart of
// terrain_sample for heights and of paint's mask (same orientation: first row = north edge, first value = west edge).
public partial class Main
{
    void McpToolsLayerSample()
    {
        McpRegSync("layer_sample", "terrain", "Sample a painted layer",
            "Read a painted layer over an area as samples × samples values, rows from north to south, columns from west to east (default: the whole map at 33 × 33). " +
            "layer splat or biome with value (Grass, Arid, …): the weight 0-1 of that value; without value: the index in names of the strongest one (-1 = nothing painted). " +
            "layer topology with value (Forest, Road, …): 1 where the flag is set; without value: the flags as a bit mask (bit n = names[n]). layer alpha: 1 = hole. " +
            "Each sample is the nearest texel. For one point use terrain_info. Example: {\"layer\": \"splat\", \"shape\": \"map\", \"samples\": 65}.",
            McpS.Obj(new[] { "layer" }, ("layer", McpS.Str("Layer.", null, "splat", "biome", "topology", "alpha")), ("value", McpS.Str("Layer value name, as in paint (optional).")),
                ("samples", McpS.Int("Samples per side (2-513, default 33).", 2, 513, 33)), ("shape", McpS.Str("map (default), rect or circle (its bounding square).", "map", "map", "rect", "circle")),
                ("x", McpS.Num("circle x")), ("z", McpS.Num("circle z")), ("radius", McpS.Num("circle radius")),
                ("x0", McpS.Num("rect west x")), ("z0", McpS.Num("rect south z")), ("x1", McpS.Num("rect east x")), ("z1", McpS.Num("rect north z"))), "map", a =>
            {
                string layer = a.Str("layer"), val = a.Opt("value");
                string[] names = layer switch { "splat" => SplatLayerNames, "biome" => BiomeLayerNames.Take(Math.Max(1, _biomeChannels)).ToArray(), "topology" => TopologyLayerNames, "alpha" => new[] { "Alpha" }, _ => throw new McpArgException("layer must be splat, biome, topology or alpha") };
                int ch = val == null || layer == "alpha" ? -1 : Array.FindIndex(names, s => s.Equals(val, StringComparison.OrdinalIgnoreCase));
                if (val != null && layer != "alpha" && ch < 0) throw new McpArgException($"Unknown {layer} value '{val}'. Use one of: {string.Join(", ", names)}.");
                byte[] data = layer switch { "splat" => _splat, "biome" => _biomeMap?.data, "alpha" => _alphaMap?.data, _ => null };
                int res = layer switch { "splat" => _splatRes, "biome" => _biomeRes, "alpha" => _alphaRes, _ => _topoRes }, plane = res * res;
                if (res < 2 || (layer == "topology" ? _topo == null : data == null)) throw new McpArgException("this map has no " + layer + " layer");

                var ar = McpAreaOf(a, true);
                int n = Math.Clamp(a.Int("samples", 33), 2, 513);
                float h = McpHalf, mps = _heightSize / (float)res;
                float x0 = Math.Max(ar.X0, -h), x1 = Math.Min(ar.X1, h), z0 = Math.Max(ar.Z0, -h), z1 = Math.Min(ar.Z1, h);
                int planes = names.Length;
                var rows = new JsonArray();
                for (int r = 0; r < n; r++)
                {
                    int tr = Math.Clamp((int)MathF.Floor((h - (z1 - (z1 - z0) * r / (n - 1))) / mps), 0, res - 1);
                    var row = new JsonArray();
                    for (int c = 0; c < n; c++)
                    {
                        int b = tr * res + Math.Clamp((int)MathF.Floor((x0 + (x1 - x0) * c / (n - 1) + h) / mps), 0, res - 1);
                        if (layer == "topology") row.Add((JsonNode)(ch >= 0 ? (_topo[b] >> ch) & 1 : _topo[b]));
                        else if (layer == "alpha") row.Add((JsonNode)(data[b] < 128 ? 1 : 0));
                        else if (ch >= 0) row.Add((JsonNode)Math.Round(data[ch * plane + b] / 255.0, 2));
                        else
                        {
                            int best = -1, bv = 0;
                            for (int k = 0; k < planes; k++) if (data[k * plane + b] > bv) { bv = data[k * plane + b]; best = k; }
                            row.Add((JsonNode)best);
                        }
                    }
                    rows.Add(row);
                }
                var o = new JsonObject { ["layer"] = layer };
                if (ch >= 0) o["value"] = names[ch]; else if (layer != "alpha") o["names"] = McpJArr(names.Select(s => (JsonNode)JsonValue.Create(s)));
                o["x0"] = x0; o["x1"] = x1; o["z_north"] = z1; o["z_south"] = z0; o["step_m"] = R2((x1 - x0) / (n - 1)); o["texel_m"] = R2(mps); o["rows_north_to_south"] = rows;
                return McpResult.Of(o);
            });
    }
}
