using System;
using System.Collections;
using System.Globalization;
using System.IO;
using Unity.InferenceEngine;
using UnityEngine;
using UnityEngine.Android;
using UnityEngine.UI;
using MagicTouch.CameraControl;
using MagicTouch.Tracking;

namespace MagicTouch.Mobile
{
    [DefaultExecutionOrder(-90)]
    public sealed class MobileHandTracker : MonoBehaviour
    {
        private const string ModelFolder = "MobileHandTracking/";
        private const int NumAnchors = 2016;
        private const int DetectorSize = 192;
        private const int LandmarkSize = 224;
        private const float HeldPinchOffsetCutoff = 1.5f;

        [Tooltip("Điểm tin cậy tối thiểu để coi là thấy tay.")]
        public float scoreThreshold = .5f;

        [Tooltip("Ưu tiên GPU; tự chuyển sang CPU khi thiết bị không hỗ trợ.")]
        public BackendType backend = BackendType.GPUCompute;

        private enum Pass { Idle, DetectInput, LandmarkInput, Detect, Landmarks, Warmup }

        private RawImage _preview;
        private AspectRatioFitter _fitter;
        private WebCamTexture _camera;
        private bool _frontFacing, _paused;
        private readonly MobileCameraStartup _cameraStartup = new MobileCameraStartup();
        private Coroutine _cameraStartupRoutine;
        private bool _cameraReady, _cameraFailed, _cameraPermissionGranted, _modelsFailed;
        private int _width, _height, _rotation;
        private bool _verticallyMirrored;
        private Model _detectorModel, _landmarkModel;
        private Worker _detector, _landmarker;
        private Tensor<float> _detectorTensor, _landmarkTensor, _cameraTensor;
        private ComputeShader _imageSampler;
        private int _sampleKernel;
        private bool _useGpuImages;
        private Tensor<float> _pendingInput, _cpuInput;
        private UnityEngine.Rendering.CommandBuffer _cameraCommands;
        private static readonly TextureTransform CameraTransform = new TextureTransform()
            .SetTensorLayout(TensorLayout.NHWC).SetCoordOrigin(CoordOrigin.BottomLeft);
        private Tensor<float> _output, _confidence, _readOutput, _readConfidence;
        private BackendType _device;
        private Pass _pass;
        private float _startedAt;
        private long _captureTimestamp, _cameraTimestamp;
        private uint _cameraVersion, _scheduledCameraVersion;
        private bool _discardPending;
        private Affine2D _detectorToImage, _landmarksToDetector;
        private float[,] _anchors;
        private float[] _detectorInput, _landmarkInput;
        private Color32[] _pixels;
        private readonly Vector2[] _landmarks = new Vector2[21];
        private readonly MobilePinchState _pinch = new MobilePinchState();
        private bool _previousSamplePinching;
        private int _trackId;
        private bool _handVisible, _hasCrop;
        private readonly Vector2[] _cropPoints = new Vector2[21];
        private Vector2 _lastVisibleWrist;
        private float _lastVisibleAt = -100f, _nextIdleDetection, _nextIdleWarmup;
        private float _handConfidence;
        private string _resultFailure = "none", _lastLossReason = "none";
        private float _resultConfidence, _lastLossConfidence, _lastLossAt = -1f;
        private float _lastReleaseAt = -1f, _lastReleaseRatio, _lastReleaseConfidence;
        private RenderTexture _diagnosticCapture, _diagnosticPublished;
        private UnityEngine.Rendering.CommandBuffer _diagnosticCommands;
        private bool _diagnosticPreviewEnabled, _diagnosticCaptureReady, _diagnosticFrameReady;
        internal bool DiagnosticPreviewRequested;
        private Rect _diagnosticUv;
        private float _diagnosticRotation;
        private Vector2 _diagnosticImageSize;
        private bool _diagnosticFound;
        private readonly Vector2[] _diagnosticLandmarks = new Vector2[21];
        private Tensor<float> _warmupInput;
        private int _pinchDropouts, _shortRecoveries, _idleWarmups;

        private readonly Vector2[] _gameLandmarks = new Vector2[21];
        private HandTrackingBridge _bridge;
        private float _savedPositionCutoff, _savedOffsetCutoff, _savedOffsetBeta;
        private float _metricsStartedAt, _lastDiagnostic;
        private int _cameraFrames, _trackingFrames, _renderFrames;
        private double _captureTotalMs, _sampleTotalMs, _latencyTotalMs;
        private int _captureCount, _sampleCount;
        private bool _running;

        [Tooltip("Nhãn phép đo; chỉ dùng khi chủ động bắt đầu ghi, không bật ghi mặc định.")]
        public string trackingTraceLabel = "unlabeled";
        private MobileTrackingTrace _trackingTrace;
        private float _traceStartedAt;
        private RectTransform _traceCursorRect;
        private MobileTrackingTrace.Sample _pendingTraceSample;
        private bool _hasPendingTraceSample;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            if (!IsMobileRuntime || FindAnyObjectByType<MobileHandTracker>() != null) return;
            new GameObject("[MobileHandTracker]").AddComponent<MobileHandTracker>();
        }

        public static bool IsMobileRuntime =>
            Application.platform == RuntimePlatform.Android || Application.platform == RuntimePlatform.IPhonePlayer;

        private void Awake()
        {
            var background = FindAnyObjectByType<ARCameraBackground>();
            if (background == null || !background.TryGetComponent(out _preview))
            {
                Debug.LogWarning("[MobileHandTracker] Không tìm thấy nền camera.");
                enabled = false;
                return;
            }

            // Bản mobile sở hữu camera; component nền cũ vẫn dành cho laptop.
            background.enabled = false;
            _fitter = _preview.GetComponent<AspectRatioFitter>();

            _cameraPermissionGranted = Application.platform != RuntimePlatform.Android ||
                Permission.HasUserAuthorizedPermission(Permission.Camera);
            if (!_cameraPermissionGranted)
            {
                var callbacks = new PermissionCallbacks();
                callbacks.PermissionGranted += _ =>
                {
                    if (this == null || !isActiveAndEnabled) return;
                    _cameraPermissionGranted = true;
                    OpenCamera();
                };
                callbacks.PermissionDenied += _ =>
                {
                    if (this == null) return;
                    _cameraPermissionGranted = false;
                    Debug.LogWarning("[MobileHandTracker] Người dùng không cho quyền camera.");
                };
                Permission.RequestUserPermission(Permission.Camera, callbacks);
            }
            else
            {
                OpenCamera();
            }
        }

