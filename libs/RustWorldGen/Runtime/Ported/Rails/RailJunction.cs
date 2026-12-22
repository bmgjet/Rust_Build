using System;
using UnityEngine;

public static class RailJunction
{
	private const int JunctionSteps = 16;

	private const int JunctionSamplesPerStep = 8;

	private const int ValidationLookaheadSteps = 2;

	private const float MaxConnectionAngle = 8f;

	private const float MaxTurnAngle = 20f;

	private const float MinDepartureAngle = 0.5f;

	private const float MinSelectionAngle = 0.01f;

	private const float CrossoverTolerance = 0.001f;

	private const int SampleCount = 265;

	public static bool TryAlignBranch(PathInterpolator path, PathInterpolator parent, int startIndex, int endIndex, float width)
	{
		Vector3[] points = path.Points;
		int num = points.Length - 1;
		if (num <= 32)
		{
			return false;
		}
		points[0] = parent.Points[startIndex];
		points[num] = parent.Points[endIndex];
		Span<Vector3> span = stackalloc Vector3[265];
		Span<Vector3> span2 = stackalloc Vector3[265];
		SamplePath(parent, startIndex - 1, 1, span);
		SamplePath(parent, endIndex + 1, -1, span2);
		float side = GetSide(points[16], span);
		float side2 = GetSide(points[num - 16], span2);
		if (Mathf.Abs(side) < width || Mathf.Abs(side2) < width || Mathf.Sign(side) == Mathf.Sign(side2))
		{
			return false;
		}
		ShapeJunction(path, 0, 1, Mathf.Sign(side), parent.Tangents[startIndex], span, 16, width);
		ShapeJunction(path, num, -1, Mathf.Sign(side2), -parent.Tangents[endIndex], span2, 16, width);
		path.RecalculateTangents();
		if (IsValidJunction(path, parent, 0, startIndex, 1, 1, Mathf.Sign(side), span, 16))
		{
			return IsValidJunction(path, parent, num, endIndex, -1, -1, Mathf.Sign(side2), span2, 16);
		}
		return false;
	}

	public static bool TryAlignConnection(PathInterpolator path, PathInterpolator parent, int attachment, int parentDirection, float width)
	{
		Vector3[] points = path.Points;
		int num = points.Length - 1;
		int num2 = Mathf.Min(16, points.Length - 8);
		if (!parent.Circular)
		{
			int num3 = ((parentDirection > 0) ? (parent.Points.Length - 1 - attachment) : attachment);
			num2 = Mathf.Min(num2, num3 - 2);
		}
		if (num2 < 8 || path.Length <= 0f || parent.Length <= 0f)
		{
			return false;
		}
		Span<Vector3> span = stackalloc Vector3[265];
		span = span.Slice(0, (num2 * 2 + 1) * 8 + 1);
		SamplePath(parent, attachment - parentDirection, parentDirection, span);
		float side = GetSide(points[num - num2], span);
		if (Mathf.Abs(side) < width)
		{
			return false;
		}
		Span<Vector3> destination = stackalloc Vector3[16];
		Span<Vector3> destination2 = points.AsSpan(points.Length - num2, num2);
		destination2.CopyTo(destination);
		points[num] = parent.Points[attachment];
		ShapeJunction(path, num, -1, Mathf.Sign(side), parent.Tangents[attachment] * parentDirection, span, num2, width);
		path.RecalculateTangents();
		if (IsValidJunction(path, parent, num, attachment, -1, parentDirection, Mathf.Sign(side), span, num2))
		{
			return true;
		}
		destination.Slice(0, num2).CopyTo(destination2);
		path.RecalculateTangents();
		return false;
	}

