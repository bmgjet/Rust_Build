using Godot;

namespace RustBuild;

// Inspector transform fields vs. the selection. The fields were not refilled while one of them kept keyboard focus (clicking the 3-D view
// does not take focus away), so they kept the first prefab's numbers and the next Enter / Apply wrote them — position and
// all — onto the newly selected prefab. Now a selection change drops the unsubmitted edit, releases the field and refills
// the fields from the new selection; Apply never writes fields that were filled for another prefab.
public partial class Main
{
    Inst _inspFieldsFor;   // the prefab the numeric fields were last filled from

    bool InspFieldsStale()
    {
        if (_inspFieldsFor == null || _inspFieldsFor == _selected) return false;
        InspDropEdit();
        return true;
    }

    void InspDropEdit()
    {
        foreach (var le in new[] { _inspX, _inspY, _inspZ, _inspRotX, _inspRotY, _inspRotZ, _inspScaleX, _inspScaleY, _inspScaleZ })
            if (le != null && le.HasFocus()) le.ReleaseFocus();
        _inspPopulatedFor = null;
        PopulateInspectorFields();
    }

}
