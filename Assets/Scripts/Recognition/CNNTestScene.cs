using System;
using System.Collections.Generic;
using System.Linq;
using Unity.InferenceEngine;
using UnityEngine;

namespace MagicTouch.Recognition
{
    /// <summary>Standalone mouse-only diagnostic scene. Never calls gameplay or tracking.</summary>
    public class CNNTestScene : MonoBehaviour
    {
        [SerializeField] private ModelAsset _modelAsset;
        private readonly List<Point> _points = new List<Point>();
        private Worker _worker;
        private Texture2D _preview;
        private bool _drawing;
        private int _stroke;
        private float[] _probabilities;
        private string _message = "Vẽ nhiều nét bằng chuột trái, sau đó bấm NHẬN DIỆN.";
        private Vector2 _scroll;
        private int _sampleLabel = 1;
        private string _saveStatus = "";
        private string _modelHash = "unavailable";
        private bool _autoComplete;
        private bool _autoCommitted;
        private float _waitingUntil;
        private GestureSymbol _continuation;
        private PRecognitionResult _testResult = PRecognitionResult.NoMatch;
        private string _autoStatus = "";
        private static readonly string[] SampleLabels = { "V", "^ (Caret)", "—", "|", "O", "Z", "W", "E", "X", "S", "Unknown" };
        private const float CanvasSize = 400;
        private const float BrushRadius = 1.3f;

        private void Awake()
        {
            // An isolated camera prevents a "No cameras rendering" overlay in Game View.
            var camera = gameObject.AddComponent<Camera>();
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(.10f, .12f, .16f);
            camera.cullingMask = 0;
            try
            {
                if (_modelAsset == null) throw new InvalidOperationException("Chưa gán model ONNX.");
                _worker = new Worker(ModelLoader.Load(_modelAsset), BackendType.CPU);
                string modelPath = System.IO.Path.Combine(Application.dataPath, "Models/magic_touch_model.onnx");
                if (System.IO.File.Exists(modelPath))
                {
                    using var sha = System.Security.Cryptography.SHA256.Create();
                    _modelHash = BitConverter.ToString(sha.ComputeHash(System.IO.File.ReadAllBytes(modelPath))).Replace("-", "").ToLowerInvariant();
                }
            }
            catch (Exception ex) { _message = "Lỗi nạp model: " + ex.Message; }
        }

        private void OnDestroy()
        {
            _worker?.Dispose();
            if (_preview != null) Destroy(_preview);
        }

        private void OnApplicationFocus(bool focused)
        {
            if (focused) return;
            _drawing = false;
            _waitingUntil = 0;
            _autoCommitted = _autoComplete && _points.Count > 0;
            _autoStatus = "Mất focus: lần vẽ đã dừng, vẽ lại để thử tiếp.";
        }

        private void Update()
        {
            if (_autoComplete && !_drawing && _waitingUntil > 0 && Time.unscaledTime >= _waitingUntil)
            {
                _testResult = PRecognitionResult.NoMatch;
                FinishAutomatic("Hết 0,8 giây: chưa hoàn thành " + _continuation);
            }
        }

        private void FinishAutomatic(string status)
        {
            _waitingUntil = 0;
            _continuation = GestureSymbol.None;
            _autoCommitted = true;
            _autoStatus = status + ". Vẽ tiếp để bắt đầu hình mới.";
        }

        private void CompleteAutomaticStroke()
        {
            Recognize();
            GestureSymbol next = GestureCompletionPolicy.GetContinuationSymbol(_points);
            if (next != GestureSymbol.None)
            {
                _continuation = next;
                _waitingUntil = Time.unscaledTime + .8f;
                _testResult = PRecognitionResult.NoMatch;
                return;
            }
            if (_continuation != GestureSymbol.None && _testResult.Symbol != _continuation)
                _testResult = PRecognitionResult.NoMatch;
            FinishAutomatic(_testResult.IsMatch ? "Đã chốt " + _testResult.Symbol : "Không nhận ký tự hợp lệ");
        }

        private void Invalidate()
        {
            _testResult = PRecognitionResult.NoMatch;
            _probabilities = null;
            if (_preview != null) Destroy(_preview);
            _preview = null;
            _message = "Nét đã thay đổi. Bấm NHẬN DIỆN để cập nhật kết quả.";
        }

