# Multi-site download-filename verification against the real app.
#
# For each URL the script:
#   1. derives the "pseudo name" a naive client would send (URL's last path segment)
#   2. independently derives the EXPECTED name via HTTP headers (Content-Disposition first,
#      else the last redirect target's basename)
#   3. POSTs /api/download to the running app WITH that pseudo filename (the bug-triggering
#      case: only a fix that drops URL-derived pseudo names can pass)
#   4. reports the app task name + the file that actually landed on disk, and PASS/FAIL vs expected
#
# Downloads are throttled (speedLimit) and removed right after the check.
#
# Safety (QA-M2):
#   - paths are resolved relative to this script/repo (no hard-coded D:\Project\... path);
#   - refuses to run while another KokonaDownloader instance is already running;
#   - backs up the real settings.json and always restores it (and stops the app it started)
#     in a finally block, even if the script is interrupted or a check throws.
param(
    [string[]]$Urls = @(
        "https://down.wsyhn.com/23_377276",
        "https://down.wsyhn.com/23_377277",
        "https://down.wsyhn.com/23_377275",
        "https://down.wsyhn.com/23_377274",
        "https://codeload.github.com/Hariteki/KokonaDownloader/zip/refs/heads/main",
        "https://api.github.com/repos/Hariteki/KokonaDownloader/zipball/main",
        "https://www.7-zip.org/a/7z2409-x64.exe"
    ),
    [int]$WaitSeconds = 12,
    [long]$SpeedLimit = 262144,
    [string]$ExePath = "",
    [string]$SettingsPath = "",
    [string]$DownloadDir = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot

if ([string]::IsNullOrWhiteSpace($ExePath)) {
    $candidates = @(
        (Join-Path $repoRoot "dist\KokonaDownloader\KokonaDownloader.exe"),
        (Join-Path $repoRoot "dist\KokonaSingleFile\KokonaDownloader.exe"),
        (Join-Path $repoRoot "src\KokonaDownloader.App\bin\Release\net8.0-windows10.0.19041.0\win-x64\KokonaDownloader.exe")
    )
    $ExePath = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if ([string]::IsNullOrWhiteSpace($ExePath) -or -not (Test-Path $ExePath)) {
    Write-Host "FAIL: app executable not found. Run build.ps1 first or pass -ExePath."
    exit 1
}
if ([string]::IsNullOrWhiteSpace($SettingsPath)) {
    $SettingsPath = Join-Path $env:APPDATA "KokonaDownloader\settings.json"
}
if (-not (Test-Path $SettingsPath)) {
    Write-Host "FAIL: settings file not found: $SettingsPath"
    exit 1
}
if ([string]::IsNullOrWhiteSpace($DownloadDir)) {
    $DownloadDir = Join-Path $env:TEMP "kokona_nametest"
}
$exe = $ExePath
$settings = $SettingsPath
$dlDir = $DownloadDir
$ua = "Transmission/2.92"

# 不杀掉用户正在运行的实例：脚本会临时改真实设置文件，必须在应用关闭时运行
if (Get-Process KokonaDownloader -ErrorAction SilentlyContinue) {
    Write-Host "FAIL: KokonaDownloader is already running. Close it before running this script."
    exit 1
}

function Get-PseudoName([string]$url) {
    $p = $url
    $qi = $p.IndexOf('?'); if ($qi -ge 0) { $p = $p.Substring(0, $qi) }
    $p = $p.TrimEnd('/')
    $slash = $p.LastIndexOf('/')
    $name = if ($slash -ge 0) { $p.Substring($slash + 1) } else { $p }
    if ([string]::IsNullOrWhiteSpace($name)) { return "download" }
    return [Uri]::UnescapeDataString($name)
}

function Get-ExpectedName([string]$url) {
    $headers = & curl.exe -sS -I -L -A $ua --max-redirs 5 --max-time 30 $url 2>&1
    $cd = $null; $lastLoc = $null
    foreach ($line in $headers) {
        $s = $line.ToString().Trim()
        if ($s -match '^(?i)location:\s*(.+)$') { $lastLoc = $Matches[1].Trim() }
        if ($s -match '^(?i)content-disposition:.*filename\*?=(?:UTF-8'''')?"?([^";]+)"?') { $cd = $Matches[1].Trim() }
    }
    if ($cd) { return @{ Name = [Uri]::UnescapeDataString($cd); Source = "Content-Disposition" } }
    if ($lastLoc) {
        $clean = ($lastLoc -split '\?')[0].TrimEnd('/')
        $slash = $clean.LastIndexOf('/')
        if ($slash -ge 0) { return @{ Name = [Uri]::UnescapeDataString($clean.Substring($slash + 1)); Source = "redirect target" } }
    }
    return @{ Name = (Get-PseudoName $url); Source = "url segment" }
}

$script:appProc = $null

function Invoke-Main {
    # --- app sandbox download dir ---
    if (Test-Path $dlDir) { Remove-Item $dlDir -Recurse -Force -ErrorAction SilentlyContinue }
    New-Item -ItemType Directory -Path $dlDir -Out-Null
    $s = Get-Content $settings -Raw | ConvertFrom-Json
    $secret = $s.ApiSecret; $port = $s.ApiPort
    $json = [System.IO.File]::ReadAllText($settings)
    $json = [regex]::Replace($json, '"DefaultDownloadDir":\s*"[^"]*"', ('"DefaultDownloadDir": "{0}"' -f ($dlDir -replace '\\', '\\')))
    [System.IO.File]::WriteAllText($settings, $json)

    $script:appProc = Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) -PassThru
    Start-Sleep -Seconds 9
    if ($script:appProc.HasExited) {
        Write-Host "FAIL: app exited"
        return $false
    }
    $base = "http://127.0.0.1:$port"
    $headers = @{ 'X-Kokona-Secret' = $secret }

    $pass = 0; $fail = 0
    foreach ($url in $Urls) {
        $pseudo = Get-PseudoName $url
        $exp = Get-ExpectedName $url
        Write-Host ""
        Write-Host ("=== {0}" -f $url)
        Write-Host ("    pseudo(sent)='{0}'  expected='{1}' [{2}]" -f $pseudo, $exp.Name, $exp.Source)

        try {
            $body = @{ urls = @($url); filename = $pseudo; speedLimit = $SpeedLimit } | ConvertTo-Json -Compress
            $r = Invoke-RestMethod -Uri "$base/api/download" -Method Post -Headers $headers -Body $body -ContentType 'application/json' -TimeoutSec 30
            $gid = $r.gid
        } catch {
            Write-Host ("    FAIL: POST failed: " + $_.Exception.Message); $fail++; continue
        }

        Start-Sleep -Seconds $WaitSeconds

        $taskName = ""
        try {
            $tasks = Invoke-RestMethod -Uri "$base/api/tasks" -Headers $headers -TimeoutSec 30
            $t = $tasks | Where-Object { $_.gid -eq $gid }
            if ($t) { $taskName = $t.name }
        } catch { }

        $files = @(Get-ChildItem $dlDir -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -notlike '*.aria2' } | Select-Object -ExpandProperty Name)
        Write-Host ("    app task name='{0}'  on disk: {1}" -f $taskName, ($(if ($files.Count) { $files -join ', ' } else { '<none>' })))

        if ($files -contains $exp.Name) {
            Write-Host ("    PASS: landed '{0}' as expected" -f $exp.Name); $pass++
        } elseif ($files -contains $pseudo -and $exp.Name -ne $pseudo) {
            Write-Host ("    FAIL: landed pseudo name '{0}' instead of '{1}'" -f $pseudo, $exp.Name); $fail++
        } elseif ($files.Count -eq 0) {
            Write-Host ("    WARN: no file landed (server blocked / still connecting)"); $fail++
        } else {
            Write-Host ("    UNKNOWN: expected '{0}', got: {1}" -f $exp.Name, ($files -join ', ')); $fail++
        }

        try { Invoke-RestMethod -Uri "$base/api/tasks/$gid/remove" -Method Post -Headers $headers -TimeoutSec 30 | Out-Null } catch { }
        Start-Sleep -Milliseconds 700
        Get-ChildItem $dlDir -File -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    }

    Write-Host ""
    Write-Host ("RESULT: pass={0} fail={1}" -f $pass, $fail)
    return ($fail -eq 0)
}

$settingsExisted = Test-Path $settings
$backupFile = Join-Path $env:TEMP ("kokona_settings_backup_" + [guid]::NewGuid().ToString("N"))
Copy-Item $settings $backupFile -Force
$ok = $false
try {
    $ok = Invoke-Main
} catch {
    Write-Host ("FAIL: " + $_.Exception.Message)
    $ok = $false
} finally {
    if ($script:appProc -and -not $script:appProc.HasExited) {
        Stop-Process -Id $script:appProc.Id -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 800
    }
    try {
        if ($settingsExisted -and (Test-Path $backupFile)) {
            Copy-Item $backupFile $settings -Force
            Write-Host ("settings restored from backup: {0}" -f $settings)
        } elseif (-not $settingsExisted) {
            Remove-Item $settings -Force -ErrorAction SilentlyContinue
        }
    } catch {
        Write-Host ("WARN: failed to restore settings from {0}: {1}" -f $backupFile, $_.Exception.Message)
    }
    Remove-Item $backupFile -Force -ErrorAction SilentlyContinue
    if (Test-Path $dlDir) { Remove-Item $dlDir -Recurse -Force -ErrorAction SilentlyContinue }
}

if (-not $ok) { exit 1 }
