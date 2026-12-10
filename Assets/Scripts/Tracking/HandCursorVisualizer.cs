using UnityEngine;
using UnityEngine.UI;
using TMPro;

namespace MagicTouch.Tracking
{
    /// <summary>
    /// Visual Debug Cursor (Task 3):
    /// ALWAYS tracks the Index Finger tip coordinates on screen.
    /// Provides crystal-clear visual feedback for pinch detection:
    /// - Red: Open Hand (distance >= pinchThreshold)
    /// - Green: Actively Pinching (distance < pinchThreshold)
    /// - Displays live distance and threshold debug metrics below each fingertip.
    /// </summary>
    public class HandCursorVisualizer : MonoBehaviour
    {
        [Header("Cursor Colors")]
        [SerializeField] private Color _openColor = new Color(1.0f, 0.2f, 0.2f, 0.9f);   // Bright Red
        [SerializeField] private Color _pinchColor = new Color(0.0f, 1.0f, 0.35f, 1.0f); // Bright Green

        [Header("Cursor Sizes")]
        [SerializeField] private float _sizeOpen = 30f;
        [SerializeField] private float _sizePinch = 46f;

        [Header("Debug Metrics")]
        [SerializeField] private bool _showDebugLabel = true;

        private TextMeshProUGUI _mobileDiagnosticLabel;
        private MagicTouch.Mobile.MobileHandTracker _mobileTracker;
        private float _nextMobileDiagnosticUpdate;
        private RectTransform _diagnosticPreviewRoot;
        private RawImage _diagnosticCameraImage;
        private readonly RectTransform[] _diagnosticPointRects = new RectTransform[6];
        private static readonly int[] DiagnosticPointIndices = { 0, 3, 4, 7, 8, 9 };
        private bool _diagnosticPreviewWanted = true;
        private Canvas _cursorCanvas;
        private RectTransform _canvasRect;
        private readonly RectTransform[] _cursorRects = new RectTransform[2];
        private readonly Image[] _cursorImages = new Image[2];
        private readonly TextMeshProUGUI[] _debugLabels = new TextMeshProUGUI[2];

        private void Awake()
        {
            SetupCanvasAndCursors();
            CreateMobileDiagnosticLabel();
        }

        private void SetupCanvasAndCursors()
        {
            // Create an overlay Canvas for cursors (highest sorting order)
            GameObject canvasObj = new GameObject("HandCursorCanvas");
            canvasObj.transform.SetParent(transform);

            _cursorCanvas = canvasObj.AddComponent<Canvas>();
            _cursorCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _cursorCanvas.sortingOrder = 9999; // Topmost, always rendered over everything

            CanvasScaler scaler = canvasObj.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1080, 1920);
            scaler.matchWidthOrHeight = 0.5f;

            canvasObj.AddComponent<GraphicRaycaster>();
            _canvasRect = canvasObj.GetComponent<RectTransform>();

            // Generate circular texture
            Texture2D circleTex = CreateCircleTexture(64);
            Sprite circleSprite = Sprite.Create(circleTex, new Rect(0, 0, 64, 64), new Vector2(0.5f, 0.5f));

            for (int i = 0; i < 2; i++)
            {
                // Root cursor object
                GameObject cursorObj = new GameObject($"Cursor_Hand_{i + 1}");
                cursorObj.transform.SetParent(canvasObj.transform, false);

                RectTransform rt = cursorObj.AddComponent<RectTransform>();
                rt.anchorMin = new Vector2(0.5f, 0.5f);
                rt.anchorMax = new Vector2(0.5f, 0.5f);
                rt.pivot = new Vector2(0.5f, 0.5f);
                rt.sizeDelta = new Vector2(_sizeOpen, _sizeOpen);

                // Circle Image
                Image img = cursorObj.AddComponent<Image>();
                img.sprite = circleSprite;
                img.color = _openColor;
                img.raycastTarget = false;

                // High-contrast outline
                Outline outline = cursorObj.AddComponent<Outline>();
                outline.effectColor = Color.black;
                outline.effectDistance = new Vector2(2f, -2f);

                // Debug Metric Label
                GameObject labelObj = new GameObject("DebugMetricLabel");
                labelObj.transform.SetParent(cursorObj.transform, false);

                RectTransform labelRt = labelObj.AddComponent<RectTransform>();
                labelRt.anchorMin = new Vector2(0.5f, 0f);
                labelRt.anchorMax = new Vector2(0.5f, 0f);
                labelRt.pivot = new Vector2(0.5f, 1f);
                labelRt.anchoredPosition = new Vector2(0f, -8f);
                labelRt.sizeDelta = new Vector2(240f, 60f);

                TextMeshProUGUI label = labelObj.AddComponent<TextMeshProUGUI>();
                label.fontSize = 18f;
                label.fontStyle = FontStyles.Bold;
                label.alignment = TextAlignmentOptions.Top;
                label.raycastTarget = false;

                // Add dark background shadow to label for readability
                Outline textOutline = labelObj.AddComponent<Outline>();
                textOutline.effectColor = Color.black;
                textOutline.effectDistance = new Vector2(1.5f, -1.5f);

                cursorObj.SetActive(false);

                _cursorRects[i] = rt;
                _cursorImages[i] = img;
                _debugLabels[i] = label;
            }
        }

