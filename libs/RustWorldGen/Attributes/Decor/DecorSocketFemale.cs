using System;

// Port of DecorSocketFemale (gizmo drawing trimmed). PlaceCliffs chains cliff pieces socket-to-socket.
public class DecorSocketFemale : PrefabAttribute
{
	protected override Type GetIndexedType()
	{
		return typeof(DecorSocketFemale);
	}
}
