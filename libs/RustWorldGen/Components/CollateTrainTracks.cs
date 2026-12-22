// Ported from Assembly-CSharp. Object.FindObjectsByType<TrainTrackSpline> -> FindSplines() (rail roots of GenerateRailMeshes +
// spawned prefabs). Only runtime track links (TrainTrackSpline next/prev lists) result; nothing reaches the map file.
using System;
using System.Collections.Generic;
using UnityEngine;

public class CollateTrainTracks : ProceduralComponent
{
	private const float MAX_NODE_DIST = 0.1f;

	private const float MAX_NODE_DIST_SQR = 0.010000001f;

	private const float MAX_NODE_ANGLE = 10f;

	public override bool RunOnCache => true;

	public override void Process(uint seed)
	{
		TrainTrackSpline[] array = FindSplines();
		List<(TrainTrackSpline, Vector3, Vector3)> list = new List<(TrainTrackSpline, Vector3, Vector3)>(array.Length * 2);
		TrainTrackSpline[] array2 = array;
		foreach (TrainTrackSpline trainTrackSpline in array2)
		{
			list.Add((trainTrackSpline, trainTrackSpline.GetStartPointWorld(), trainTrackSpline.GetStartTangentWorld()));
			list.Add((trainTrackSpline, trainTrackSpline.GetEndPointWorld(), trainTrackSpline.GetEndTangentWorld()));
		}
		// the game scans every endpoint (and every spline below) per node: O(n²); a 1 m grid finds the same matches
		var endGrid = new Dictionary<long, List<int>>();
		for (int i = 0; i < list.Count; i++) GridAdd(endGrid, list[i].Item2, i);
		var near = new List<int>();
		for (int num = array.Length - 1; num >= 0; num--)
		{
			TrainTrackSpline ourSpline = array[num];
			if (ourSpline.dataIndex < 0 && ourSpline.points.Length > 3)
			{
				int nodeIndex;
				for (nodeIndex = ourSpline.points.Length - 2; nodeIndex >= 1; nodeIndex--)
				{
					Vector3 ourPos = ourSpline.points[nodeIndex];
					Vector3 ourTangent = ourSpline.tangents[nodeIndex];
					foreach (int li in Near(endGrid, ourPos, near))   // the list entries that can connect (< 0.1 m), in list order
					{
						(TrainTrackSpline spline, Vector3 position, Vector3 tangent) endpoint = list[li];
						if (!(ourSpline == endpoint.spline) && (TrySplitAtJunction(endpoint.tangent) || TrySplitAtJunction(-endpoint.tangent)))
						{
							break;
						}
						bool TrySplitAtJunction(Vector3 theirTangent)
						{
							if (NodesConnect(ourPos, endpoint.position, ourTangent, theirTangent))
							{
								TrainTrackSpline trainTrackSpline2 = ourSpline.gameObject.AddComponent<TrainTrackSpline>();
								Vector3[] array4 = new Vector3[ourSpline.points.Length - nodeIndex];
								Vector3[] array5 = new Vector3[ourSpline.points.Length - nodeIndex];
								Vector3[] array6 = new Vector3[nodeIndex + 1];
								Vector3[] array7 = new Vector3[nodeIndex + 1];
								for (int num2 = ourSpline.points.Length - 1; num2 >= 0; num2--)
								{
									if (num2 >= nodeIndex)
									{
										array4[num2 - nodeIndex] = ourSpline.points[num2];
										array5[num2 - nodeIndex] = ourSpline.tangents[num2];
									}
									if (num2 <= nodeIndex)
									{
										array6[num2] = ourSpline.points[num2];
										array7[num2] = ourSpline.tangents[num2];
									}
								}
								ourSpline.SetAll(array6, array7, ourSpline);
								trainTrackSpline2.SetAll(array4, array5, ourSpline);
								nodeIndex--;
								return true;
							}
							return false;
						}
					}
				}
			}
		}
		array = FindSplines();
		var ends = new (Vector3 sp, Vector3 ep, Vector3 st, Vector3 et)[array.Length];
		var splineGrid = new Dictionary<long, List<int>>();
		for (int i = 0; i < array.Length; i++)
		{
			ends[i] = (array[i].GetStartPointWorld(), array[i].GetEndPointWorld(), array[i].GetStartTangentWorld(), array[i].GetEndTangentWorld());
			GridAdd(splineGrid, ends[i].sp, i);
			GridAdd(splineGrid, ends[i].ep, i);
		}
		var near2 = new List<int>();
		for (int ia = 0; ia < array.Length; ia++)
		{
			TrainTrackSpline ourSpline2 = array[ia];
			Vector3 ourStartPos = ends[ia].sp;
			Vector3 ourEndPos = ends[ia].ep;
			Vector3 ourStartTangent = ends[ia].st;
			Vector3 ourEndTangent = ends[ia].et;
			if (NodesConnect(ourStartPos, ourEndPos, ourStartTangent, ourEndTangent))
			{
				ourSpline2.AddTrackConnection(ourSpline2, TrainTrackSpline.TrackPosition.Next, TrainTrackSpline.TrackOrientation.Same);
				ourSpline2.AddTrackConnection(ourSpline2, TrainTrackSpline.TrackPosition.Prev, TrainTrackSpline.TrackOrientation.Same);
				continue;
			}
			// splines with an endpoint within reach of ours, in array order (no other spline can link)
			near2.Clear();
			near2.AddRange(Near(splineGrid, ourStartPos, near));
			near2.AddRange(Near(splineGrid, ourEndPos, near));
			near2.Sort();
			for (int k = 0; k < near2.Count; k++)
			{
				if (k > 0 && near2[k] == near2[k - 1]) continue;
				TrainTrackSpline otherSpline = array[near2[k]];
				Vector3 theirStartPos;
				Vector3 theirEndPos;
				Vector3 theirStartTangent;
				Vector3 theirEndTangent;
				if (!(ourSpline2 == otherSpline))
				{
					theirStartPos = ends[near2[k]].sp;
					theirEndPos = ends[near2[k]].ep;
					theirStartTangent = ends[near2[k]].st;
					theirEndTangent = ends[near2[k]].et;
					if (!TryLinkUpTracks(ourStart: false, theirStart: true) && !TryLinkUpTracks(ourStart: false, theirStart: false) && !TryLinkUpTracks(ourStart: true, theirStart: true))
					{
						TryLinkUpTracks(ourStart: true, theirStart: false);
					}
				}
				bool TryLinkUpTracks(bool ourStart, bool theirStart)
				{
					Vector3 ourPos2 = (ourStart ? ourStartPos : ourEndPos);
					Vector3 ourTangent2 = (ourStart ? ourStartTangent : ourEndTangent);
					Vector3 theirPos = (theirStart ? theirStartPos : theirEndPos);
					Vector3 theirTangent = (theirStart ? theirStartTangent : theirEndTangent);
					if (ourStart == theirStart)
					{
						theirTangent *= -1f;
					}
					if (NodesConnect(ourPos2, theirPos, ourTangent2, theirTangent))
					{
						if (ourStart)
						{
							ourSpline2.AddTrackConnection(otherSpline, TrainTrackSpline.TrackPosition.Prev, theirStart ? TrainTrackSpline.TrackOrientation.Reverse : TrainTrackSpline.TrackOrientation.Same);
						}
						else
						{
							ourSpline2.AddTrackConnection(otherSpline, TrainTrackSpline.TrackPosition.Next, (!theirStart) ? TrainTrackSpline.TrackOrientation.Reverse : TrainTrackSpline.TrackOrientation.Same);
						}
						if (theirStart)
						{
							otherSpline.AddTrackConnection(ourSpline2, TrainTrackSpline.TrackPosition.Prev, ourStart ? TrainTrackSpline.TrackOrientation.Reverse : TrainTrackSpline.TrackOrientation.Same);
						}
						else
						{
							otherSpline.AddTrackConnection(ourSpline2, TrainTrackSpline.TrackPosition.Next, (!ourStart) ? TrainTrackSpline.TrackOrientation.Reverse : TrainTrackSpline.TrackOrientation.Same);
						}
						return true;
					}
					return false;
				}
			}
		}
		int connections = 0;
		foreach (TrainTrackSpline s in FindSplines())
		{
			connections += s.NextTracks.Count + s.PrevTracks.Count;
		}
		LastConnectionCount = connections;
		Debug.Log($"[CollateTrainTracks] {LastSplineCount} splines, {connections} track connections");
	}

