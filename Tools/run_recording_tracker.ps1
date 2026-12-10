param([switch]$Check)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$config = @{}
$envPath = Join-Path $projectRoot '.env'
if (Test-Path -LiteralPath $envPath) {
    foreach ($line in [IO.File]::ReadAllLines($envPath)) {
        $line = $line.Trim()
        if (!$line -or $line.StartsWith('#')) { continue }
        $eq = $line.IndexOf('=')
        if ($eq -le 0) { continue }
        $value = $line.Substring($eq + 1).Trim()
        if ($value.Length -ge 2 -and (($value.StartsWith('"') -and $value.EndsWith('"')) -or
            ($value.StartsWith("'") -and $value.EndsWith("'")))) {
            $value = $value.Substring(1, $value.Length - 2)
        }
        $config[$line.Substring(0, $eq).Trim()] = $value
    }
}

if ($config['TRACKER_EXTERNAL'] -ne '1') {
    throw 'Set TRACKER_EXTERNAL=1 in the project .env, then start a new Unity Play session.'
}
$pythonPath = $config['PYTHON_EXE']
if (!$pythonPath) { $pythonPath = '.venv\Scripts\python.exe' }
if (![IO.Path]::IsPathRooted($pythonPath)) { $pythonPath = Join-Path $projectRoot $pythonPath }
if ([IO.Path]::GetFileName($pythonPath) -ieq 'pythonw.exe') {
    $consolePython = Join-Path (Split-Path -Parent $pythonPath) 'python.exe'
    if (Test-Path -LiteralPath $consolePython) { $pythonPath = $consolePython }
}
if (!(Test-Path -LiteralPath $pythonPath -PathType Leaf)) {
    throw 'Project Python not found. Run Tools\setup_python_env.bat or set PYTHON_EXE in .env.'
}

$camera = 0; $landmarksPort = 9050; $videoPort = 9051
if ($config['CAMERA_INDEX']) { $camera = [int]$config['CAMERA_INDEX'] }
if ($config['LANDMARK_UDP_PORT']) { $landmarksPort = [int]$config['LANDMARK_UDP_PORT'] }
if ($config['VIDEO_UDP_PORT']) { $videoPort = [int]$config['VIDEO_UDP_PORT'] }
if ($camera -lt 0 -or $landmarksPort -lt 1 -or $landmarksPort -gt 65535 -or
    $videoPort -lt 1 -or $videoPort -gt 65535 -or $landmarksPort -eq $videoPort) {
    throw 'Invalid camera index or UDP ports in .env (use two different ports from 1 to 65535).'
}

& $pythonPath -c "import sys; assert sys.version_info[:2] == (3,11), 'Python 3.11 required'; import cv2, mediapipe, numpy; print('OK: cv2', cv2.__version__, '| mediapipe', mediapipe.__version__, '| numpy', numpy.__version__)"
if ($LASTEXITCODE -ne 0) { throw 'Project Python check failed. Run Tools\setup_python_env.bat.' }
Write-Host "External tracker: camera $camera | landmarks $landmarksPort | video $videoPort"
if ($Check) { return }

# No session-id: the external mode in Unity accepts this manual stream between Play sessions.
Push-Location $projectRoot
try {
    & $pythonPath -u (Join-Path $PSScriptRoot 'mediapipe_streamer.py') --preview --stream-video --camera $camera --port $landmarksPort --video-port $videoPort
    if ($LASTEXITCODE -ne 0) { throw "Tracker stopped with exit code $LASTEXITCODE." }
}
finally { Pop-Location }
