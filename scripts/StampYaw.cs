using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using RustBuild.MapIO;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Custom prefab terrain stamp follows the group yaw (R / Shift+R while placing, procedural custom prefab rotation): the
// brush cell under a map texel is looked up in the group's local frame, the same frame the member props are placed in
// (groupXf = Basis(Up, yaw) at the click point). Before, the props turned and the captured terrain did not.
public partial class Main
{
    Basis _stampInv = Basis.Identity;   // inverse group rotation, set by StampBrushTerrain

    float StampRow(float dx, float dz, float mps, int r) { var l = _stampInv * new Vector3(dx, 0f, dz); return l.Z / mps + r; }
    float StampCol(float dx, float dz, float mps, int r) { var l = _stampInv * new Vector3(dx, 0f, dz); return l.X / mps + r; }



}
