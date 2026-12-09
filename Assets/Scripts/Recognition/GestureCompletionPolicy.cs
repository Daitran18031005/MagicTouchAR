using System.Collections.Generic;
using UnityEngine;

namespace MagicTouch.Recognition
{
    /// <summary>Geometry gate for early commit. Confidence alone cannot complete a prefix.</summary>
    public static class GestureCompletionPolicy
    {
        public static bool IsStraight(IReadOnlyList<Point> points)
        {
            if (points == null || points.Count < 2) return false;
            int stroke = points[0].StrokeID;
            float length = 0f;
            for (int i = 1; i < points.Count; i++)
            {
                if (points[i].StrokeID != stroke) return false;
                length += Vector2.Distance(Pos(points[i - 1]), Pos(points[i]));
            }
            return length > 1f && Vector2.Distance(Pos(points[0]), Pos(points[points.Count - 1])) / length > 0.90f;
        }

        /// <summary>
        /// Tolerant straight-line test for a hand drawn in the air: one stroke whose points hug a fitted axis (a gentle bow and
        /// jitter are fine) and whose axis is within <paramref name="maxTiltDegrees"/> of vertical or horizontal.
        /// </summary>
        public static bool TryClassifyLine(IReadOnlyList<Point> points, out GestureSymbol symbol, float maxTiltDegrees = 28f)
        {
            symbol = GestureSymbol.None;
            if (!TryFitLine(points, out float tilt)) return false;
            if (tilt <= maxTiltDegrees) symbol = GestureSymbol.HorizontalLine;
            else if (tilt >= 90f - maxTiltDegrees) symbol = GestureSymbol.VerticalLine;
            return symbol != GestureSymbol.None;
        }

        private static bool TryFitLine(IReadOnlyList<Point> points, out float tilt)
        {
            tilt = 0f;
            if (points == null || points.Count < 3) return false;
            int stroke = points[0].StrokeID;
            float meanX = 0f, meanY = 0f;
            for (int i = 0; i < points.Count; i++)
            {
                if (points[i].StrokeID != stroke) return false;
                meanX += points[i].X;
                meanY += points[i].Y;
            }
            meanX /= points.Count;
            meanY /= points.Count;
            float sxx = 0f, syy = 0f, sxy = 0f;
            for (int i = 0; i < points.Count; i++)
            {
                float dx = points[i].X - meanX, dy = points[i].Y - meanY;
                sxx += dx * dx; syy += dy * dy; sxy += dx * dy;
            }
            // Principal axis of the point cloud.
            float angle = 0.5f * Mathf.Atan2(2f * sxy, sxx - syy);
            Vector2 axis = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
            Vector2 normal = new Vector2(-axis.y, axis.x);
            float minAlong = float.MaxValue, maxAlong = float.MinValue, maxOff = 0f, sumOff = 0f;
            for (int i = 0; i < points.Count; i++)
            {
                Vector2 d = new Vector2(points[i].X - meanX, points[i].Y - meanY);
                float along = Vector2.Dot(d, axis), off = Mathf.Abs(Vector2.Dot(d, normal));
                if (along < minAlong) minAlong = along;
                if (along > maxAlong) maxAlong = along;
                if (off > maxOff) maxOff = off;
                sumOff += off * off;
            }
            float extent = maxAlong - minAlong;
            if (extent < 1f) return false;
            // A line hugs its axis: no point strays more than 15% of the length, and the typical stray is under 7%.
            if (maxOff > extent * 0.15f || Mathf.Sqrt(sumOff / points.Count) > extent * 0.07f) return false;
            tilt = Mathf.Atan2(Mathf.Abs(axis.y), Mathf.Abs(axis.x)) * Mathf.Rad2Deg;
            return true;
        }

        /// <summary>Only unambiguous prefixes wait: a diagonal for X, or [ before E's middle arm.</summary>
        public static GestureSymbol GetContinuationSymbol(IReadOnlyList<Point> points)
        {
            if (points == null || points.Count < 3 || GesturePreprocessor.CalculateBounds(points).Diagonal < 35f)
                return GestureSymbol.None;
            int stroke = points[0].StrokeID;
            for (int i = 1; i < points.Count; i++)
                if (points[i].StrokeID != stroke) return GestureSymbol.None;
            if (TryFitLine(points, out float tilt) && tilt > 28f && tilt < 62f)
                return GestureSymbol.X;
            // A slightly boxy O also has the left spine and top/bottom arms of [. A closed loop is not an E prefix.
            if (HasEArms(points, false) && !HasThreeArms(points) && !HasClosedLoop(points)) return GestureSymbol.E;
            return GestureSymbol.None;
        }