        private void OpenCamera()
        {
            if (_camera != null || !_cameraPermissionGranted || _paused) return;
            if (!_cameraStartup.TryBegin(Time.realtimeSinceStartupAsDouble)) return;
            _cameraReady = _cameraFailed = false;
            StartCameraStartupWatch();
            try
            {
                var devices = WebCamTexture.devices;
                if (devices.Length == 0)
                {
                    Debug.LogWarning("[MobileHandTracker] Không tìm thấy camera.");
                    return;
                }

                var device = devices[0];
                foreach (var candidate in devices)
                {
                    if (!candidate.isFrontFacing) continue;
                    device = candidate;
                    break;
                }

                _frontFacing = device.isFrontFacing;
                _camera = new WebCamTexture(device.name, 640, 480, 60);
                _preview.texture = _camera;
                _preview.raycastTarget = false;
                if (!_paused) _camera.Play();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MobileHandTracker] Không mở được camera: " + ex.Message);
                if (_camera != null) Destroy(_camera);
                _camera = null;
                _preview.texture = null;
            }
        }

        private void StartCameraStartupWatch()
        {
            if (!_paused && _cameraStartupRoutine == null)
                _cameraStartupRoutine = StartCoroutine(WaitForCameraImage());
        }

        private IEnumerator WaitForCameraImage()
        {
            // Allow StartCoroutine to assign its handle before this coroutine can finish.
            yield return null;
            while (!_paused)
            {
                bool fresh = _camera != null && _camera.isPlaying && _camera.width > 16 &&
                    _camera.height > 16 && _camera.didUpdateThisFrame;
                var result = _cameraStartup.Poll(Time.realtimeSinceStartupAsDouble, fresh);
                if (result == CameraStartupResult.Ready)
                {
                    _cameraReady = true;
                    _cameraFailed = false;
                    _cameraStartupRoutine = null;
                    Debug.Log($"[MobileHandTracker] Camera first image ready; attempt={_cameraStartup.Attempts}.");
                    yield break;
                }
                if (result == CameraStartupResult.Failed)
                {
                    if (!_cameraFailed)
                    {
                        _cameraFailed = true;
                        Debug.LogWarning("[MobileHandTracker] Camera không trả ảnh sau hai lần mở.");
                    }
                    // No more reopen attempts. Still accept a late first frame without an app restart.
                }
                if (result == CameraStartupResult.Retry)
                {
                    Debug.LogWarning("[MobileHandTracker] Camera chưa có ảnh, thử mở lại một lần.");
                    if (_camera != null)
                    {
                        try { _camera.Stop(); }
                        catch (Exception ex) { Debug.LogWarning("[MobileHandTracker] Camera stop: " + ex.Message); }
                        _preview.texture = null;
                        Destroy(_camera);
                        _camera = null;
                    }
                    // Release the old native camera before asking for another instance.
                    yield return null;
                    OpenCamera();
                }
                yield return null;
            }
            _cameraStartupRoutine = null;
        }

        private void Start()
        {
            try
            {
                var detector = Resources.Load<ModelAsset>(ModelFolder + "hand_detector");
                var landmarker = Resources.Load<ModelAsset>(ModelFolder + "hand_landmarks_detector");
                var anchors = Resources.Load<TextAsset>(ModelFolder + "anchors");
                if (detector == null || landmarker == null || anchors == null)
                    throw new InvalidOperationException("Thiếu model mobile.");

                _anchors = LoadAnchors(anchors.text);
                _detectorModel = ModelLoader.Load(detector);
                _landmarkModel = ModelLoader.Load(landmarker);
                _detectorInput = new float[DetectorSize * DetectorSize * 3];
                _landmarkInput = new float[LandmarkSize * LandmarkSize * 3];
                _imageSampler = Resources.Load<ComputeShader>(ModelFolder + "MobileHandSampler");
                if (_imageSampler != null) _sampleKernel = _imageSampler.FindKernel("SampleHandImage");
                _useGpuImages = _imageSampler != null && SystemInfo.supportsComputeShaders && SystemInfo.supportsAsyncGPUReadback;

                bool useGpu = backend == BackendType.GPUCompute &&
                    SystemInfo.supportsComputeShaders && SystemInfo.supportsAsyncGPUReadback;
                try
                {
                    CreateWorkers(useGpu ? BackendType.GPUCompute : BackendType.CPU);
                }
                catch (Exception ex) when (useGpu)
                {
                    Debug.LogWarning("[MobileHandTracker] GPU không khởi tạo được: " + ex.Message);
                    CreateWorkers(BackendType.CPU);
                }

                _bridge = HandTrackingBridge.Instance;
                if (_bridge == null) throw new InvalidOperationException("Không tìm thấy HandTrackingBridge.");
                _savedPositionCutoff = _bridge.positionMinCutoff;
                _savedOffsetCutoff = _bridge.fingertipOffsetCutoff;
                _savedOffsetBeta = _bridge.fingertipOffsetBeta;
                // Giảm trễ của bộ lọc ở tần suất mẫu camera mobile, vẫn giữ lọc rung.
                _bridge.positionMinCutoff = Mathf.Max(_savedPositionCutoff, 3f);
                _bridge.fingertipOffsetCutoff = Mathf.Max(_savedOffsetCutoff, 3f);
                _bridge.fingertipOffsetBeta = Mathf.Max(_savedOffsetBeta, .015f);
                _metricsStartedAt = Time.realtimeSinceStartup;
                _lastDiagnostic = _metricsStartedAt;
                CreateDiagnosticPreviewBuffers();
                StartCoroutine(WarmupTracking());
                TryStartRequestedTrace();
            }
            catch (Exception ex)
            {
                Debug.LogError("[MobileHandTracker] Không khởi động được: " + ex.Message);
                _modelsFailed = true;
                ReleaseWorkers();
            }
        }

        private IEnumerator WarmupTracking()
        {
            // Workers were already created in Start. Warm the selected backend once; do not
            // recreate GPU/CPU workers and benchmark both while the camera loading screen waits.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                while (_paused) yield return null;
                double started = Time.realtimeSinceStartupAsDouble;
                bool succeeded = TryScheduleWarmup();
                bool done = false;
                double lastPoll = started;
                double activeSeconds = 0;
                while (succeeded && !done)
                {
                    if (_paused)
                    {
                        yield return null;
                        lastPoll = Time.realtimeSinceStartupAsDouble;
                        continue;
                    }
                    double now = Time.realtimeSinceStartupAsDouble;
                    activeSeconds += now - lastPoll;
                    lastPoll = now;
                    succeeded = TryReadWarmup(out done);
                    if (!done && activeSeconds > 3) succeeded = false;
                    if (succeeded && !done) yield return null;
                }
                if (succeeded)
                {
                    ClearReadbacks();
                    _pass = Pass.Idle;
                    _discardPending = false;
                    _metricsStartedAt = _lastDiagnostic = Time.realtimeSinceStartup;
                    _nextIdleWarmup = Time.realtimeSinceStartup + 2f;
                    _running = true;
                    Debug.Log($"[MobileHandTracker] Tracking ready: {_device}; warmup={(Time.realtimeSinceStartupAsDouble - started) * 1000:F1} ms.");
                    yield break;
                }
                if (_device != BackendType.GPUCompute || !TryCreateWorkers(BackendType.CPU)) break;
                Debug.LogWarning("[MobileHandTracker] GPU không sẵn sàng; khởi động bằng CPU.");
            }
            _modelsFailed = true;
            StopTracking(new InvalidOperationException("Không khởi tạo được nhận diện tay."));
        }

        private bool TryCreateWorkers(BackendType device)
        {
            try { CreateWorkers(device); return true; }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MobileHandTracker] Backend {device} không khả dụng: {ex.Message}");
                return false;
            }
        }

        private bool TryScheduleWarmup()
        {
            try
            {
                _landmarkTensor.Upload(_landmarkInput);
                _landmarker.Schedule(_landmarkTensor);
                RequestOutputs(Pass.Landmarks, _landmarker);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MobileHandTracker] Không khởi động được model: " + ex.Message);
                return false;
            }
        }

        private bool TryReadWarmup(out bool done)
        {
            try { done = TryReadOutputs(); return true; }
            catch (Exception ex)
            {
                Debug.LogWarning("[MobileHandTracker] Không đọc được kết quả khởi động: " + ex.Message);
                done = false;
                return false;
            }
        }

        private void CreateWorkers(BackendType device)
        {
            ReleaseWorkers();
            _device = device;
            _detector = new Worker(_detectorModel, device);
            _landmarker = new Worker(_landmarkModel, device);
            _detectorTensor = new Tensor<float>(new TensorShape(1, DetectorSize, DetectorSize, 3));
            _landmarkTensor = new Tensor<float>(new TensorShape(1, LandmarkSize, LandmarkSize, 3));
            _warmupInput = new Tensor<float>(new TensorShape(1, LandmarkSize, LandmarkSize, 3), _landmarkInput);
            if (_useGpuImages)
                _cameraCommands = new UnityEngine.Rendering.CommandBuffer { name = "Mobile hand camera input" };
            Debug.Log($"[MobileHandTracker] Inference backend: {device}.");
        }

        private void ReleaseWorkers()
        {
            _pass = Pass.Idle;
            ClearReadbacks();
            _detector?.Dispose();
            _landmarker?.Dispose();
            _warmupInput?.Dispose();
            _warmupInput = null;
            _pendingInput = null;
            _cpuInput?.Dispose();
            _cpuInput = null;
            _detectorTensor?.Dispose();
            _landmarkTensor?.Dispose();
            _cameraCommands?.Dispose();
            _cameraCommands = null;
            _cameraTensor?.Dispose();
            _cameraTensor = null;
            _detector = _landmarker = null;
            _detectorTensor = _landmarkTensor = null;
        }

        private void OnApplicationPause(bool paused)
        {
            _paused = paused;
            if (paused)
            {
                StopTrackingTrace();
                if (_cameraStartupRoutine != null) StopCoroutine(_cameraStartupRoutine);
                _cameraStartupRoutine = null;
                _cameraReady = false;
                _cameraStartup.Reset();
                _camera?.Stop();
                _discardPending = _pass != Pass.Idle;
                _hasCrop = _handVisible = false;
                _lastVisibleAt = -100f;
            }
            else
            {
                _metricsStartedAt = _lastDiagnostic = Time.realtimeSinceStartup;
                _renderFrames = _cameraFrames = _trackingFrames = _captureCount = _sampleCount = 0;
                _captureTotalMs = _sampleTotalMs = _latencyTotalMs = 0;
                _cameraPermissionGranted = Application.platform != RuntimePlatform.Android ||
                    Permission.HasUserAuthorizedPermission(Permission.Camera);
                if (_camera == null)
                {
                    if (_cameraPermissionGranted) OpenCamera();
                }
                else if (_cameraPermissionGranted && !_camera.isPlaying)
                {
                    _cameraStartup.TryBegin(Time.realtimeSinceStartupAsDouble);
                    _cameraReady = _cameraFailed = false;
                    _camera.Play();
                    StartCameraStartupWatch();
                }
            }
        }

        private void OnDestroy()
        {
            _running = false;
            StopTrackingTrace();
            StopAllCoroutines();
            ReleaseWorkers();
            ReleaseDiagnosticPreviewBuffers();
            if (_bridge != null)
            {
                _bridge.positionMinCutoff = _savedPositionCutoff;
                _bridge.fingertipOffsetCutoff = _savedOffsetCutoff;
                _bridge.fingertipOffsetBeta = _savedOffsetBeta;
            }
            if (_camera != null)
            {
                _camera.Stop();
                Destroy(_camera);
            }
        }

        private void Update()
        {
            UpdateMobileLoadingMessage();
            if (!_running || _paused || !_cameraReady || _camera == null || !_camera.isPlaying || _camera.width <= 16) return;

            try
            {
                float now = Time.realtimeSinceStartup;
                _renderFrames++;
                if (_camera.didUpdateThisFrame)
                {
                    _cameraFrames++;
                    _cameraVersion++;
                    _cameraTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                }
                LogPerformance(now);
                UpdateCameraGeometry();
                EnsureCameraHandshake();
                if (_pass == Pass.DetectInput || _pass == Pass.LandmarkInput)
                {
                    if (!_pendingInput.IsReadbackRequestDone())
                    {
                        if (now - _startedAt > 3f) throw new TimeoutException("GPU chưa trả ảnh cho CPU.");
                        return;
                    }
                    if (_discardPending)
                    {
                        _discardPending = false;
                        _pendingInput = null;
                        _pass = Pass.Idle;
                    }
                    else
                    {
                        bool detect = _pass == Pass.DetectInput;
                        _cpuInput?.Dispose();
                        _cpuInput = (Tensor<float>)_pendingInput.ReadbackAndClone();
                        _pendingInput = null;
                        var worker = detect ? _detector : _landmarker;
                        worker.Schedule(_cpuInput);
                        RequestOutputs(detect ? Pass.Detect : Pass.Landmarks, worker);
                        return;
                    }
                }
                if (_pass != Pass.Idle)
                {
                    if (!TryReadOutputs())
                    {
                        if (_device == BackendType.GPUCompute && now - _startedAt > 3f)
                            throw new TimeoutException("GPU chưa trả kết quả tracking.");
                        return;
                    }

                    if (_discardPending)
                    {
                        ClearReadbacks();
                        _discardPending = false;
                        _pass = Pass.Idle;
                    }
                    else if (_pass == Pass.Warmup)
                    {
                        ClearReadbacks();
                        _pass = Pass.Idle;
                    }
                    else if (_pass == Pass.Detect)
                    {
                        bool detected = TryDecodeDetection();
                        ClearReadbacks();
                        if (detected)
                        {
                            ScheduleLandmarks();
                            return;
                        }
                        Publish(false, now);
                    }
                    else
                    {
                        bool found = TryDecodeLandmarks();
                        ClearReadbacks();
                        Publish(found, now);
                    }
                }

                bool waitingForHand = !_hasCrop && now - _lastVisibleAt > .5f;
                if (waitingForHand)
                {
                    if (now >= _nextIdleWarmup)
                    {
                        _nextIdleWarmup = now + 2f;
                        _startedAt = now;
                        _landmarker.Schedule(_warmupInput);
                        RequestOutputs(Pass.Warmup, _landmarker);
                        _idleWarmups++;
                        return;
                    }
                    if (now < _nextIdleDetection) return;
                    _nextIdleDetection = now + .1f;
                }
                // Lấy ảnh mới nhất ngay khi worker rảnh, không bỏ thêm một nhịp camera.
                if (_cameraVersion == _scheduledCameraVersion) return;
                _startedAt = now;
                _scheduledCameraVersion = _cameraVersion;
                _captureTimestamp = _cameraTimestamp;
                double captureStart = Time.realtimeSinceStartupAsDouble;
                if (_useGpuImages)
                {
                    var shape = new TensorShape(1, _height, _width, 3);
                    if (_cameraTensor == null || _cameraTensor.shape != shape)
                    {
                        _cameraTensor?.Dispose();
                        _cameraTensor = new Tensor<float>(shape);
                    }
                    // Giữ một ảnh gốc trên GPU cho cả detection và landmark, không kéo ảnh về CPU.
                    _cameraCommands.Clear();
                    _cameraCommands.ToTensor(_camera, _cameraTensor, CameraTransform);
                    Graphics.ExecuteCommandBuffer(_cameraCommands);
                }
                else
                {
                    if (_pixels == null || _pixels.Length != _width * _height)
                        _pixels = new Color32[_width * _height];
                    _camera.GetPixels32(_pixels);
                }
                _captureTotalMs += (Time.realtimeSinceStartupAsDouble - captureStart) * 1000;
                _captureCount++;
                CaptureDiagnosticImage();

                if (_hasCrop)
                    ScheduleLandmarks();
                else
                    ScheduleDetection();
            }
            catch (Exception ex)
            {
                if (_device == BackendType.GPUCompute)
                {
                    Debug.LogWarning("[MobileHandTracker] Chuyển sang CPU: " + ex.Message);
                    _hasCrop = _handVisible = _discardPending = false;
                    try { CreateWorkers(BackendType.CPU); }
                    catch (Exception fallbackError) { StopTracking(fallbackError); }
                }
                else if (_useGpuImages)
                {
                    Debug.LogWarning("[MobileHandTracker] Chuyển chuẩn bị ảnh sang CPU: " + ex.Message);
                    _useGpuImages = false;
                    _hasCrop = _handVisible = _discardPending = false;
                    try { CreateWorkers(BackendType.CPU); }
                    catch (Exception fallbackError) { StopTracking(fallbackError); }
                }
                else StopTracking(ex);
            }
        }

        private void StopTracking(Exception ex)
        {
            Debug.LogError("[MobileHandTracker] Tracking dừng: " + ex.Message);
            _running = false;
            ReleaseWorkers();
        }

        private void UpdateCameraGeometry()
        {
            int width = _camera.width, height = _camera.height;
            int rotation = _camera.videoRotationAngle;
            bool vertical = _camera.videoVerticallyMirrored;
            if (width == _width && height == _height && rotation == _rotation && vertical == _verticallyMirrored)
                return;

            _width = width;
            _height = height;
            _rotation = rotation;
            _verticallyMirrored = vertical;
            _discardPending |= _pass != Pass.Idle;
            _hasCrop = _handVisible = false;
            _lastVisibleAt = -100f;

            var center = new Vector2(width * .5f, height * .5f);
            float scale = (float)Mathf.Max(width, height) / DetectorSize;
            _detectorToImage = Affine2D.Translate(center)
                .Then(Affine2D.Scale(1f, vertical ? -1f : 1f))
                .Then(Affine2D.Rotate(rotation * Mathf.Deg2Rad))
                .Then(Affine2D.Scale(scale, -scale))
                .Then(Affine2D.Translate(-Vector2.one * (DetectorSize * .5f)));

            bool sideways = rotation == 90 || rotation == 270;
            // Mirror theo chiều ngang màn hình, tức theo trục Y của ảnh thô khi xoay 90/270 độ.
            bool flipX = _frontFacing && !sideways;
            bool flipY = vertical ^ (_frontFacing && sideways);
            _preview.uvRect = new Rect(flipX ? 1 : 0, flipY ? 1 : 0, flipX ? -1 : 1, flipY ? -1 : 1);

            var rect = _preview.rectTransform;
            rect.localEulerAngles = new Vector3(0, 0, -rotation);
            rect.localScale = Vector3.one;
            if (_fitter != null) _fitter.enabled = false;
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(.5f, .5f);
            rect.anchoredPosition = Vector2.zero;
        }

        private void LateUpdate()
        {
            if (_hasPendingTraceSample) FlushTrackingTraceAfterCursorUpdate();
            if (_preview == null || _width == 0) return;
            var rect = _preview.rectTransform;
            if (!(rect.parent is RectTransform parent)) return;

            bool sideways = _rotation == 90 || _rotation == 270;
            float scale = Mathf.Max(parent.rect.width / (sideways ? _height : _width),
                parent.rect.height / (sideways ? _width : _height));
            var size = new Vector2(_width * scale, _height * scale);
            if (rect.sizeDelta != size) rect.sizeDelta = size;
        }

        private void ScheduleDetection()
        {
            SampleInput(_detectorTensor, _detectorInput, DetectorSize, _detectorToImage);
            ScheduleModel(Pass.Detect, _detector, _detectorTensor);
        }

        private void ScheduleLandmarks()
        {
            var cropToImage = _detectorToImage.Then(_landmarksToDetector);
            SampleInput(_landmarkTensor, _landmarkInput, LandmarkSize, cropToImage);
            ScheduleModel(Pass.Landmarks, _landmarker, _landmarkTensor);
        }

        private void SampleInput(Tensor<float> tensor, float[] cpuInput, int size, Affine2D transform)
        {
            double started = Time.realtimeSinceStartupAsDouble;
            if (_useGpuImages)
            {
                _imageSampler.SetBuffer(_sampleKernel, "_Image", ComputeTensorData.Pin(_cameraTensor).buffer);
                _imageSampler.SetBuffer(_sampleKernel, "_Output", ComputeTensorData.Pin(tensor).buffer);
                _imageSampler.SetInt("_Width", _width);
                _imageSampler.SetInt("_Height", _height);
                _imageSampler.SetInt("_Size", size);
                _imageSampler.SetVector("_RowX", new Vector4(transform.A, transform.B, transform.Tx, 0));
                _imageSampler.SetVector("_RowY", new Vector4(transform.C, transform.D, transform.Ty, 0));
                _imageSampler.Dispatch(_sampleKernel, (size + 7) / 8, (size + 7) / 8, 1);
            }
            else
            {
                MobileImageSampler.Sample(_pixels, _width, _height, cpuInput, size, transform);
                tensor.Upload(cpuInput);
            }
            _sampleTotalMs += (Time.realtimeSinceStartupAsDouble - started) * 1000;
            _sampleCount++;
        }

        private void ScheduleModel(Pass pass, Worker worker, Tensor<float> input)
        {
            if (_device == BackendType.CPU && _useGpuImages)
            {
                _pendingInput = input;
                input.ReadbackRequest();
                _pass = pass == Pass.Detect ? Pass.DetectInput : Pass.LandmarkInput;
                return;
            }
            worker.Schedule(input);
            RequestOutputs(pass, worker);
        }

        private void RequestOutputs(Pass pass, Worker worker)
        {
            _output = (Tensor<float>)worker.PeekOutput("Identity");
            _confidence = (Tensor<float>)worker.PeekOutput("Identity_1");
            if (_device == BackendType.GPUCompute)
            {
                // Đo đường đọc trực tiếp các đầu ra nhỏ, tránh hàng đợi readback kéo dài nhiều frame.
                _readOutput = (Tensor<float>)_output.ReadbackAndClone();
                _readConfidence = (Tensor<float>)_confidence.ReadbackAndClone();
            }
            else
            {
                _output.ReadbackRequest();
                _confidence.ReadbackRequest();
            }
            _pass = pass;
        }

        private bool TryReadOutputs()
        {
            // Mỗi kết quả GPU chỉ tồn tại trong khung hình nó hoàn thành.
            if (_readOutput == null && _output.IsReadbackRequestDone())
                _readOutput = (Tensor<float>)_output.ReadbackAndClone();
            if (_readConfidence == null && _confidence.IsReadbackRequestDone())
                _readConfidence = (Tensor<float>)_confidence.ReadbackAndClone();
            return _readOutput != null && _readConfidence != null;
        }

        private void ClearReadbacks()
        {
            _readOutput?.Dispose();
            _readConfidence?.Dispose();
            _readOutput = _readConfidence = null;
            _output = _confidence = null;
        }

        private bool TryDecodeDetection()
        {
            var values = _readConfidence.AsReadOnlySpan();
            int best = 0;
            for (int i = 1; i < NumAnchors; i++)
                if (values[i] > values[best]) best = i;
            float score = 1f / (1f + Mathf.Exp(-Mathf.Clamp(values[best], -100f, 100f)));
            _resultConfidence = score;
            if (!(score >= scoreThreshold)) return RejectedResult("palm_score");

            var boxes = _readOutput;
            var anchor = DetectorSize * new Vector2(_anchors[best, 0], _anchors[best, 1]);
            var center = anchor + new Vector2(boxes[0, best, 0], boxes[0, best, 1]);
            float size = Mathf.Max(boxes[0, best, 2], boxes[0, best, 3]);
            var up = (new Vector2(boxes[0, best, 8], boxes[0, best, 9]) -
                new Vector2(boxes[0, best, 4], boxes[0, best, 5])).normalized;
            return SetCrop(center + .5f * size * up, size * 2.6f, up) || RejectedResult("palm_crop");
        }

        private bool TryDecodeLandmarks()
        {
            _handConfidence = _readConfidence[0];
            _resultConfidence = _handConfidence;
            if (!(_handConfidence >= scoreThreshold)) return RejectedResult("landmark_score");
            var points = _readOutput;
            var cropToDetector = _landmarksToDetector;
            var cropToImage = _detectorToImage.Then(cropToDetector);
            for (int i = 0; i < 21; i++)
            {
                var point = new Vector2(points[3 * i], points[3 * i + 1]);
                if (!float.IsFinite(point.x) || !float.IsFinite(point.y)) return RejectedResult("invalid_xy");
                _cropPoints[i] = cropToDetector.Apply(point);
                var image = cropToImage.Apply(point);
                _landmarks[i] = new Vector2(image.x / _width, 1f - image.y / _height);
            }

            if (!MobileTrackingContinuity.TryGetSearchCrop(_cropPoints, out var center, out var size, out var up))
                return RejectedResult("palm_geometry");
            // Follow the measured palm ROI. Extrapolating its raw wrist displacement also
            // amplifies landmark noise while a hand is stationary; the existing 2x palm
            // context already leaves room for motion between camera samples.
            _hasCrop = SetCrop(center, size, up);
            return _hasCrop || RejectedResult("crop_bounds");
        }

        private bool SetCrop(Vector2 center, float size, Vector2 up)
        {
            if (!(size >= 8f && size <= DetectorSize * 2f) || up.sqrMagnitude < .5f ||
                !float.IsFinite(center.x) || !float.IsFinite(center.y)) return false;

            var down = -up;
            var right = new Vector2(down.y, -down.x);
            float scale = size / LandmarkSize;
            _landmarksToDetector = Affine2D.Translate(center)
                .Then(new Affine2D { A = right.x * scale, B = down.x * scale, C = right.y * scale, D = down.y * scale })
                .Then(Affine2D.Translate(-Vector2.one * (LandmarkSize * .5f)));
            return true;
        }

        private void Publish(bool found, float now)
        {
            bool landmarkPass = _pass == Pass.Landmarks;
            uint previousVersion = _trackingTrace != null && _bridge != null ? _bridge.GetHand(0).SampleVersion : 0;
            _pass = Pass.Idle;
            _trackingFrames++;
            _latencyTotalMs += (Time.realtimeSinceStartupAsDouble - _startedAt) * 1000;
            if (found && !TryGetPacketMapping(out _imageToPacket))
            {
                _resultFailure = "screen_mapping";
                found = false;
            }
            if (!found && _handVisible)
            {
                _lastLossReason = _resultFailure;
                _lastLossConfidence = _resultConfidence;
                _lastLossAt = now;
            }
            if (found)
            {
                var wrist = _bridge.NormalizedToScreenSpace(_imageToPacket.Apply(_landmarks[0]));
                if (!_handVisible)
                {
                    bool recovered = MobileTrackingContinuity.CanResume(now - _lastVisibleAt,
                        _lastVisibleWrist, wrist, Screen.height);
                    if (recovered) _shortRecoveries++;
                    else
                    {
                        _trackId++;
                        ResetPinch();
                    }
                }
                int previousReleases = _pinch.Releases;
                _pinch.Update(_landmarks, (float)_width / _height,
                    (long)(Time.realtimeSinceStartupAsDouble * 1000d));
                if (_pinch.Releases != previousReleases)
                {
                    _lastReleaseAt = now;
                    _lastReleaseRatio = _pinch.Ratio;
                    _lastReleaseConfidence = _handConfidence;
                }
                _lastVisibleAt = now;
                _lastVisibleWrist = wrist;
                _nextIdleWarmup = now + 2f;
            }
            else
            {
                if (_handVisible && _pinch.Pinching)
                {
                    _pinchDropouts++;
                    Debug.Log($"[MobileHandTracker] Lost during pinch: confidence={_handConfidence:F2}, track={_trackId}.");
                }
                _hasCrop = false;
            }

            _handVisible = found;
            PublishDiagnosticImage(found);
            FeedGame(found);
            if (_trackingTrace != null)
            {
                try { RecordTrackingTrace(found, landmarkPass, previousVersion); }
                catch (Exception ex)
                {
                    StopTrackingTrace();
                    Debug.LogWarning("[MobileTrackingTrace] Dừng ghi: " + ex.Message);
                }
            }
        }

        private Affine2D _imageToPacket;

        private bool TryGetPacketMapping(out Affine2D mapping)
        {
            mapping = default;
            var bridge = HandTrackingBridge.Instance;
            var rect = _preview.rectTransform;
            if (bridge == null || rect.rect.width <= 10f || rect.rect.height <= 10f) return false;

            // Dùng chính phép chiếu của game để chuyển ảnh camera đã lật/xoay thành hệ tọa độ gói UDP.
            var origin = bridge.NormalizedToScreenSpace(Vector2.zero);
            var x = bridge.NormalizedToScreenSpace(Vector2.right) - origin;
            var y = bridge.NormalizedToScreenSpace(Vector2.up) - origin;
            float determinant = x.x * y.y - x.y * y.x;
            if (Mathf.Abs(determinant) < 1f) return false;

            var canvas = _preview.canvas;
            var uiCamera = canvas == null || canvas.rootCanvas.renderMode == RenderMode.ScreenSpaceOverlay ?
                null : canvas.worldCamera != null ? canvas.worldCamera : Camera.main;
            var uv = _preview.uvRect;
            Vector2 Project(float u, float v)
            {
                var local = new Vector2(
                    rect.rect.xMin + rect.rect.width * ((u - uv.x) / uv.width),
                    rect.rect.yMin + rect.rect.height * ((1f - v - uv.y) / uv.height));
                return RectTransformUtility.WorldToScreenPoint(uiCamera, rect.TransformPoint(local));
            }

            var p = Project(0f, 0f);
            var dx = Project(1f, 0f) - p;
            var dy = Project(0f, 1f) - p;
            var screenToPacket = new Affine2D
            {
                A = y.y / determinant, B = -y.x / determinant,
                C = -x.y / determinant, D = x.x / determinant,
            };
            mapping = screenToPacket.Then(new Affine2D
            {
                A = dx.x, B = dy.x, C = dx.y, D = dy.y, Tx = p.x - origin.x, Ty = p.y - origin.y,
            });
            return true;
        }

        private void ResetPinch()
        {
            _pinch.Pinching = _pinch.Pending = false;
            _pinch.Releases = 0;
            _pinch.CancelReleaseProbe();
            _previousSamplePinching = false;
        }

        private void UpdateMobileLoadingMessage()
        {
            var game = MagicTouch.Gameplay.GameManager.Instance;
            if (game == null || game.currentState != MagicTouch.Gameplay.GameState.WaitingForCamera || game.loadingText == null) return;
            string message = !_cameraPermissionGranted ? "Cần cho phép truy cập camera để chơi."
                : _cameraFailed ? "Chưa nhận được hình camera. Đóng ứng dụng đang dùng camera rồi mở lại game."
                : _modelsFailed ? "Không thể khởi tạo nhận diện tay. Hãy mở lại game."
                : !_cameraReady ? "Đang kết nối camera..."
                : !_running ? "Đang chuẩn bị nhận diện tay..." : null;
            if (message != null && game.loadingText.text != message) game.loadingText.text = message;
        }

        private void EnsureCameraHandshake()
        {
            // Chỉ gọi sau khi model đã khởi tạo và camera đã có ảnh hợp lệ.
            // Mỗi vòng chơi mới đều nhận tín hiệu, kể cả khi chưa giơ tay.
            var game = MagicTouch.Gameplay.GameManager.Instance;
            if (game != null && game.currentState == MagicTouch.Gameplay.GameState.WaitingForCamera)
                game.StartGame();
        }

        private void FeedGame(bool found)
        {
            if (_bridge == null) return;
            if (!found)
            {
                _pinch.CancelReleaseProbe();
                _previousSamplePinching = false;
                _bridge.fingertipOffsetCutoff = Mathf.Max(_savedOffsetCutoff, 3f);
                _bridge.SetHandLost(0);
                return;
            }

            for (int i = 0; i < _landmarks.Length; i++)
                _gameLandmarks[i] = _imageToPacket.Apply(_landmarks[i]);
            // Palm translation keeps its fast mobile settings. Only smooth the
            // noisier finger-to-wrist offset more once the pinch is held. Preserve
            // the adaptive gain, filter history and fast pinch entry/release.
            bool heldPinch = _pinch.Pinching && _previousSamplePinching;
            _bridge.fingertipOffsetCutoff = Mathf.Max(_savedOffsetCutoff,
                heldPinch ? HeldPinchOffsetCutoff : 3f);
            // Chạy trước DrawingManager/HandCursorVisualizer, không chờ vòng nhận UDP ở frame sau.
            _bridge.ProcessHandLandmarks(0, _gameLandmarks, _captureTimestamp, _trackId,
                _pinch.Pinching, _pinch.Releases, _pinch.Ratio, _pinch.Pending, usePinchMidpoint: _pinch.Pinching);
            _previousSamplePinching = _pinch.Pinching;
        }

        private void TryStartRequestedTrace()
        {
            try
            {
                string marker = Path.Combine(Application.persistentDataPath, MobileTrackingTrace.MarkerName);
                if (!File.Exists(marker)) return;
                if (new FileInfo(marker).Length > 256) throw new InvalidDataException("Nhãn trace dài quá 256 byte.");
                string label = File.ReadAllText(marker).Trim();
                BeginTrackingTrace(string.IsNullOrEmpty(label) ? "unlabeled" : label);
            }
            catch (Exception ex) { Debug.LogWarning("[MobileTrackingTrace] Không bật ghi: " + ex.Message); }
        }

        [ContextMenu("Tracking diagnostics/Start trace")]
        private void StartTrackingTraceFromInspector() => BeginTrackingTrace(trackingTraceLabel);

        public void BeginTrackingTrace(string label)
        {
            StopTrackingTrace();
            try
            {
                _trackingTrace = new MobileTrackingTrace(Application.persistentDataPath, label);
                _traceStartedAt = Time.realtimeSinceStartup;
                var visualizer = FindAnyObjectByType<HandCursorVisualizer>();
                _traceCursorRect = visualizer != null
                    ? visualizer.transform.Find("HandCursorCanvas/Cursor_Hand_1") as RectTransform : null;
                Debug.Log("[MobileTrackingTrace] Bắt đầu (tối đa 180 giây): " + _trackingTrace.FilePath);
            }
            catch (Exception ex) { Debug.LogWarning("[MobileTrackingTrace] Không bật ghi: " + ex.Message); }
        }

        [ContextMenu("Tracking diagnostics/Stop trace")]
        public void StopTrackingTrace()
        {
            var trace = _trackingTrace;
            if (trace == null) return;
            _trackingTrace = null;
            _hasPendingTraceSample = false;
            _traceCursorRect = null;
            trace.Complete();
            Debug.Log($"[MobileTrackingTrace] Dừng: {trace.FilePath}; dropped={trace.Dropped}; error={trace.Error ?? "none"}.");
        }

        private void RecordTrackingTrace(bool found, bool landmarkPass, uint previousVersion)
        {
            var trace = _trackingTrace;
            if (trace == null) return;
            if (trace.Error != null || !trace.IsRecording || Time.realtimeSinceStartup - _traceStartedAt >= 180f)
            {
                StopTrackingTrace();
                return;
            }
            var hand = _bridge != null ? _bridge.GetHand(0) : null;
            bool valid = found && hand != null && hand.IsDetected;
            float scale = 1080f / Mathf.Max(1, Screen.height);
            var game = MagicTouch.Gameplay.GameManager.Instance;
            var sample = new MobileTrackingTrace.Sample
            {
                Frame = Time.frameCount, CameraVersion = _scheduledCameraVersion,
                CameraObservedUtcMs = _captureTimestamp, PipelineStartMs = _startedAt * 1000.0,
                PublishMs = Time.realtimeSinceStartupAsDouble * 1000.0,
                TrackId = _trackId, GameState = game != null ? (int)game.currentState : -1,
                LandmarkPass = landmarkPass, Found = found,
                Accepted = valid && hand.SampleVersion != previousVersion && hand.SourceTimestamp == _captureTimestamp,
                BridgeSampleVersion = hand != null ? hand.SampleVersion : 0,
                BridgeSourceUtcMs = hand != null ? hand.SourceTimestamp : 0,
                Confidence = landmarkPass ? _handConfidence : float.NaN,
                Pinching = valid && hand.IsPinching, Pending = valid && hand.IsPinchReleasePending,
                ReleaseCount = _pinch.Releases,
                ImageWristU = found ? _landmarks[0].x : float.NaN, ImageWristV = found ? _landmarks[0].y : float.NaN,
                ImageTipU = found ? _landmarks[8].x : float.NaN, ImageTipV = found ? _landmarks[8].y : float.NaN,
                RawWristX = valid ? hand.RawWristScreen.x * scale : float.NaN,
                RawWristY = valid ? hand.RawWristScreen.y * scale : float.NaN,
                RawTipX = valid ? hand.RawIndexTipScreen.x * scale : float.NaN,
                RawTipY = valid ? hand.RawIndexTipScreen.y * scale : float.NaN,
                FilteredTipX = valid ? hand.IndexTipScreen.x * scale : float.NaN,
                FilteredTipY = valid ? hand.IndexTipScreen.y * scale : float.NaN,
                PositionCutoff = _bridge != null ? _bridge.positionMinCutoff : float.NaN,
                PositionBeta = _bridge != null ? _bridge.positionBeta : float.NaN,
                OffsetCutoff = _bridge != null ? _bridge.fingertipOffsetCutoff : float.NaN,
                OffsetBeta = _bridge != null ? _bridge.fingertipOffsetBeta : float.NaN,
                ScreenWidth = Screen.width, ScreenHeight = Screen.height,
                CameraWidth = _width, CameraHeight = _height, Rotation = _rotation,
                VerticallyMirrored = _verticallyMirrored
            };
            _pendingTraceSample = sample;
            _hasPendingTraceSample = true;
        }

        private void FlushTrackingTraceAfterCursorUpdate()
        {
            _hasPendingTraceSample = false;
            if (_trackingTrace == null) return;
            try
            {
                var sample = _pendingTraceSample;
                sample.RenderMs = Time.realtimeSinceStartupAsDouble * 1000.0;
                sample.CursorVisible = _traceCursorRect != null && _traceCursorRect.gameObject.activeInHierarchy;
                Vector2 cursor = sample.CursorVisible
                    ? RectTransformUtility.WorldToScreenPoint(null, _traceCursorRect.position) * (1080f / Mathf.Max(1, Screen.height))
                    : new Vector2(float.NaN, float.NaN);
                sample.CursorX = cursor.x;
                sample.CursorY = cursor.y;
                _trackingTrace.Record(sample);
            }
            catch (Exception ex)
            {
                StopTrackingTrace();
                Debug.LogWarning("[MobileTrackingTrace] Dừng ghi: " + ex.Message);
            }
        }

        private void CreateDiagnosticPreviewBuffers()
        {
            if (!Debug.isDebugBuild) return;
            try
            {
                _diagnosticCapture = NewDiagnosticTexture("Tracking capture");
                _diagnosticPublished = NewDiagnosticTexture("Tracking published");
                _diagnosticCommands = new UnityEngine.Rendering.CommandBuffer { name = "Tracking diagnostic image" };
                _diagnosticPreviewEnabled = true;
            }
            catch (Exception ex)
            {
                ReleaseDiagnosticPreviewBuffers();
                Debug.LogWarning("[MobileHandTracker] Preview debug unavailable: " + ex.Message);
            }
        }

        private static RenderTexture NewDiagnosticTexture(string label)
        {
            var texture = new RenderTexture(320, 240, 0, RenderTextureFormat.ARGB32)
            {
                name = label, enableRandomWrite = true, filterMode = FilterMode.Bilinear,
            };
            if (!texture.Create())
            {
                Destroy(texture);
                throw new InvalidOperationException("Could not create diagnostic texture.");
            }
            return texture;
        }

        private void ReleaseDiagnosticPreviewBuffers()
        {
            _diagnosticPreviewEnabled = _diagnosticCaptureReady = _diagnosticFrameReady = false;
            _diagnosticCommands?.Dispose();
            _diagnosticCommands = null;
            if (_diagnosticCapture != null) { _diagnosticCapture.Release(); Destroy(_diagnosticCapture); }
            if (_diagnosticPublished != null) { _diagnosticPublished.Release(); Destroy(_diagnosticPublished); }
            _diagnosticCapture = _diagnosticPublished = null;
        }

        private void CaptureDiagnosticImage()
        {
            if (!_diagnosticPreviewEnabled || !DiagnosticPreviewRequested) return;
            try
            {
                if (_useGpuImages && _cameraTensor != null)
                {
                    // Copy the already captured tensor, not the live camera a frame later.
                    // Reuse this command buffer; no image download or extra inference.
                    _diagnosticCommands.Clear();
                    _diagnosticCommands.RenderToTexture(_cameraTensor, _diagnosticCapture, CameraTransform);
                    Graphics.ExecuteCommandBuffer(_diagnosticCommands);
                }
                else Graphics.Blit(_camera, _diagnosticCapture);
                _diagnosticCaptureReady = true;
            }
            catch (Exception ex)
            {
                // A diagnostic error must not trigger the inference CPU fallback.
                // Release resources later in OnDestroy, never destroy objects in Update.
                _diagnosticPreviewEnabled = false;
                Debug.LogWarning("[MobileHandTracker] Preview debug disabled: " + ex.Message);
            }
        }

        private void PublishDiagnosticImage(bool found)
        {
            if (!_diagnosticPreviewEnabled || !_diagnosticCaptureReady) return;
            try
            {
                // Two buffers prevent the next capture from overwriting the published image.
                var previous = _diagnosticPublished;
                _diagnosticPublished = _diagnosticCapture;
                _diagnosticCapture = previous;
                _diagnosticCaptureReady = false;
                _diagnosticFrameReady = true;
                _diagnosticUv = _preview.uvRect;
                _diagnosticRotation = _preview.rectTransform.localEulerAngles.z;
                _diagnosticImageSize = new Vector2(_width, _height);
                _diagnosticFound = found;
                if (found) Array.Copy(_landmarks, _diagnosticLandmarks, _landmarks.Length);
            }
            catch (Exception ex)
            {
                _diagnosticPreviewEnabled = false;
                Debug.LogWarning("[MobileHandTracker] Preview publishing disabled: " + ex.Message);
            }
        }

        internal bool TryGetDiagnosticPreview(out Texture texture, out Rect uv, out float rotation,
            out Vector2 imageSize, out bool found, out Vector2[] points)
        {
            texture = _diagnosticPublished;
            uv = _diagnosticUv;
            rotation = _diagnosticRotation;
            imageSize = _diagnosticImageSize;
            found = _diagnosticFound;
            points = _diagnosticLandmarks;
            return _diagnosticPreviewEnabled && _diagnosticFrameReady && DiagnosticPreviewRequested;
        }

        // Records a reason only; never changes which model results are accepted.
        private bool RejectedResult(string reason)
        {
            _resultFailure = reason;
            return false;
        }

        internal string GetDiagnosticText()
        {
            float elapsed = Mathf.Max(.1f, Time.realtimeSinceStartup - _metricsStartedAt);
            string lastLoss = _lastLossAt < 0f ? "none" :
                $"{_lastLossReason} score={_lastLossConfidence:F2} {Time.realtimeSinceStartup - _lastLossAt:F1}s ago";
            string lastRelease = _lastReleaseAt < 0f ? "none" :
                $"ratio={_lastReleaseRatio:F2} score={_lastReleaseConfidence:F2} {Time.realtimeSinceStartup - _lastReleaseAt:F1}s ago";
            string state = _handVisible ? "SEEN" : $"LOST {_resultFailure} ({_resultConfidence:F2})";
            return $"Camera {_cameraFrames / elapsed:F0} | Results {_trackingFrames / elapsed:F0} | {_device} | score {_handConfidence:F2}\n" +
                $"{state} | Pinch {_pinch.Pinching} | Pending {_pinch.Pending} | ratio {_pinch.Ratio:F2}\n" +
                $"Last loss: {lastLoss}\nLast release: {lastRelease}\nChạm bảng để bật/tắt ô camera debug";
        }

        private void LogPerformance(float now)
        {
            if (now - _lastDiagnostic < 5f) return;
            float seconds = Mathf.Max(.001f, now - _metricsStartedAt);
            Debug.Log($"[MobileHandTracker] backend={_device}, renderFps={_renderFrames / seconds:F1}, " +
                $"cameraFps={_cameraFrames / seconds:F1}, trackingFps={_trackingFrames / seconds:F1}, " +
                $"gpuImage={_useGpuImages}, " +
                $"captureMs={_captureTotalMs / Math.Max(1, _captureCount):F2}, " +
                $"sampleMs={_sampleTotalMs / Math.Max(1, _sampleCount):F2}, " +
                $"pipelineMs={_latencyTotalMs / Math.Max(1, _trackingFrames):F1}, hand={_handVisible}, " +
                $"pinchDropouts={_pinchDropouts}, recovered={_shortRecoveries}, idleWarmups={_idleWarmups}.");
            _metricsStartedAt = _lastDiagnostic = now;
            _renderFrames = _cameraFrames = _trackingFrames = _captureCount = _sampleCount = 0;
            _captureTotalMs = _sampleTotalMs = _latencyTotalMs = 0;
            _pinchDropouts = _shortRecoveries = _idleWarmups = 0;
        }

        private static float[,] LoadAnchors(string csv)
        {
            var anchors = new float[NumAnchors, 4];
            var lines = csv.Split('\n');
            for (int i = 0; i < NumAnchors; i++)
            {
                var values = lines[i].Split(',');
                for (int j = 0; j < 4; j++) anchors[i, j] = float.Parse(values[j], CultureInfo.InvariantCulture);
            }
            return anchors;
        }
    }
}