	public static bool TrySeparateEntrances(PathInterpolator first, PathInterpolator second, Vector3 firstForward, Vector3 secondForward, float width, Func<Vector3, bool> isWalkable)
	{
		if (first.Points.Length <= 33 || second.Points.Length <= 33)
		{
			return false;
		}
		Vector3 vector = second.Points[0] - first.Points[0];
		Vector3 rhs = vector.WithY(0f);
		if (rhs.magnitude < width * 2f || rhs.magnitude > width * 4f || Mathf.Abs(vector.y) > 0.1f || Vector3.Angle(firstForward, secondForward) > 1f || Mathf.Abs(Vector3.Dot(rhs.normalized, firstForward.WithY(0f).normalized)) > 0.1f)
		{
			return false;
		}
		if (Vector3.Dot(first.Points[16] - second.Points[16], rhs) <= 0f)
		{
			return false;
		}
		Span<Vector3> span = stackalloc Vector3[145];
		Span<Vector3> span2 = stackalloc Vector3[145];
		SamplePath(first, 0, 1, span);
		SamplePath(second, 0, 1, span2);
		if (!AreSampledPathsCrossing(span, span2))
		{
			return false;
		}
		Span<Vector3> destination = stackalloc Vector3[16];
		Span<Vector3> destination2 = stackalloc Vector3[16];
		first.Points.AsSpan(0, 16).CopyTo(destination);
		second.Points.AsSpan(0, 16).CopyTo(destination2);
		Span<Vector3> span3 = stackalloc Vector3[145];
		Span<Vector3> span4 = stackalloc Vector3[145];
		for (int i = 8; i <= 16; i += 8)
		{
			for (int j = 0; j < i; j++)
			{
				float num = 1f - Mathf.SmoothStep(0f, 1f, (float)(j - 1) / (float)(i - 1));
				first.Points[j] += vector * num;
				second.Points[j] -= vector * num;
			}
			first.Points[0] = destination2[0];
			second.Points[0] = destination[0];
			first.RecalculateTangents();
			second.RecalculateTangents();
			SamplePath(first, 0, 1, span3);
			SamplePath(second, 0, 1, span4);
			if (IsValidEntrance(first, secondForward, span, span3, isWalkable) && IsValidEntrance(second, firstForward, span2, span4, isWalkable) && !AreSampledPathsCrossing(span3, span4))
			{
				return true;
			}
			destination.CopyTo(first.Points.AsSpan(0, 16));
			destination2.CopyTo(second.Points.AsSpan(0, 16));
		}
		first.RecalculateTangents();
		second.RecalculateTangents();
		return false;
	}

	private static bool IsValidEntrance(PathInterpolator path, Vector3 forward, ReadOnlySpan<Vector3> originalSamples, ReadOnlySpan<Vector3> samples, Func<Vector3, bool> isWalkable)
	{
		if (Vector3.Angle(path.Tangents[0], forward) >= 8f)
		{
			return false;
		}
		if (HasSharpTurns(path, 0, 1, 16))
		{
			return false;
		}
		for (int i = 0; i < samples.Length; i++)
		{
			if (!isWalkable(samples[i]) && isWalkable(originalSamples[i]))
			{
				return false;
			}
		}
		return true;
	}

	private static void ShapeJunction(PathInterpolator path, int endpoint, int direction, float side, Vector3 parentTangent, ReadOnlySpan<Vector3> parentSamples, int steps, float width)
	{
		for (int i = 1; i < steps; i++)
		{
			int num = (i + 1) * 8;
			Vector3 rhs = parentSamples[num + 1] - parentSamples[num - 1];
			Vector3 normalized = Vector3.Cross(Vector3.up, rhs).normalized;
			float num2 = Mathf.SmoothStep(0f, 1f, (float)i / (float)steps);
			Vector3 a = parentSamples[num] + normalized * (side * width * num2);
			int num3 = endpoint + direction * i;
			path.Points[num3] = Vector3.Lerp(a, path.Points[num3], num2);
		}
		Vector3 vector = path.Points[endpoint + direction] - path.Points[endpoint];
		float num4 = side * Vector3.SignedAngle(parentTangent.WithY(0f), vector.WithY(0f), Vector3.up);
		if (num4 < 0.5f)
		{
			Vector3 vector2 = Quaternion.AngleAxis(side * (0.5f - num4), Vector3.up) * vector - vector;
			for (int j = 1; j < 4; j++)
			{
				path.Points[endpoint + direction * j] += vector2 * (1f - Mathf.SmoothStep(0f, 1f, (float)(j - 1) / 3f));
			}
		}
	}