        private void OnGUI()
        {
            _scroll = GUI.BeginScrollView(new Rect(0, 0, Screen.width, Screen.height),
                _scroll, new Rect(0, 0, 940, 850));
            GUI.Label(new Rect(20, 10, 900, 30), "MOBILE MAGIC CNN — SCENE TEST RIÊNG (không camera tracking / không gameplay)");
            GUI.Label(new Rect(20, 42, 420, 48), _autoComplete
                ? "Giữ chuột trái để vẽ, nhả để tự chốt.\nE: [ rồi nét giữa. X: hai nét chéo."
                : "Giữ chuột trái để vẽ, nhả để ngắt nét.\nBấm NHẬN DIỆN để kiểm tra thủ công.");
            bool auto = GUI.Toggle(new Rect(450, 40, 470, 25), _autoComplete, "TỰ CHỐT: E vẽ [ rồi thêm nét giữa; X hai nét chéo");
            if (auto != _autoComplete)
            {
                _autoComplete = auto;
                _waitingUntil = 0;
                _continuation = GestureSymbol.None;
                _autoCommitted = false;
                _autoStatus = "";
                _drawing = false;
            }
            if (_autoComplete)
                GUI.Label(new Rect(450, 65, 470, 28), _waitingUntil > 0
                    ? $"Đang chờ thêm nét {_continuation}: {Mathf.Max(0, _waitingUntil - Time.unscaledTime):F2}s"
                    : _autoStatus);
            var canvas = new Rect(20, 100, CanvasSize, CanvasSize);
            Color oldColor = GUI.color;
            GUI.color = Color.black;
            GUI.DrawTexture(canvas, Texture2D.whiteTexture);
            GUI.color = oldColor;
            DrawStrokes(canvas);
            HandleMouse(canvas);
            if (GUI.Button(new Rect(20, 515, 125, 36), "XÓA"))
            {
                _points.Clear();
                _drawing = false;
                _waitingUntil = 0;
                _continuation = GestureSymbol.None;
                _autoCommitted = false;
                _autoStatus = "";
                Invalidate();
            }
            GUI.enabled = !_autoComplete;
            if (GUI.Button(new Rect(155, 515, 125, 36), "BỎ NÉT CUỐI") && _points.Count > 0)
            {
                int id = _points[_points.Count - 1].StrokeID;
                _points.RemoveAll(p => p.StrokeID == id);
                Invalidate();
            }
            GUI.enabled = !_autoComplete && _worker != null && _points.Count >= 3;
            if (GUI.Button(new Rect(290, 515, 130, 36), "NHẬN DIỆN")) Recognize();
            GUI.enabled = true;
            GUI.Label(new Rect(450, 90, 450, 26), "Ảnh CNN nhận: 28×28 (phóng to)");
            if (_preview != null) GUI.DrawTexture(new Rect(450, 120, 168, 168), _preview);
            if (_probabilities != null)
            {
                int row = 0;
                foreach (int i in Enumerable.Range(0, _probabilities.Length).OrderByDescending(i => _probabilities[i]))
                {
                    GUI.Label(new Rect(650, 120 + row * 27, 270, 26),
                        $"{SentisRecognizer.ClassToSymbol[i],-16} {_probabilities[i]:P2}");
                    row++;
                }
            }
            GUI.Label(new Rect(20, 565, 900, 75), _message);
            GUI.Label(new Rect(20, 645, 900, 50),
                "Bộ lọc: confidence ≥ 85%, margin ≥ 30%; riêng O ≥ 75%, margin ≥ 20%, vòng gần kín. Đường chéo ≥ 35px.\n" +
                "TỰ CHỐT kiểm tra quy tắc chờ X/E; xanh = nhận đúng, không kiểm tra hạ quái hay tracking.");
            GUI.Label(new Rect(20, 705, 160, 25), "Nhãn đúng của hình:");
            _sampleLabel = GUI.SelectionGrid(new Rect(175, 700, 740, 30), _sampleLabel, SampleLabels, 11);
            GUI.enabled = _points.Count >= 3;
            if (GUI.Button(new Rect(20, 740, 170, 35), "LƯU SAMPLE"))
            {
                try
                {
                    if (_probabilities == null && _worker != null) Recognize();
                    _saveStatus = "Đã lưu: " + RecognitionSampleWriter.Save(_points,
                        SentisRecognizer.ClassToSymbol[_sampleLabel], BrushRadius, _probabilities, _modelHash);
                }
                catch (Exception ex) { _saveStatus = "Không lưu được: " + ex.Message; }
            }
            GUI.enabled = true;
            GUI.Label(new Rect(20, 785, 900, 55), _saveStatus);
            GUI.EndScrollView();
        }

        private void DrawStrokes(Rect canvas)
        {
            Color previousColor = GUI.color;
            if (_autoComplete && _autoCommitted) GUI.color = _testResult.IsMatch ? Color.green : Color.red;
            for (int i = 1; i < _points.Count; i++)
            {
                Point a = _points[i - 1], b = _points[i];
                if (a.StrokeID != b.StrokeID) continue;
                Vector2 start = new Vector2(canvas.x + a.X, canvas.yMax - a.Y);
                Vector2 end = new Vector2(canvas.x + b.X, canvas.yMax - b.Y);
                Matrix4x4 matrix = GUI.matrix;
                GUIUtility.RotateAroundPivot(Mathf.Atan2(end.y - start.y, end.x - start.x) * Mathf.Rad2Deg, start);
                GUI.DrawTexture(new Rect(start.x, start.y - 1.5f, Vector2.Distance(start, end), 3), Texture2D.whiteTexture);
                GUI.matrix = matrix;
            }
            GUI.color = previousColor;
        }

