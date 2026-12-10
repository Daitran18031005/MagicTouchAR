using System;

namespace MagicTouch.Mobile
{
    internal enum CameraStartupResult { Waiting, Ready, Retry, Failed }

    // Camera startup only: a fresh image is required; opening attempts have a finite budget.
    internal sealed class MobileCameraStartup
    {
        private readonly double _timeoutSeconds;
        private readonly int _maximumAttempts;
        private double _startedAt;
        public int Attempts { get; private set; }

        public MobileCameraStartup(double timeoutSeconds = 5, int maximumAttempts = 2)
        {
            if (double.IsNaN(timeoutSeconds) || double.IsInfinity(timeoutSeconds) || timeoutSeconds <= 0 || maximumAttempts < 1)
                throw new ArgumentOutOfRangeException();
            _timeoutSeconds = timeoutSeconds;
            _maximumAttempts = maximumAttempts;
        }

        public void Reset() { Attempts = 0; _startedAt = 0; }

        public bool TryBegin(double now)
        {
            if (Attempts >= _maximumAttempts) return false;
            Attempts++;
            _startedAt = now;
            return true;
        }

        public CameraStartupResult Poll(double now, bool hasFreshImage)
        {
            if (Attempts == 0) return CameraStartupResult.Waiting;
            if (hasFreshImage) return CameraStartupResult.Ready;
            if (now - _startedAt < _timeoutSeconds) return CameraStartupResult.Waiting;
            return Attempts < _maximumAttempts ? CameraStartupResult.Retry : CameraStartupResult.Failed;
        }
    }
}
