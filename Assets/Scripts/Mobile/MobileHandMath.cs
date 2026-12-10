using UnityEngine;

namespace MagicTouch.Mobile
{
    /// <summary>Phép biến đổi affine 2D: x' = A·x + B·y + Tx, y' = C·x + D·y + Ty.</summary>
    internal struct Affine2D
    {
        public float A, B, C, D, Tx, Ty;

        public static Affine2D Translate(Vector2 t) => new Affine2D { A = 1, D = 1, Tx = t.x, Ty = t.y };
        public static Affine2D Scale(float sx, float sy) => new Affine2D { A = sx, D = sy };
        public static Affine2D Rotate(float radians)
        {
            float c = Mathf.Cos(radians), s = Mathf.Sin(radians);
            return new Affine2D { A = c, B = -s, C = s, D = c };
        }

        /// <summary>Áp dụng <paramref name="second"/> trước, rồi tới this (giống phép nhân ma trận this · second).</summary>
        public Affine2D Then(Affine2D second) => new Affine2D
        {
            A = A * second.A + B * second.C,
            B = A * second.B + B * second.D,
            C = C * second.A + D * second.C,
            D = C * second.B + D * second.D,
            Tx = A * second.Tx + B * second.Ty + Tx,
            Ty = C * second.Tx + D * second.Ty + Ty,
        };

        public Vector2 Apply(Vector2 p) => new Vector2(A * p.x + B * p.y + Tx, C * p.x + D * p.y + Ty);
    }

    internal static class MobileTrackingContinuity
    {
        // MediaPipe HandLandmarksToRect: exclude distal fingertips from the feedback ROI.
        private static readonly int[] PalmLandmarks = { 0, 1, 2, 3, 5, 6, 9, 10, 13, 14, 17, 18 };

        public static bool CanResume(float gapSeconds, Vector2 oldWrist, Vector2 wrist, float screenHeight)
        {
            float scale = Mathf.Max(1f, screenHeight) / 1080f;
            return gapSeconds >= 0 && gapSeconds <= .18f &&
                Vector2.Distance(oldWrist, wrist) <= 90f * scale;
        }

        public static bool TryGetSearchCrop(Vector2[] points, out Vector2 center, out float size, out Vector2 up)
        {
            center = Vector2.zero;
            size = 0;
            up = Vector2.zero;
            if (points == null || points.Length < 21) return false;
            for (int i = 0; i < 21; i++)
                if (!float.IsFinite(points[i].x) || !float.IsFinite(points[i].y)) return false;
            up = ((points[5] + points[13]) * .25f + points[9] * .5f - points[0]).normalized;
            if (up.sqrMagnitude < .5f) return false;
            var down = -up;
            var right = new Vector2(down.y, -down.x);
            var min = new Vector2(float.PositiveInfinity, float.PositiveInfinity);
            var max = new Vector2(float.NegativeInfinity, float.NegativeInfinity);
            foreach (int index in PalmLandmarks)
            {
                var point = points[index];
                var projected = new Vector2(Vector2.Dot(point, right), Vector2.Dot(point, down));
                min = Vector2.Min(min, projected);
                max = Vector2.Max(max, projected);
            }
            // Shift toward the fingers by 10% of the palm height before squaring/expanding.
            center = right * ((min.x + max.x) * .5f) + down * ((min.y + max.y) * .5f)
                + up * ((max.y - min.y) * .1f);
            size = Mathf.Max(max.x - min.x, max.y - min.y) * 2f;
            return float.IsFinite(size) && size > 0;
        }

        public static Vector2 SearchLead(Vector2 oldWrist, Vector2 wrist, long oldTimestamp,
            long timestamp, long now, float cropSize)
        {
            long interval = timestamp - oldTimestamp;
            if (oldTimestamp <= 0 || interval <= 0 || interval > 180 || now < timestamp)
                return Vector2.zero;
            float fraction = Mathf.Clamp01((float)(now - timestamp) / interval);
            return Vector2.ClampMagnitude((wrist - oldWrist) * fraction, cropSize * .2f);
        }
    }

