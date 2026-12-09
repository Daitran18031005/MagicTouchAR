using System;
using System.Collections.Generic;
using System.Reflection;
using MagicTouch.Drawing;
using MagicTouch.Recognition;
using Unity.InferenceEngine;
using UnityEditor;
using UnityEngine;

namespace MagicTouch.EditorTools
{
    // Explicit Edit Mode checks; no scene saves, camera, Python, or gameplay objects.
    public static class AdaptiveGestureCompletionChecks
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        private sealed class ObservedCompletion : Exception { }
        private static void Require(bool ok, string message) { if (!ok) throw new Exception(message); }
        private static object Get(object target, string field) => target.GetType().GetField(field, Flags).GetValue(target);
        private static void Set(object target, string field, object value) => target.GetType().GetField(field, Flags).SetValue(target, value);
        private static void Call(object target, string method, params object[] args)
        {
            try { target.GetType().GetMethod(method, Flags).Invoke(target, args); }
            catch (TargetInvocationException e) when (e.InnerException is ObservedCompletion) { }
        }

        private static List<Point> Stroke(params Vector2[] vertices)
        {
            var points = new List<Point>();
            for (int i = 1; i < vertices.Length; i++)
                for (int j = 0; j < 12; j++) points.Add(new Point(Vector2.Lerp(vertices[i - 1], vertices[i], j / 12f)));
            points.Add(new Point(vertices[vertices.Length - 1]));
            return points;
        }
        private static List<Point> Join(List<Point> first, List<Point> second)
        {
            var result = new List<Point>(first);
            foreach (var p in second) result.Add(new Point(p.X, p.Y, 1));
            return result;
        }

        private static List<Point> Oval(float sweep = 360f, float power = 1f)
        {
            var points = new List<Point>();
            for (int i = 0; i <= 80; i++)
            {
                float angle = (90 + i * sweep / 80) * Mathf.Deg2Rad;
                float c = Mathf.Cos(angle), s = Mathf.Sin(angle);
                points.Add(new Point(200 + 70 * Mathf.Sign(c) * Mathf.Pow(Mathf.Abs(c), power),
                    200 + 90 * Mathf.Sign(s) * Mathf.Pow(Mathf.Abs(s), power)));
            }
            return points;
        }