	// Object.FindObjectsByType<TrainTrackSpline>: the procedural rail splines (GenerateRailMeshes) plus every spawned prefab's
	// splines that carry their own points (dataIndex < 0); splines baked into WorldSplineSharedData are not available.
	public static int LastSplineCount;

	public static int LastConnectionCount;

	private static TrainTrackSpline[] FindSplines()
	{
		List<TrainTrackSpline> list = new List<TrainTrackSpline>();
		foreach (GameObject root in GenerateRailMeshes.RailObjects)
		{
			if (root != null) list.AddRange(root.GetComponentsInChildren<TrainTrackSpline>(includeInactive: false));
		}
		foreach (GameObject root2 in GameManager.server.Spawned)
		{
			if (root2 != null) list.AddRange(root2.GetComponentsInChildren<TrainTrackSpline>(includeInactive: false));
		}
		list.RemoveAll((TrainTrackSpline s) => s == null || !s.HasPoints);
		LastSplineCount = list.Count;
		return list.ToArray();
	}

	static long Cell(float x, float z) => ((long)(int)MathF.Floor(x) << 32) ^ (uint)(int)MathF.Floor(z);

	static void GridAdd(Dictionary<long, List<int>> grid, Vector3 p, int i)
	{
		long c = Cell(p.x, p.z);
		if (!grid.TryGetValue(c, out var l)) grid[c] = l = new List<int>();
		l.Add(i);
	}

	// indices stored in the 3×3 cells around p (sorted, may repeat): a superset of everything within 0.1 m
	static List<int> Near(Dictionary<long, List<int>> grid, Vector3 p, List<int> into)
	{
		into.Clear();
		int cx = (int)MathF.Floor(p.x), cz = (int)MathF.Floor(p.z);
		for (int dx = -1; dx <= 1; dx++)
			for (int dz = -1; dz <= 1; dz++)
				if (grid.TryGetValue(((long)(cx + dx) << 32) ^ (uint)(cz + dz), out var l)) into.AddRange(l);
		into.Sort();
		return into;
	}

	private static bool NodesConnect(Vector3 ourPos, Vector3 theirPos, Vector3 ourTangent, Vector3 theirTangent)
	{
		if (Vector3.SqrMagnitude(ourPos - theirPos) < 0.010000001f)
		{
			return Vector3.Angle(ourTangent, theirTangent) < 10f;
		}
		return false;
	}
}