        private void CreateMobileDiagnosticLabel()
        {
            if (!_showDebugLabel || !Debug.isDebugBuild || !MagicTouch.Mobile.MobileHandTracker.IsMobileRuntime) return;
            // Separate from the cursor so a lost hand cannot hide the last loss reason.
            var labelObject = new GameObject("MobileTrackingDiagnostics");
            labelObject.transform.SetParent(_canvasRect, false);
            var rect = labelObject.AddComponent<RectTransform>();
            rect.anchorMin = rect.anchorMax = rect.pivot = Vector2.zero;
            rect.anchoredPosition = new Vector2(24f, 80f);
            rect.sizeDelta = new Vector2(1000f, 170f);
            _mobileDiagnosticLabel = labelObject.AddComponent<TextMeshProUGUI>();
            _mobileDiagnosticLabel.fontSize = 22f;
            _mobileDiagnosticLabel.color = Color.white;
            _mobileDiagnosticLabel.outlineColor = Color.black;
            _mobileDiagnosticLabel.outlineWidth = .2f;
            _mobileDiagnosticLabel.raycastTarget = true;
            var toggle = labelObject.AddComponent<Button>();
            toggle.targetGraphic = _mobileDiagnosticLabel;
            toggle.transition = Selectable.Transition.None;
            toggle.onClick.AddListener(() => _diagnosticPreviewWanted = !_diagnosticPreviewWanted);
            CreateDiagnosticCameraPanel();
        }

        private void CreateDiagnosticCameraPanel()
        {
            var panel = new GameObject("TrackingCameraDebug");
            panel.transform.SetParent(_canvasRect, false);
            _diagnosticPreviewRoot = panel.AddComponent<RectTransform>();
            _diagnosticPreviewRoot.anchorMin = _diagnosticPreviewRoot.anchorMax = _diagnosticPreviewRoot.pivot = new Vector2(0f, 1f);
            _diagnosticPreviewRoot.anchoredPosition = new Vector2(16f, -220f);
            _diagnosticPreviewRoot.sizeDelta = new Vector2(320f, 350f);
            var background = panel.AddComponent<Image>();
            background.color = new Color(0f, 0f, 0f, .75f);
            background.raycastTarget = false;

            var cameraObject = new GameObject("ProcessedCameraImage");
            cameraObject.transform.SetParent(panel.transform, false);
            _diagnosticCameraImage = cameraObject.AddComponent<RawImage>();
            _diagnosticCameraImage.raycastTarget = false;
            _diagnosticCameraImage.rectTransform.anchorMin = _diagnosticCameraImage.rectTransform.anchorMax = new Vector2(.5f, .5f);
            _diagnosticCameraImage.rectTransform.pivot = new Vector2(.5f, .5f);
            _diagnosticCameraImage.rectTransform.anchoredPosition = Vector2.zero;

            for (int i = 0; i < DiagnosticPointIndices.Length; i++)
            {
                int joint = DiagnosticPointIndices[i];
                var markerObject = new GameObject("ModelPoint" + joint);
                markerObject.transform.SetParent(cameraObject.transform, false);
                var marker = markerObject.AddComponent<Image>();
                marker.raycastTarget = false;
                marker.color = joint == 4 ? Color.yellow : joint == 8 ? Color.green : Color.white;
                var rect = marker.rectTransform;
                rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(.5f, .5f);
                rect.sizeDelta = Vector2.one * (joint == 4 || joint == 8 ? 9f : 5f);
                _diagnosticPointRects[i] = rect;
            }

            var captionObject = new GameObject("CameraLegend");
            captionObject.transform.SetParent(panel.transform, false);
            var caption = captionObject.AddComponent<TextMeshProUGUI>();
            caption.text = "Camera model · Cái: vàng | Trỏ: xanh";
            caption.fontSize = 18f;
            caption.color = Color.white;
            caption.raycastTarget = false;
            caption.alignment = TextAlignmentOptions.Center;
            var captionRect = caption.rectTransform;
            captionRect.anchorMin = captionRect.anchorMax = captionRect.pivot = new Vector2(.5f, 1f);
            captionRect.anchoredPosition = new Vector2(0f, -6f);
            captionRect.sizeDelta = new Vector2(312f, 42f);
            panel.SetActive(false);
        }

