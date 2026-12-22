using Godot;
using System.Collections.Generic;

namespace RustBuild;

// gen41: memory per Cave Generator build stage (process private bytes against the build's start), logged as "[cave] mem …",
// and the guard: a build that grows the editor by more than CvMemLimitMb stops, undoes what it placed and says why.
public partial class Main
{
    long CvMemLimitMb = 3072;
    long _cvMem0; readonly List<string> _cvMemLog = new();
    public string CvMemLast = "";

    void CvMemStart() { _cvMemLog.Clear(); _cvMem0 = MemPrivateBytes(); }
    void CvMemArm() { _placeMemLimit = _cvMem0 + CvMemLimitMb * 1048576; _placeMemHit = false; }
    void CvMemEnd() => _placeMemLimit = 0;
    bool CvMemOver() => _placeMemHit || MemPrivateBytes() - _cvMem0 > CvMemLimitMb * 1048576;
    string CvMemWhy() => $"stopped: the editor grew by more than {CvMemLimitMb / 1024} GB while building the cave ({CvMemSummary()}); nothing was placed";
    const string CvLoadingWhy = "not built: the map is still loading; build the cave when it has finished";
    long CvMemMark(string stage)
    {
        long d = (MemPrivateBytes() - _cvMem0) / 1048576;
        _cvMemLog.Add($"{stage} {d:+0;-0}");
        return d;
    }
    string CvMemSummary() => $"start {_cvMem0 / 1048576} MB; " + string.Join(", ", _cvMemLog);
}