        public static bool CanCommit(IReadOnlyList<Point> points, PRecognitionResult result, PRecognitionResult geometry)
        {
            if (!result.IsMatch || !geometry.IsMatch || result.Symbol != geometry.Symbol || IsStraight(points)) return false;
            var bounds = GesturePreprocessor.CalculateBounds(points);
            if (bounds.Diagonal < 35f) return false;
            switch (result.Symbol)
            {
                case GestureSymbol.X: return HasCross(points);
                case GestureSymbol.E: return HasThreeArms(points);
                case GestureSymbol.O: return HasClosedLoop(points);
                case GestureSymbol.V:
                case GestureSymbol.Caret:
                case GestureSymbol.W:
                case GestureSymbol.Z:
                case GestureSymbol.S:
                    // A partially drawn multi-stroke E must not finalize as a different letter.
                    return points[0].StrokeID == points[points.Count - 1].StrokeID;
                default: return false;
            }
        }

        private static Vector2 Pos(Point p) => new Vector2(p.X, p.Y);
        private static float Cross(Vector2 a, Vector2 b) => a.x * b.y - a.y * b.x;

        public static bool HasCross(IReadOnlyList<Point> points)
        {
            if (points == null || points.Count < 4) return false;
            int split = 1;
            while (split < points.Count && points[split].StrokeID == points[0].StrokeID) split++;
            if (split < 2 || split >= points.Count - 1) return false;
            for (int i = split; i < points.Count; i++)
                if (points[i].StrokeID != points[split].StrokeID) return false;
            Vector2 a = Pos(points[0]), b = Pos(points[split - 1]);
            Vector2 c = Pos(points[split]), d = Pos(points[points.Count - 1]);
            Vector2 u = b - a, v = d - c;
            if (u.magnitude < 20f || v.magnitude < 20f) return false;
            float cross = Cross(u, v);
            if (Mathf.Abs(cross) < u.magnitude * v.magnitude * 0.60f) return false;
            float t = Cross(c - a, v) / cross, s = Cross(c - a, u) / cross;
            if (t < 0.15f || t > 0.85f || s < 0.15f || s > 0.85f) return false;
            // Both segments must actually be approximately straight, not just crossed endpoints.
            for (int i = 0; i < points.Count; i++)
            {
                Vector2 start = i < split ? a : c, direction = i < split ? u : v;
                if (Mathf.Abs(Cross(Pos(points[i]) - start, direction)) / direction.magnitude > direction.magnitude * 0.12f) return false;
            }
            return true;
        }

        public static bool HasThreeArms(IReadOnlyList<Point> points)
            => HasEArms(points, true);

        private static bool HasEArms(IReadOnlyList<Point> points, bool requireMiddle)
        {
            if (points == null || points.Count < 4) return false;
            float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
            foreach (Point p in points) { minX = System.Math.Min(minX,p.X); maxX = System.Math.Max(maxX,p.X); minY = System.Math.Min(minY,p.Y); maxY = System.Math.Max(maxY,p.Y); }
            float width = maxX-minX, height = maxY-minY;
            if (width < 15f || height < 25f) return false;
            // Coverage, not one tiny horizontal segment or number of pen lifts.
            // Normalize size and sample actual segments only (never bridge separate strokes).
            const int bins = 20;
            bool[,] arms = new bool[3, bins];
            bool[] spine = new bool[bins];
            for (int i=1;i<points.Count;i++)
            {
                Point a=points[i-1], b=points[i];
                if (a.StrokeID != b.StrokeID) continue;
                float dx=System.Math.Abs(b.X-a.X), dy=System.Math.Abs(b.Y-a.Y);
                if (dx + dy < .001f) continue;
                int steps = System.Math.Max(1, (int)System.Math.Ceiling(
                    System.Math.Max(dx / width, dy / height) * bins * 2));
                for (int j=0;j<=steps;j++)
                {
                    float t=(float)j/steps;
                    float x=(a.X+(b.X-a.X)*t-minX)/width;
                    float y=(a.Y+(b.Y-a.Y)*t-minY)/height;
                    int ix=System.Math.Max(0,System.Math.Min(bins-1,(int)(x*bins)));
                    int iy=System.Math.Max(0,System.Math.Min(bins-1,(int)(y*bins)));
                    if (dy > dx*1.5f && x <= .25f) spine[iy]=true;
                    if (dx <= dy*1.5f) continue;
                    if (y <= .22f) arms[0,ix]=true;
                    else if (y >= .35f && y <= .65f) arms[1,ix]=true;
                    else if (y >= .78f) arms[2,ix]=true;
                }
            }
            // Allow one small sampling gap; require a substantial spine and left-connected arms.
            int missingSpine=0;
            for (int i=2;i<=17;i++) if (!spine[i]) missingSpine++;
            if (missingSpine > 1) return false;
            for (int arm=0;arm<3;arm++)
            {
                if (arm == 1 && !requireMiddle) continue;
                int missing=0;
                int end=arm==1 ? 9 : 13; // Middle arm may be shorter than top/bottom.
                for (int x=3;x<=end;x++) if (!arms[arm,x]) missing++;
                if (missing > 1) return false;
            }
            return true;
        }