        private void OnDisable()
        {
            if (_mobileTracker != null) _mobileTracker.DiagnosticPreviewRequested = false;
            if (_diagnosticPreviewRoot != null) _diagnosticPreviewRoot.gameObject.SetActive(false);
        }

        private void LateUpdate()
        {
            if (_diagnosticPreviewRoot == null || _mobileTracker == null) return;
            _mobileTracker.DiagnosticPreviewRequested = _diagnosticPreviewWanted;
            bool ready = _mobileTracker.TryGetDiagnosticPreview(out var texture, out var uv,
                out float rotation, out var imageSize, out bool found, out var points);
            bool show = _diagnosticPreviewWanted && ready;
            if (_diagnosticPreviewRoot.gameObject.activeSelf != show) _diagnosticPreviewRoot.gameObject.SetActive(show);
            if (!show) return;
            // Refresh every frame so points always match the published image buffer.
            _diagnosticCameraImage.texture = texture;
            _diagnosticCameraImage.uvRect = uv;
            var rect = _diagnosticCameraImage.rectTransform;
            var size = imageSize * (280f / Mathf.Max(imageSize.x, imageSize.y));
            rect.sizeDelta = size;
            rect.localEulerAngles = new Vector3(0f, 0f, rotation);
            for (int i = 0; i < DiagnosticPointIndices.Length; i++)
            {
                Vector2 point = points[DiagnosticPointIndices[i]];
                bool visible = found && point.x >= 0f && point.x <= 1f && point.y >= 0f && point.y <= 1f;
                var marker = _diagnosticPointRects[i];
                if (marker.gameObject.activeSelf != visible) marker.gameObject.SetActive(visible);
                if (visible) marker.anchoredPosition = DiagnosticPointToLocal(point, uv, size);
            }
        }

        internal static Vector2 DiagnosticPointToLocal(Vector2 point, Rect uv, Vector2 size)
        {
            // Same UV inversion used by MobileHandTracker.TryGetPacketMapping.
            return new Vector2(size.x * ((point.x - uv.x) / uv.width - .5f),
                size.y * ((1f - point.y - uv.y) / uv.height - .5f));
        }

        private void UpdateMobileDiagnostics()
        {
            if (_mobileDiagnosticLabel == null || Time.unscaledTime < _nextMobileDiagnosticUpdate) return;
            _nextMobileDiagnosticUpdate = Time.unscaledTime + .2f;
            if (_mobileTracker == null) _mobileTracker = FindAnyObjectByType<MagicTouch.Mobile.MobileHandTracker>();
            _mobileDiagnosticLabel.text = _mobileTracker != null ? _mobileTracker.GetDiagnosticText() : "Tracker starting...";
        }

