using Godot;
using System;
using System.Linq;
using System.Collections.Generic;

namespace RustBuild;

// misc29: sign images can be rotated (0 / 90 / 180 / 270 or any angle) before the fit (crop / fit / stretch), so a tall
// picture can fill a wide sign. The rotation is baked into the stored frames (still the sign's texture size, so the server
// plugin needs nothing new); the texture remembers the angle (<texture rot="90">) for the window and for later changes. A new
// angle re-imports the picture when its file is still at hand, else turns the stored frames (one undo step either way).
public partial class Main
{
    SpinBox _extRot; bool _extRotSync;

    static float ExtRotNorm(float deg) { deg %= 360f; if (deg < 0) deg += 360f; return Mathf.Abs(deg - 360f) < 0.01f ? 0f : deg; }

    // clockwise as seen on the sign; free angles grow the canvas (transparent corners)
    static Image ExtRotate(Image src, float deg)
    {
        deg = ExtRotNorm(deg);
        if (deg == 0f) return src;
        var img = (Image)src.Duplicate();
        if (img.GetFormat() != Image.Format.Rgba8) img.Convert(Image.Format.Rgba8);
        if (deg == 90f) { img.Rotate90(ClockDirection.Clockwise); return img; }
        if (deg == 180f) { img.Rotate180(); return img; }
        if (deg == 270f) { img.Rotate90(ClockDirection.Counterclockwise); return img; }
        int sw = img.GetWidth(), sh = img.GetHeight();
        float a = Mathf.DegToRad(deg), c = Mathf.Cos(a), s = Mathf.Sin(a);
        int dw = Mathf.Max(1, Mathf.CeilToInt(Mathf.Abs(sw * c) + Mathf.Abs(sh * s))), dh = Mathf.Max(1, Mathf.CeilToInt(Mathf.Abs(sw * s) + Mathf.Abs(sh * c)));
        // keep big pictures reasonable (they are resized to the sign afterwards anyway)
        float k = Mathf.Min(1f, 2048f / Mathf.Max(dw, dh));
        if (k < 1f) { img.Resize(Mathf.Max(1, (int)(sw * k)), Mathf.Max(1, (int)(sh * k)), Image.Interpolation.Bilinear); sw = img.GetWidth(); sh = img.GetHeight(); dw = Mathf.Max(1, (int)(dw * k)); dh = Mathf.Max(1, (int)(dh * k)); }
        var sp = img.GetData(); var dp = new byte[dw * dh * 4];
        float scx = sw * 0.5f, scy = sh * 0.5f, dcx = dw * 0.5f, dcy = dh * 0.5f;
        System.Threading.Tasks.Parallel.For(0, dh, y =>
        {
            for (int x = 0; x < dw; x++)
            {
                float dx = x + 0.5f - dcx, dy = y + 0.5f - dcy;
                // inverse of a clockwise turn (image y points down)
                float fx = c * dx + s * dy + scx - 0.5f, fy = -s * dx + c * dy + scy - 0.5f;
                int x0 = (int)Mathf.Floor(fx), y0 = (int)Mathf.Floor(fy);
                float tx = fx - x0, ty = fy - y0;
                int o = (y * dw + x) * 4;
                for (int ch = 0; ch < 4; ch++)
                {
                    float v = 0f;
                    for (int j = 0; j < 2; j++)
                        for (int i = 0; i < 2; i++)
                        {
                            int px = x0 + i, py = y0 + j;
                            if (px < 0 || py < 0 || px >= sw || py >= sh) continue;
                            v += sp[(py * sw + px) * 4 + ch] * (i == 0 ? 1 - tx : tx) * (j == 0 ? 1 - ty : ty);
                        }
                    dp[o + ch] = (byte)Mathf.Clamp(Mathf.RoundToInt(v), 0, 255);
                }
            }
        });
        return Image.CreateFromData(dw, dh, false, Image.Format.Rgba8, dp);
    }

    float ExtWinRot() => _extRot == null ? 0f : ExtRotNorm((float)_extRot.Value);

    // hook: after the Fit row of the Entity Data window
    void ExtRotRow(VBoxContainer box)
    {
        var r = new HBoxContainer(); r.AddThemeConstantOverride("separation", 6);
        r.AddChild(new Label { Text = "Rotate" });
        _extRot = new SpinBox { Name = "SignRotate", MinValue = -360, MaxValue = 360, Step = 1, Suffix = "°", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = "Turn the picture clockwise before it is fitted onto the sign (any angle; 90° turns a tall picture onto a wide sign)" };
        _extRot.ValueChanged += v => { if (!_extRotSync) ExtSetRotation(_extWinFor, ExtWinSlot(), (float)v); };
        r.AddChild(_extRot);
        foreach (var (txt, d, tip) in new[] { ("⟲ 90°", -90f, "Turn 90° to the left"), ("⟳ 90°", 90f, "Turn 90° to the right") })
        {
            var b = new Button { Text = txt, FocusMode = Control.FocusModeEnum.None, TooltipText = tip };
            b.Pressed += () => _extRot.Value = ExtRotNorm((float)_extRot.Value + d);
            r.AddChild(b);
        }
        box.AddChild(r);
    }

    void ExtRotSync(ExtTexture t)
    {
        if (_extRot == null) return;
        _extRotSync = true;
        _extRot.Value = t?.Rot ?? 0f;
        _extRotSync = false;
    }

    // New angle for the image in `slot`. One undo step.
    string ExtSetRotation(Inst ins, int slot, float deg)
    {
        deg = ExtRotNorm(deg);
        if (ins == null || !_ext.TryGetValue(ins, out var rec)) return "no image";
        var t = rec.Tex(slot);
        if (t == null) return "no image";
        if (Mathf.Abs(ExtRotNorm(deg - t.Rot)) < 0.01f) return "unchanged";
        if (_extLastFile != null && _extLastFileFor == ins && _extLastFileSlot == slot && System.IO.File.Exists(_extLastFile) && _extWinFor == ins)
        {
            _extRotSync = true; _extRot.Value = deg; _extRotSync = false;
            return ExtSetImageFromFile(ins, slot, _extLastFile);
        }
        // turn the stored frames by the difference and fit them again
        float delta = deg - t.Rot;
        var nt = t.Clone(); nt.Rot = deg; nt.Frames = new List<ExtFrame>();
        foreach (var f in t.Frames)
        {
            var img = new Image();
            if (img.LoadPngFromBuffer(f.Png) != Error.Ok) return "a stored frame can't be read";
            nt.Frames.Add(new ExtFrame { Png = ExtFitImage(ExtRotate(img, delta), t.W, t.H, t.Fit).SavePngToBuffer(), DelayCs = f.DelayCs });
        }
        ExtEdit(ins, "rotate sign image", r => { r.Textures.RemoveAll(x => x.Slot == slot); r.Textures.Add(nt); });
        GD.Print($"[mapext] rotated slot {slot} to {deg:0.#}° ({nt.Frames.Count} frame(s), stored frames)");
        return $"rotated to {deg:0.#}°";
    }
}