        public static string Run()
        {
            Require(!Application.isPlaying || (MagicTouch.Gameplay.GameManager.Instance == null && DrawingManager.Instance == null),
                "Use Edit Mode or the isolated CNN test scene.");
            var root = new GameObject("Adaptive completion checks") { hideFlags = HideFlags.HideAndDontSave };
            root.SetActive(false);
            var horizontal = Stroke(new Vector2(100, 180), new Vector2(280, 180));
            var vertical = Stroke(new Vector2(100, 100), new Vector2(100, 280));
            var diagonal = Stroke(new Vector2(100, 280), new Vector2(280, 100));
            var otherDiagonal = Stroke(new Vector2(100, 100), new Vector2(280, 280));
            var bracket = Stroke(new Vector2(280, 280), new Vector2(100, 280), new Vector2(100, 100), new Vector2(280, 100));
            var middle = Stroke(new Vector2(100, 190), new Vector2(235, 190));
            var e = Join(bracket, middle);
            var x = Join(diagonal, otherDiagonal);
            var caret = Stroke(new Vector2(100, 100), new Vector2(190, 280), new Vector2(280, 100));
            var w = Stroke(new Vector2(100, 280), new Vector2(145, 100), new Vector2(190, 235), new Vector2(235, 100), new Vector2(280, 280));
            var circle = Oval();
            var boxyO = Oval(power: .75f);
            var roughO = Oval(power: .5f);
            var openO = Oval(305);
            var tailedO = Oval();
            var longTail = Oval();
            for (int i = 1; i <= 20; i++)
            {
                var p = new Point(200 + i * 10, 290 + i);
                if (i <= 8) tailedO.Add(p);
                longTail.Add(p);
            }
            SentisRecognizer recognizer = null;
            try
            {
                recognizer = root.AddComponent<SentisRecognizer>();
                Set(recognizer, "_modelAsset", AssetDatabase.LoadAssetAtPath<ModelAsset>("Assets/Models/magic_touch_model.onnx"));
                Set(recognizer, "_logDetailedProbabilities", false);
                Call(recognizer, "InitializeSentisWorker");
                Require(recognizer.IsModelLoaded, "CNN did not load.");
                var drawing = root.AddComponent<DrawingManager>();
                Set(drawing, "_sentisRecognizer", recognizer);
                drawing.multiStrokeDelay = .3f; // A saved/user override must not shorten X/E's new continuation window.
                var buffers = (List<Point>[])Get(drawing, "_accumulatedPoints");
                var active = (bool[])Get(drawing, "_isGestureActive");
                var timers = (float[])Get(drawing, "_currentTimer");
                var pending = (PRecognitionResult[])Get(drawing, "_pendingResult");
                int completions = 0;
                PRecognitionResult observed = PRecognitionResult.NoMatch;
                drawing.OnGestureRecognized += (_, r) => { completions++; observed = r; throw new ObservedCompletion(); };

                void Load(int hand, List<Point> points)
                {
                    buffers[hand].Clear(); buffers[hand].AddRange(points);
                    active[hand] = true;
                    ((bool[])Get(drawing, "_wasPinching"))[hand] = true;
                }
                void Release(int hand) => Call(drawing, "UpdateHandGestureState", hand, false, Vector2.zero, Vector3.zero, true);
                void Fast(string name, List<Point> points, GestureSymbol symbol)
                {
                    Load(0, points);
                    int before = completions;
                    Release(0);
                    Require(completions == before + 1 && !active[0] && timers[0] == 0, name + " waited after release");
                    Require(observed.IsMatch && observed.Symbol == symbol, name + " was not recognized: " + observed.Symbol);
                }

                Require(GestureCompletionPolicy.GetContinuationSymbol(horizontal) == GestureSymbol.None, "Horizontal line waits for E");
                Require(GestureCompletionPolicy.GetContinuationSymbol(vertical) == GestureSymbol.None, "Vertical line waits for E");
                Require(GestureCompletionPolicy.GetContinuationSymbol(diagonal) == GestureSymbol.X, "First X diagonal was not retained");
                Require(GestureCompletionPolicy.GetContinuationSymbol(otherDiagonal) == GestureSymbol.X, "Reverse X diagonal was not retained");
                Require(GestureCompletionPolicy.GetContinuationSymbol(bracket) == GestureSymbol.E, "E bracket was not retained");
                Require(!GestureCompletionPolicy.HasRequiredStructure(bracket, GestureSymbol.E), "Incomplete E accepted");
                Require(!GestureCompletionPolicy.HasRequiredStructure(diagonal, GestureSymbol.X), "Single diagonal accepted as X");
                Require(GestureCompletionPolicy.HasRequiredStructure(e, GestureSymbol.E), "Complete E rejected");
                Require(GestureCompletionPolicy.HasRequiredStructure(x, GestureSymbol.X), "Complete X rejected");
                Require(GestureCompletionPolicy.HasClosedLoop(boxyO), "Regression fixture is not a closed O");
                Require(GestureCompletionPolicy.GetContinuationSymbol(boxyO) == GestureSymbol.None,
                    "Closed boxy O incorrectly waits for E's middle stroke");
                Require(!GestureCompletionPolicy.HasClosedLoop(caret), "Open caret accepted as O");
                Require(!GestureCompletionPolicy.HasClosedLoop(Oval(230)), "Incomplete arc accepted as O");
                Require(!GestureCompletionPolicy.HasClosedLoop(bracket), "E prefix accepted as O");
                Require(!GestureCompletionPolicy.HasClosedLoop(w), "W accepted as O");
                Require(!GestureCompletionPolicy.HasClosedLoop(longTail), "Long tail accepted as O");
                Require(GestureCompletionPolicy.MeetsConfidenceThreshold(GestureSymbol.O, .75f, .20f), "O thresholds not relaxed");
                Require(!GestureCompletionPolicy.MeetsConfidenceThreshold(GestureSymbol.O, .74f, .20f), "O below threshold accepted");
                Require(!GestureCompletionPolicy.MeetsConfidenceThreshold(GestureSymbol.O, .80f, .19f), "Ambiguous O accepted");
                Require(!GestureCompletionPolicy.MeetsConfidenceThreshold(GestureSymbol.Caret, .80f, .50f), "Other classes also relaxed");
                Require(GestureCompletionPolicy.GetContinuationSymbol(new List<Point> {
                    new Point(280,280), new Point(100,280), new Point(100,100), new Point(280,100)
                }) == GestureSymbol.E, "Sparse E bracket rejected");
                Require(GestureCompletionPolicy.GetContinuationSymbol(new List<Point> {
                    new Point(1,1), new Point(2,2), new Point(3,3)
                }) == GestureSymbol.None, "Tiny diagonal created a continuation");

                Fast("Horizontal", horizontal, GestureSymbol.HorizontalLine);
                Fast("Vertical", vertical, GestureSymbol.VerticalLine);
                Fast("Caret", caret, GestureSymbol.Caret);
                Fast("W", w, GestureSymbol.W);
                Fast("O", circle, GestureSymbol.O);
                Fast("Boxy O", boxyO, GestureSymbol.O);
                Fast("Rough O below old 85% threshold", roughO, GestureSymbol.O);
                Fast("O with visible gap", openO, GestureSymbol.O);
                Fast("O with short release tail", tailedO, GestureSymbol.O);
                openO.Reverse();
                Fast("Reverse O with gap", openO, GestureSymbol.O);
                Require(!recognizer.Recognize(longTail).IsMatch, "Unknown long-tail sample became a match");
                Require(!recognizer.Recognize(Oval(230)).IsMatch, "Incomplete arc became a match");

                Load(0, diagonal); int count = completions; Release(0);
                Require(completions == count && active[0] && Mathf.Abs(timers[0] - .8f) < .001f, "X prefix did not get 0.8 seconds");
                Require(!pending[0].IsMatch, "X prefix retained a scoring prediction");
                Load(1, bracket); Release(1);
                Require(completions == count && active[1] && Mathf.Abs(timers[1] - .8f) < .001f, "E prefix did not get its own timer");
                ((bool[])Get(drawing, "_wasPinching"))[0] = true;
                Call(drawing, "UpdateHandGestureState", 0, true, Vector2.zero, Vector3.zero, false);
                Require(Mathf.Abs(timers[0] - .8f) < .001f && completions == count, "Timer advanced while drawing");
                ((bool[])Get(drawing, "_wasPinching"))[0] = false;
                timers[0] = 0;
                Call(drawing, "UpdateHandGestureState", 0, false, Vector2.zero, Vector3.zero, false);
                Require(completions == count + 1 && !observed.IsMatch, "Expired X prefix scored");
                Require(active[1] && Mathf.Abs(timers[1] - .8f) < .001f, "Other hand's timer was changed");
                Fast("X", x, GestureSymbol.X);
                Fast("E", e, GestureSymbol.E);
                Load(0, diagonal); Release(0);
                Fast("X after prefix", x, GestureSymbol.X);
                Load(0, bracket); Release(0);
                Fast("E after prefix", e, GestureSymbol.E);
                Load(0, diagonal); Release(0);
                Load(0, Join(diagonal, Stroke(new Vector2(300, 100), new Vector2(400, 280)))); Release(0);
                Require(!observed.IsMatch, "Non-crossing strokes were accepted");

                Set(drawing, "_adaptiveCompletion", false);
                drawing.multiStrokeDelay = .8f;
                Load(0, horizontal); count = completions; Release(0);
                Require(active[0] && completions == count && timers[0] > .7f, "Legacy timing toggle did not restore waiting");
                CheckTestScene(root, horizontal, diagonal, bracket, x, e, boxyO, roughO, openO, tailedO);
                return "PASS: live CNN for -, |, ^, W, X, E and round/boxy/rough/open/short-tail O in gameplay and test scene; incomplete arc, E prefix, caret and long-tail rejection; O-only confidence thresholds; immediate release, X/E continuation, per-hand timers and legacy timing.";
            }
            finally
            {
                if (recognizer != null) Call(recognizer, "DisposeSentisWorker");
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        private static void CheckTestScene(GameObject root, List<Point> line, List<Point> diagonal,
            List<Point> bracket, List<Point> x, List<Point> e, params List<Point>[] loops)
        {
            var test = root.AddComponent<CNNTestScene>();
            var asset = AssetDatabase.LoadAssetAtPath<ModelAsset>("Assets/Models/magic_touch_model.onnx");
            using var worker = new Worker(ModelLoader.Load(asset), BackendType.CPU);
            Set(test, "_worker", worker);
            Set(test, "_autoComplete", true);
            var points = (List<Point>)Get(test, "_points");
            void ClearPreview()
            {
                var preview = (Texture2D)Get(test, "_preview");
                if (preview != null) UnityEngine.Object.DestroyImmediate(preview);
                Set(test, "_preview", null);
            }
            void Draw(List<Point> input, bool newGlyph)
            {
                ClearPreview();
                points.Clear(); points.AddRange(input);
                if (newGlyph) { Set(test, "_autoCommitted", false); Set(test, "_continuation", GestureSymbol.None); }
                Call(test, "CompleteAutomaticStroke");
            }
            try
            {
                Draw(line, true);
                Require((bool)Get(test, "_autoCommitted") && ((PRecognitionResult)Get(test, "_testResult")).IsMatch,
                    "Test scene line did not finish immediately");
                foreach (var loop in loops)
                {
                    Draw(loop, true);
                    Require((bool)Get(test, "_autoCommitted") && ((PRecognitionResult)Get(test, "_testResult")).IsMatch &&
                        ((PRecognitionResult)Get(test, "_testResult")).Symbol == GestureSymbol.O,
                        "Test scene rejected O or treated it as an unfinished E");
                }
                Draw(diagonal, true);
                Require(!(bool)Get(test, "_autoCommitted") && (float)Get(test, "_waitingUntil") > Time.unscaledTime,
                    "Test scene did not wait for X");
                Draw(x, false);
                Require((bool)Get(test, "_autoCommitted") && ((PRecognitionResult)Get(test, "_testResult")).Symbol == GestureSymbol.X,
                    "Test scene did not complete X");
                Draw(bracket, true);
                Require(!(bool)Get(test, "_autoCommitted"), "Test scene accepted incomplete E");
                Draw(e, false);
                Require((bool)Get(test, "_autoCommitted") && ((PRecognitionResult)Get(test, "_testResult")).Symbol == GestureSymbol.E,
                    "Test scene did not complete E");
                Draw(diagonal, true);
                Set(test, "_waitingUntil", Time.unscaledTime - .1f);
                Call(test, "Update");
                Require((bool)Get(test, "_autoCommitted") && !((PRecognitionResult)Get(test, "_testResult")).IsMatch,
                    "Test scene timeout accepted a prefix");
            }
            finally { ClearPreview(); Set(test, "_worker", null); }
        }
    }
}
