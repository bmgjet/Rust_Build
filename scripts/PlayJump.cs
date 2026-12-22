using Godot;
using Vector3 = Godot.Vector3;

namespace RustBuild;

// Play mode jump (batch 13): 20 % higher than before so the player gets onto what the game lets you jump on.
// Before: 6.2 m/s take-off at 20 m/s² gravity → 0.96 m. Now 6.2·√1.2 = 6.79 m/s → 1.15 m (about 1.2 m at 60 fps, the
// step integration adds v·dt/2). The game's own limit: the server's anti-cheat allows 1.5 m of climb per jump
// (BasePlayer.JumpHeight / GetJumpHeight); the client's movement code is compiled (IL2CPP) and the player prefab carries
// no movement component in the bundles, so the exact client take-off speed can't be read — 1.15–1.2 m stays inside it.
public partial class Main
{
    float _playJumpSpeed = 6.2f * Mathf.Sqrt(1.2f);
    float _jumpLastPeak = -1f, _jumpTakeoffY, _jumpPeakY; bool _jumpAir; int _jumpCount;

    // PvpPlayTick: height of the last jump (feet at the top − feet at take-off), for the verifier and the numbers above.
    void PlayJumpTrack()
    {
        if (_player == null) return;
        float y = _player.GlobalPosition.Y;
        if (_player.IsOnFloor() || _playNoclip || _playLadder != null)
        {
            if (_jumpAir) { _jumpLastPeak = _jumpPeakY - _jumpTakeoffY; _jumpCount++; _jumpAir = false; }
            _jumpTakeoffY = y;
        }
        else if (!_jumpAir) { _jumpAir = true; _jumpPeakY = y; }
        else _jumpPeakY = Mathf.Max(_jumpPeakY, y);
    }
}
