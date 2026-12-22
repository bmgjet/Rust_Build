using System;

// Port of DecorSocketMale (gizmo drawing trimmed). PlaceCliffs chains cliff pieces socket-to-socket.
public class DecorSocketMale : PrefabAttribute
{
	protected override Type GetIndexedType()
	{
		return typeof(DecorSocketMale);
	}
}