	private static bool IsValidJunction(PathInterpolator path, PathInterpolator parent, int endpoint, int attachment, int direction, int parentDirection, float side, ReadOnlySpan<Vector3> parentSamples, int steps)
	{
		if (Vector3.Angle(path.Tangents[endpoint] * direction, parent.Tangents[attachment] * parentDirection) >= 8f)
		{
			return false;
		}
		Vector3 vector = parent.GetPointByIndex(attachment + parentDirection) - parent.Points[attachment];
		if (parent.Circular && vector.sqrMagnitude == 0f)
		{
			vector = parent.GetPointByIndex(attachment + parentDirection * 2) - parent.Points[attachment];
		}
		Vector3 to = path.Points[endpoint + direction] - path.Points[endpoint];
		if (side * Vector3.SignedAngle(vector, to, Vector3.up) <= 0.01f)
		{
			return false;
		}
		if (HasSharpTurns(path, endpoint, direction, steps))
		{
			return false;
		}
		float num = path.Length / (float)(path.Points.Length - 1);
		for (int i = 1; i <= (steps + 2) * 8; i++)
		{
			float num2 = (float)endpoint + (float)(direction * i) / 8f;
			Vector3 pointCubicHermite = path.GetPointCubicHermite(num2 * num);
			if (side * GetSide(pointCubicHermite, parentSamples) < -0.001f)
			{
				return false;
			}
		}
		return true;
	}

	private static bool HasSharpTurns(PathInterpolator path, int endpoint, int direction, int steps)
	{
		for (int i = 1; i <= steps; i++)
		{
			int num = endpoint + direction * i;
			Vector3 vector = path.Points[num] - path.Points[num - direction];
			Vector3 to = path.Points[num + direction] - path.Points[num];
			if (Vector3.Angle(vector, to) > 20f)
			{
				return true;
			}
		}
		return false;
	}

	private static float GetSide(Vector3 point, ReadOnlySpan<Vector3> parentSamples)
	{
		float num = float.MaxValue;
		float f = 1f;
		float num2 = 0f;
		for (int i = 1; i < parentSamples.Length; i++)
		{
			Vector3 vector = (parentSamples[i] - parentSamples[i - 1]).WithY(0f);
			if (vector.sqrMagnitude != 0f)
			{
				Vector3 lhs = (point - parentSamples[i - 1]).WithY(0f);
				lhs -= vector * Mathf.Clamp01(Vector3.Dot(lhs, vector) / vector.sqrMagnitude);
				if (lhs.sqrMagnitude < num)
				{
					num = lhs.sqrMagnitude;
					f = vector.sqrMagnitude;
					num2 = Vector3.Dot(lhs, Vector3.Cross(Vector3.up, vector));
				}
			}
		}
		return num2 / Mathf.Sqrt(f);
	}

	private static bool AreSampledPathsCrossing(ReadOnlySpan<Vector3> first, ReadOnlySpan<Vector3> second)
	{
		for (int i = 1; i < first.Length; i++)
		{
			for (int j = 1; j < second.Length; j++)
			{
				Vector3 vector = first[i - 1];
				Vector3 vector2 = first[i];
				Vector3 vector3 = second[j - 1];
				Vector3 vector4 = second[j];
				if (!(Mathf.Max(vector.x, vector2.x) < Mathf.Min(vector3.x, vector4.x)) && !(Mathf.Max(vector3.x, vector4.x) < Mathf.Min(vector.x, vector2.x)) && !(Mathf.Max(vector.z, vector2.z) < Mathf.Min(vector3.z, vector4.z)) && !(Mathf.Max(vector3.z, vector4.z) < Mathf.Min(vector.z, vector2.z)) && Vector3.Cross(vector2 - vector, vector3 - vector).y * Vector3.Cross(vector2 - vector, vector4 - vector).y <= 0f && Vector3.Cross(vector4 - vector3, vector - vector3).y * Vector3.Cross(vector4 - vector3, vector2 - vector3).y <= 0f)
				{
					return true;
				}
			}
		}
		return false;
	}

	private static void SamplePath(PathInterpolator path, int startIndex, int direction, Span<Vector3> samples)
	{
		float num = path.Length / (float)(path.Points.Length - 1);
		for (int i = 0; i < samples.Length; i++)
		{
			float num2 = ((float)startIndex + (float)(direction * i) / 8f) * num;
			if (path.Circular)
			{
				num2 = Mathf.Repeat(num2, path.Length);
			}
			samples[i] = path.GetPointCubicHermite(num2);
		}
	}
}
