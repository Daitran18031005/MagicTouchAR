using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace MagicTouch.Mobile
{
    // Diagnostics only. No Unity API, image data, or tracking state changes on the writer thread.
    internal sealed class MobileTrackingTrace
    {
        internal struct Sample
        {
            public int Sequence, Frame, TrackId, GameState, ReleaseCount;
            public uint CameraVersion, BridgeSampleVersion;
            public long CameraObservedUtcMs, BridgeSourceUtcMs;
            public double PipelineStartMs, PublishMs;
            public bool LandmarkPass, Found, Accepted, Pinching, Pending;
            public float Confidence, ImageWristU, ImageWristV, ImageTipU, ImageTipV;
            public float RawWristX, RawWristY, RawTipX, RawTipY, FilteredTipX, FilteredTipY;
            public float PositionCutoff, PositionBeta, OffsetCutoff, OffsetBeta;
            public int ScreenWidth, ScreenHeight, CameraWidth, CameraHeight, Rotation;
            public bool VerticallyMirrored;
            public bool CursorVisible;
            public float CursorX, CursorY;
            public double RenderMs;
        }

        internal const string MarkerName = "mobile-tracking-trace.enable";
        internal const string Header = "schema,sequence,render_frame,camera_version,camera_observed_utc_ms,pipeline_start_ms,publish_ms,track_id,game_state,landmark_pass,found,accepted,bridge_sample_version,bridge_source_utc_ms,confidence,pinching,pinch_pending,release_count,image_wrist_u,image_wrist_v,image_tip_u,image_tip_v,raw_wrist_x,raw_wrist_y,raw_tip_x,raw_tip_y,filtered_tip_x,filtered_tip_y,position_cutoff,position_beta,offset_cutoff,offset_beta,screen_width,screen_height,camera_width,camera_height,rotation,vertically_mirrored,cursor_visible,cursor_x,cursor_y,render_ms";
        private readonly BlockingCollection<Sample> _queue;
        private readonly Thread _writer;
        private readonly int _maximumSamples;
        private int _closed, _attempted, _dropped, _written;
        private string _error;

        public string FilePath { get; }
        public string Error => Volatile.Read(ref _error);
        public int Dropped => Volatile.Read(ref _dropped);
        public bool IsRecording => Volatile.Read(ref _closed) == 0 && Error == null;

        public MobileTrackingTrace(string root, string label, int capacity = 2048, int maximumSamples = 20000)
        {
            if (capacity < 1 || maximumSamples < 1) throw new ArgumentOutOfRangeException();
            _maximumSamples = maximumSamples;
            _queue = new BlockingCollection<Sample>(capacity);
            var safeLabel = new StringBuilder(40);
            foreach (char c in label ?? "unlabeled")
            {
                if (safeLabel.Length == 40) break;
                safeLabel.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            }
            if (safeLabel.Length == 0) safeLabel.Append("unlabeled");
            FilePath = Path.Combine(root, "TrackingDiagnostics", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
                + "-" + safeLabel + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".csv");
            _writer = new Thread(WriteLoop) { IsBackground = true, Name = "Mobile tracking trace" };
            _writer.Start();
        }

        // Bounded and nonblocking: a slow disk drops diagnostic rows, never waits for disk in Update.
        public bool Record(Sample sample)
        {
            if (!IsRecording) return false;
            int sequence = Interlocked.Increment(ref _attempted);
            if (sequence > _maximumSamples) { Complete(); return false; }
            sample.Sequence = sequence;
            try
            {
                if (_queue.TryAdd(sample)) return true;
            }
            catch (InvalidOperationException) { return false; }
            Interlocked.Increment(ref _dropped);
            return false;
        }

        // Completion only signals the background writer. It performs no file I/O or Join on the game thread.
        public void Complete()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0) _queue.CompleteAdding();
        }

        internal bool WaitForCompletion(int milliseconds) => _writer.Join(milliseconds);

        private void WriteLoop()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                using (var stream = new FileStream(FilePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 32768))
                {
                    writer.WriteLine(Header);
                    var flushClock = Stopwatch.StartNew();
                    int batch = 0;
                    while (!_queue.IsCompleted)
                    {
                        if (_queue.TryTake(out var sample, 250))
                        {
                            WriteSample(writer, sample);
                            Interlocked.Increment(ref _written);
                            batch++;
                        }
                        if (batch >= 128 || flushClock.ElapsedMilliseconds >= 1000)
                        {
                            writer.Flush();
                            flushClock.Restart();
                            batch = 0;
                        }
                    }
                    writer.WriteLine("# completed=1,written=" + _written.ToString(CultureInfo.InvariantCulture)
                        + ",dropped=" + Dropped.ToString(CultureInfo.InvariantCulture));
                }
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _error, ex.GetType().Name + ": " + ex.Message);
                Complete();
            }
            finally { _queue.Dispose(); }
        }

        private static void Number(TextWriter w, double value) { w.Write(','); w.Write(value.ToString("R", CultureInfo.InvariantCulture)); }
        private static void Integer(TextWriter w, long value) { w.Write(','); w.Write(value.ToString(CultureInfo.InvariantCulture)); }
        private static void Flag(TextWriter w, bool value) { w.Write(value ? ",1" : ",0"); }
        private static void WriteSample(TextWriter w, Sample s)
        {
            w.Write('1'); Integer(w,s.Sequence); Integer(w,s.Frame); Integer(w,s.CameraVersion);
            Integer(w,s.CameraObservedUtcMs); Number(w,s.PipelineStartMs); Number(w,s.PublishMs);
            Integer(w,s.TrackId); Integer(w,s.GameState); Flag(w,s.LandmarkPass); Flag(w,s.Found); Flag(w,s.Accepted);
            Integer(w,s.BridgeSampleVersion); Integer(w,s.BridgeSourceUtcMs); Number(w,s.Confidence);
            Flag(w,s.Pinching); Flag(w,s.Pending); Integer(w,s.ReleaseCount);
            Number(w,s.ImageWristU); Number(w,s.ImageWristV); Number(w,s.ImageTipU); Number(w,s.ImageTipV);
            Number(w,s.RawWristX); Number(w,s.RawWristY); Number(w,s.RawTipX); Number(w,s.RawTipY);
            Number(w,s.FilteredTipX); Number(w,s.FilteredTipY);
            Number(w,s.PositionCutoff); Number(w,s.PositionBeta); Number(w,s.OffsetCutoff); Number(w,s.OffsetBeta);
            Integer(w,s.ScreenWidth); Integer(w,s.ScreenHeight); Integer(w,s.CameraWidth); Integer(w,s.CameraHeight);
            Integer(w,s.Rotation); Flag(w,s.VerticallyMirrored);
            Flag(w,s.CursorVisible); Number(w,s.CursorX); Number(w,s.CursorY); Number(w,s.RenderMs); w.WriteLine();
        }
    }
}