        /// <summary>Shared CNN thresholds for gameplay and the recognition test tools.</summary>
        public static bool MeetsConfidenceThreshold(GestureSymbol symbol, float confidence, float margin,
            float minConfidence = .85f, float minMargin = .30f)
        {
            // O still needs the loop gate; its imperfect air-drawn outline need not score like a clean training sample.
            if (symbol == GestureSymbol.O)
            {
                minConfidence = Mathf.Min(minConfidence, .75f);
                minMargin = Mathf.Min(minMargin, .20f);
            }
            return confidence >= minConfidence && margin >= minMargin;
        }

        /// <summary>Mandatory validity gate, including timeout and fallback recognition.</summary>
        public static bool HasRequiredStructure(IReadOnlyList<Point> points, GestureSymbol symbol)
        {
            if (symbol == GestureSymbol.X) return HasCross(points);
            if (symbol == GestureSymbol.O) return HasClosedLoop(points);
            return symbol != GestureSymbol.E || HasThreeArms(points);
        }

        public static string StructureRequirement(GestureSymbol symbol)
        {
            if (symbol == GestureSymbol.X) return "X cần hai nét chéo giao nhau.";
            return symbol == GestureSymbol.O ? "O cần tạo thành vòng gần khép kín."
                : "E cần đủ thân dọc và ba nét ngang.";
        }

        public static bool HasClosedLoop(IReadOnlyList<Point> points)
        {
            if (points == null || points.Count < 5) return false;
            var bounds = GesturePreprocessor.CalculateBounds(points);
            if (bounds.Diagonal < 35f || Mathf.Min(bounds.Width, bounds.Height) < bounds.Diagonal * .20f) return false;
            var starts = new List<Vector2>();
            var ends = new List<Vector2>();
            float length = 0;
            starts.Add(Pos(points[0]));
            for (int i = 1; i < points.Count; i++)
            {
                if (points[i].StrokeID != points[i - 1].StrokeID)
                {
                    ends.Add(Pos(points[i - 1]));
                    starts.Add(Pos(points[i]));
                }
                else length += Vector2.Distance(Pos(points[i - 1]), Pos(points[i]));
            }
            ends.Add(Pos(points[points.Count - 1]));
            if (length < bounds.Diagonal * 1.8f) return false;
            // Allow a visible gap or short release tail; the length/width gates still reject an open arch or caret.
            float tolerance = bounds.Diagonal * .35f;
            var used = new bool[starts.Count];
            used[0] = true;
            Vector2 endpoint = ends[0];
            for (int count = 1; count < starts.Count; count++)
            {
                int next = -1;
                bool reverse = false;
                float closest = tolerance;
                for (int j = 1; j < starts.Count; j++)
                {
                    if (used[j]) continue;
                    float ds = Vector2.Distance(endpoint, starts[j]);
                    float de = Vector2.Distance(endpoint, ends[j]);
                    if (ds < closest) { closest = ds; next = j; reverse = false; }
                    if (de < closest) { closest = de; next = j; reverse = true; }
                }
                if (next < 0) return false;
                used[next] = true;
                endpoint = reverse ? starts[next] : ends[next];
            }
            return Vector2.Distance(endpoint, starts[0]) <= tolerance;
        }
    }
}