        private void Update()
        {
            UpdateMobileDiagnostics();
            if (HandTrackingBridge.Instance == null) return;

            float threshold = HandTrackingBridge.Instance.pinchThreshold;

            for (int i = 0; i < 2; i++)
            {
                bool isDetected = HandTrackingBridge.Instance.IsHandDetected(i);

                if (!isDetected)
                {
                    if (_cursorRects[i] != null && _cursorRects[i].gameObject.activeSelf)
                    {
                        _cursorRects[i].gameObject.SetActive(false);
                    }
                    continue;
                }

                if (_cursorRects[i] != null && !_cursorRects[i].gameObject.activeSelf)
                {
                    _cursorRects[i].gameObject.SetActive(true);
                }

                Vector2 screenPixelPos = HandTrackingBridge.Instance.GetIndexTipScreenPosition(i);
                bool isPinching = HandTrackingBridge.Instance.IsPinching(i);
                float distance = HandTrackingBridge.Instance.GetPinchDistance(i);

                // Map screen pixel position accurately onto the overlay Canvas
                if (_canvasRect != null && _cursorRects[i] != null)
                {
                    RectTransformUtility.ScreenPointToLocalPointInRectangle(
                        _canvasRect,
                        screenPixelPos,
                        null,
                        out Vector2 localPoint
                    );
                    _cursorRects[i].anchoredPosition = localPoint;

                    // Update size & color based on pinch state (Task 3)
                    float targetSize = isPinching ? _sizePinch : _sizeOpen;
                    _cursorRects[i].sizeDelta = Vector2.Lerp(
                        _cursorRects[i].sizeDelta,
                        new Vector2(targetSize, targetSize),
                        Time.unscaledDeltaTime * 25f
                    );

                    Color targetColor = isPinching ? _pinchColor : _openColor;
                    if (_cursorImages[i] != null)
                    {
                        _cursorImages[i].color = Color.Lerp(
                            _cursorImages[i].color,
                            targetColor,
                            Time.unscaledDeltaTime * 25f
                        );
                    }

                    float enterThresh = HandTrackingBridge.Instance.pinchEnterThreshold;
                    float exitThresh = HandTrackingBridge.Instance.pinchExitThreshold;
                    float rawDist = HandTrackingBridge.Instance.GetRawPinchDistance(i);

                    // Update live debug label
                    if (_showDebugLabel && _debugLabels[i] != null)
                    {
                        var hand = HandTrackingBridge.Instance.GetHand(i);
                        if (hand.HasStreamPinch)
                        {
                            double age = System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - hand.SourceTimestamp;
                            float streamEnter = MagicTouch.Mobile.MobileHandTracker.IsMobileRuntime
                                ? MagicTouch.Mobile.MobilePinchState.Enter : .18f;
                            float streamExit = MagicTouch.Mobile.MobileHandTracker.IsMobileRuntime
                                ? MagicTouch.Mobile.MobilePinchState.Exit : .25f;
                            _debugLabels[i].text = $"P{i + 1}: {(isPinching ? "PINCH" : "OPEN")}\nRatio: {hand.PinchRatio:F2} ({streamEnter:F2} / {streamExit:F2})\nRaw: {rawDist:F3} | Age: {age:F0}ms\nReleases: {hand.ReleaseCount}";
                        }
                        else if (isPinching)
                        {
                            _debugLabels[i].text = $"<color=#00FF55><b>P{i + 1}: PINCH</b>\nSmooth: {distance:F3} (&gt; {exitThresh:F2} to exit)\nRaw: {rawDist:F3}</color>";
                        }
                        else
                        {
                            _debugLabels[i].text = $"<color=#FF4444><b>P{i + 1}: OPEN</b>\nSmooth: {distance:F3} (&lt; {enterThresh:F2} to enter)\nRaw: {rawDist:F3}</color>";
                        }
                    }
                }
            }
        }

        private Texture2D CreateCircleTexture(int resolution)
        {
            Texture2D tex = new Texture2D(resolution, resolution, TextureFormat.RGBA32, false);
            float radius = resolution * 0.5f;
            Vector2 center = new Vector2(radius, radius);

            for (int y = 0; y < resolution; y++)
            {
                for (int x = 0; x < resolution; x++)
                {
                    float dist = Vector2.Distance(new Vector2(x, y), center);
                    if (dist <= radius - 2.0f)
                    {
                        tex.SetPixel(x, y, Color.white);
                    }
                    else if (dist <= radius)
                    {
                        float alpha = Mathf.Clamp01(1.0f - (dist - (radius - 2.0f)) / 2.0f);
                        tex.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
                    }
                    else
                    {
                        tex.SetPixel(x, y, Color.clear);
                    }
                }
            }
            tex.Apply();
            return tex;
        }
    }
}