    internal static class MobileImageSampler
    {
        /// <summary>
        /// Lấy mẫu ảnh camera (Color32, hàng 0 ở dưới cùng) vào tensor NHWC size×size×3, giá trị 0..1.
        /// <paramref name="tensorToImage"/> đổi toạ độ ô tensor (cột, hàng) sang toạ độ pixel ảnh (gốc dưới-trái).
        /// Phần nằm ngoài ảnh được tô đen, giống mẫu BlazeHand của Unity.
        /// </summary>
        public static void Sample(Color32[] pixels, int width, int height, float[] tensor, int size, Affine2D tensorToImage)
        {
            const float inv = 1f / 255f;
            for (int row = 0; row < size; row++)
            {
                for (int col = 0; col < size; col++)
                {
                    Vector2 p = tensorToImage.Apply(new Vector2(col, row));
                    int o = (row * size + col) * 3;
                    if (p.x < 0 || p.y < 0 || p.x > width || p.y > height)
                    {
                        tensor[o] = tensor[o + 1] = tensor[o + 2] = 0f;
                        continue;
                    }

                    float fx = Mathf.Clamp(p.x - .5f, 0, width - 1), fy = Mathf.Clamp(p.y - .5f, 0, height - 1);
                    int x0 = (int)fx, y0 = (int)fy;
                    int x1 = Mathf.Min(x0 + 1, width - 1), y1 = Mathf.Min(y0 + 1, height - 1);
                    float ax = fx - x0, ay = fy - y0;
                    Color32 c00 = pixels[y0 * width + x0], c10 = pixels[y0 * width + x1];
                    Color32 c01 = pixels[y1 * width + x0], c11 = pixels[y1 * width + x1];
                    tensor[o] = Bilerp(c00.r, c10.r, c01.r, c11.r, ax, ay) * inv;
                    tensor[o + 1] = Bilerp(c00.g, c10.g, c01.g, c11.g, ax, ay) * inv;
                    tensor[o + 2] = Bilerp(c00.b, c10.b, c01.b, c11.b, ax, ay) * inv;
                }
            }
        }

        private static float Bilerp(float a, float b, float c, float d, float tx, float ty)
            => Mathf.Lerp(Mathf.Lerp(a, b, tx), Mathf.Lerp(c, d, tx), ty);
    }

    /// <summary>
    /// Clear opening releases immediately. A transient intermediate gap pauses
    /// ink and needs sustained evidence before ending the held stroke.
    /// Confirmation uses monotonic time, not a device-dependent frame count.
    /// </summary>
    internal sealed class MobilePinchState
    {
        internal const float Enter = .24f, Exit = .35f;
        private const float ClearOpen = .50f;
        private const long ReleaseConfirmationMs = 200;
        private long _releaseStartedAtMs = -1, _releaseLastAtMs = -1;

        public bool Pinching, Pending;
        public int Releases;
        public float Ratio;

        /// <param name="lm">21 điểm, toạ độ chuẩn hoá 0..1 của ảnh camera.</param>
        public void Update(Vector2[] lm, float aspect, long monotonicMs)
        {
            float Dist(int a, int b) => new Vector2((lm[a].x - lm[b].x) * aspect, lm[a].y - lm[b].y).magnitude;
            float palm = Mathf.Max(Dist(0, 9), Dist(5, 17));
            Ratio = palm > 1e-5f ? Dist(4, 8) / palm : 999f;

            if (!Pinching)
            {
                CancelReleaseProbe();
                Pinching = Ratio < Enter;
            }
            else if (Ratio <= Exit) CancelReleaseProbe();
            else if (Ratio >= ClearOpen) ConfirmRelease();
            else if (!Pending || _releaseStartedAtMs < 0 || monotonicMs < _releaseLastAtMs)
            {
                Pending = true;
                _releaseStartedAtMs = _releaseLastAtMs = monotonicMs;
            }
            else
            {
                _releaseLastAtMs = monotonicMs;
                if (monotonicMs - _releaseStartedAtMs >= ReleaseConfirmationMs) ConfirmRelease();
            }
        }

        // Missing tracking is not evidence of an open pose. Do not carry an
        // unfinished release timer across a tracking outage or a new track.
        public void CancelReleaseProbe()
        {
            Pending = false;
            _releaseStartedAtMs = _releaseLastAtMs = -1;
        }

        private void ConfirmRelease()
        {
            Pinching = false;
            CancelReleaseProbe();
            Releases++;
        }
    }
}