        private void HandleMouse(Rect canvas)
        {
            Event e = Event.current;
            if (e.type == EventType.MouseDown && e.button == 0 && canvas.Contains(e.mousePosition))
            {
                if (_autoComplete && _autoCommitted)
                {
                    _points.Clear();
                    _autoCommitted = false;
                    _continuation = GestureSymbol.None;
                }
                _waitingUntil = 0;
                _autoStatus = "Đang vẽ; mở chuột để kiểm tra.";
                _drawing = true;
                _stroke++;
                AddPoint(canvas, e.mousePosition);
                e.Use();
            }
            else if (e.type == EventType.MouseDrag && _drawing)
            {
                if (canvas.Contains(e.mousePosition)) AddPoint(canvas, e.mousePosition);
                else OnApplicationFocus(false);
                e.Use();
            }
            else if (e.rawType == EventType.MouseUp && _drawing)
            {
                if (canvas.Contains(e.mousePosition)) AddPoint(canvas, e.mousePosition);
                _drawing = false;
                if (_autoComplete) CompleteAutomaticStroke();
            }
        }

        private void AddPoint(Rect canvas, Vector2 mouse)
        {
            _points.Add(new Point(mouse.x - canvas.x, canvas.yMax - mouse.y, _stroke));
            Invalidate();
        }

        private void Recognize()
        {
            _testResult = PRecognitionResult.NoMatch;
            try
            {
                float[] pixels = GesturePreprocessor.RasterizeTo28x28(_points, BrushRadius);
                if (_preview != null) Destroy(_preview);
                _preview = new Texture2D(28, 28, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
                for (int y = 0; y < 28; y++)
                    for (int x = 0; x < 28; x++)
                    {
                        float v = pixels[y * 28 + x];
                        _preview.SetPixel(x, 27 - y, new Color(v, v, v, 1));
                    }
                _preview.Apply();
                using var input = new Tensor<float>(new TensorShape(1, 1, 28, 28), pixels);
                _worker.Schedule(input);
                using var output = _worker.PeekOutput().ReadbackAndClone() as Tensor<float>;
                float[] logits = output.DownloadToArray();
                if (logits.Length != SentisRecognizer.ClassToSymbol.Length)
                    throw new InvalidOperationException("Số lớp ONNX không khớp mapping.");
                float max = logits.Max();
                _probabilities = logits.Select(v => Mathf.Exp(v - max)).ToArray();
                float sum = _probabilities.Sum();
                for (int i = 0; i < logits.Length; i++) _probabilities[i] /= sum;
                int[] order = Enumerable.Range(0, logits.Length).OrderByDescending(i => _probabilities[i]).ToArray();
                int best = order[0];
                float margin = _probabilities[best] - _probabilities[order[1]];
                GestureSymbol symbol = SentisRecognizer.ClassToSymbol[best];
                var bounds = GesturePreprocessor.CalculateBounds(_points);
                string result;
                bool accepted = false;
                GestureSymbol acceptedSymbol = symbol;
                if (bounds.Diagonal < 35) result = "Từ chối: nét quá nhỏ.";
                else if (GestureCompletionPolicy.TryClassifyLine(_points, out GestureSymbol line))
                {
                    accepted = true;
                    acceptedSymbol = line;
                    result = line + " (quy tắc hình học, bỏ qua CNN).";
                }
                else if (symbol == GestureSymbol.Unknown || symbol == GestureSymbol.None) result = "Từ chối: Unknown.";
                else if (!GestureCompletionPolicy.MeetsConfidenceThreshold(symbol, _probabilities[best], margin))
                    result = "Từ chối: confidence hoặc margin dưới ngưỡng.";
                else if (!GestureCompletionPolicy.HasRequiredStructure(_points, symbol))
                    result = "Từ chối: " + GestureCompletionPolicy.StructureRequirement(symbol);
                else { accepted = true; result = "Chấp nhận " + symbol; }
                if (accepted)
                    _testResult = new PRecognitionResult { IsMatch = true, Symbol = acceptedSymbol, Score = _probabilities[best] };
                _message = $"CNN thô: {symbol} ({_probabilities[best]:P2}), margin: {margin:P2}\n" +
                    $"Sau bộ lọc test: {result}\nSố nét: {_points.Select(p => p.StrokeID).Distinct().Count()}";
            }
            catch (Exception ex) { _probabilities = null; _message = "Lỗi nhận diện: " + ex.Message; }
        }
    }
}
