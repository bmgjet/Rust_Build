using System.Collections.Generic;
using UnityEngine;

// Data subset of WorldSpline / TrainTrackSpline (decompiled): the serialized spline (local points/tangents) plus the
// track-connection bookkeeping CollateTrainTracks builds. Train movement, shared spline data (WorldSplineSharedData,
// dataIndex >= 0) and gizmos are not ported; none of it reaches the map file.

public class WorldSpline : MonoBehaviour
{
	public int dataIndex = -1;

	public Vector3[] points;

	public Vector3[] tangents;

	public float lutInterval = 0.25f;

	public bool HasPoints => points != null && points.Length >= 2 && tangents != null && tangents.Length == points.Length;

	public void SetAll(Vector3[] points, Vector3[] tangents, float lutInterval)
	{
		this.points = points;
		this.tangents = tangents;
		this.lutInterval = lutInterval;
	}

	public Vector3 GetStartPointWorld()
	{
		return base.transform.TransformPoint(points[0]);
	}

	public Vector3 GetEndPointWorld()
	{
		return base.transform.TransformPoint(points[points.Length - 1]);
	}

	public Vector3 GetStartTangentWorld()
	{
		return Vector3.Scale(base.transform.rotation * tangents[0], base.transform.localScale);
	}

	public Vector3 GetEndTangentWorld()
	{
		return Vector3.Scale(base.transform.rotation * tangents[tangents.Length - 1], base.transform.localScale);
	}
}

public class TrainTrackSpline : WorldSpline
{
	public enum TrackPosition
	{
		Next,
		Prev
	}

	public enum TrackOrientation
	{
		Same,
		Reverse
	}

	public class ConnectedTrackInfo
	{
		public readonly TrainTrackSpline track;

		public readonly TrackOrientation orientation;

		public readonly float angle;

		public ConnectedTrackInfo(TrainTrackSpline track, TrackOrientation orientation, float angle)
		{
			this.track = track;
			this.orientation = orientation;
			this.angle = angle;
		}
	}

	public bool isStation;

	public bool aboveGroundSpawn;

	public int hierarchy;

	public static List<TrainTrackSpline> SidingSplines = new List<TrainTrackSpline>();

	private readonly List<ConnectedTrackInfo> nextTracks = new List<ConnectedTrackInfo>();

	private int straightestNextIndex;

	private readonly List<ConnectedTrackInfo> prevTracks = new List<ConnectedTrackInfo>();

	private int straightestPrevIndex;

	public IReadOnlyList<ConnectedTrackInfo> NextTracks => nextTracks;

	public IReadOnlyList<ConnectedTrackInfo> PrevTracks => prevTracks;

	public void SetAll(Vector3[] points, Vector3[] tangents, TrainTrackSpline sourceSpline)
	{
		base.points = points;
		base.tangents = tangents;
		lutInterval = sourceSpline.lutInterval;
		isStation = sourceSpline.isStation;
		aboveGroundSpawn = sourceSpline.aboveGroundSpawn;
		hierarchy = sourceSpline.hierarchy;
	}

	public void AddTrackConnection(TrainTrackSpline track, TrackPosition p, TrackOrientation o)
	{
		List<ConnectedTrackInfo> list = ((p == TrackPosition.Next) ? nextTracks : prevTracks);
		for (int i = 0; i < list.Count; i++)
		{
			if (list[i].track == track)
			{
				return;
			}
		}
		Vector3 position = ((p == TrackPosition.Next) ? points[points.Length - 2] : points[0]);
		Vector3 position2 = ((p == TrackPosition.Next) ? points[points.Length - 1] : points[1]);
		Vector3 vector = base.transform.TransformPoint(position2) - base.transform.TransformPoint(position);
		Vector3 initialVector = GetInitialVector(track, p, o);
		float num = Vector3.SignedAngle(vector, initialVector, Vector3.up);
		int j;
		for (j = 0; j < list.Count && !(list[j].angle > num); j++)
		{
		}
		list.Insert(j, new ConnectedTrackInfo(track, o, num));
		int num2 = int.MaxValue;
		for (int k = 0; k < list.Count; k++)
		{
			num2 = Mathf.Min(num2, list[k].track.hierarchy);
		}
		float num3 = float.MaxValue;
		int num4 = 0;
		for (int l = 0; l < list.Count; l++)
		{
			ConnectedTrackInfo connectedTrackInfo = list[l];
			if (connectedTrackInfo.track.hierarchy > num2)
			{
				continue;
			}
			float num5 = Mathf.Abs(connectedTrackInfo.angle);
			if (num5 < num3)
			{
				num3 = num5;
				num4 = l;
				if (num3 == 0f)
				{
					break;
				}
			}
		}
		if (p == TrackPosition.Next)
		{
			straightestNextIndex = num4;
		}
		else
		{
			straightestPrevIndex = num4;
		}
	}

	private static Vector3 GetInitialVector(TrainTrackSpline track, TrackPosition p, TrackOrientation o)
	{
		Vector3 position;
		Vector3 position2;
		if (p == TrackPosition.Next)
		{
			if (o == TrackOrientation.Reverse)
			{
				position = track.points[track.points.Length - 1];
				position2 = track.points[track.points.Length - 2];
			}
			else
			{
				position = track.points[0];
				position2 = track.points[1];
			}
		}
		else if (o == TrackOrientation.Reverse)
		{
			position = track.points[1];
			position2 = track.points[0];
		}
		else
		{
			position = track.points[track.points.Length - 2];
			position2 = track.points[track.points.Length - 1];
		}
		return track.transform.TransformPoint(position2) - track.transform.TransformPoint(position);
	}
}
