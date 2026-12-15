param(
    [int]$Port = 5178,
    [switch]$Build,
    [switch]$Foreground
)

$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $scriptDir
$webProjDir = Join-Path $scriptDir "LocalOcrWeb"
$webProj = Join-Path $webProjDir "LocalOcrWeb.csproj"
$outDir = Join-Path $webProjDir "bin\Release\net10.0"
$exePath = Join-Path $outDir "LocalOcrWeb.exe"
$dllPath = Join-Path $outDir "LocalOcrWeb.dll"
$url = "http://127.0.0.1:$Port"

# Resolve dotnet CLI
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue | Select-Object -First 1).Source
if (-not $dotnet) {
    $fallback = Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"
    if (Test-Path $fallback) { $dotnet = $fallback }
}
if (-not $dotnet) {
    throw "Could not find dotnet.exe in PATH or $env:USERPROFILE\.dotnet\dotnet.exe"
}

# 1. Stop any previously running LocalOcrWeb server so port/DLLs are free
& (Join-Path $scriptDir "stop-server.ps1") -Port $Port

# 2. Rebuild Release if requested, missing, or source files are newer than LocalOcrWeb.dll
$needBuild = $Build -or (-not (Test-Path $dllPath)) -or (-not (Test-Path (Join-Path $outDir "wwwroot\index.html")))
if (-not $needBuild) {
    $dllTime = (Get-Item $dllPath).LastWriteTimeUtc
    $newer = Get-ChildItem -Path (Join-Path $repoRoot "src\LocalDocumentOcr"), $webProjDir -Recurse -File |
        Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' -and $_.LastWriteTimeUtc -gt $dllTime } |
        Select-Object -First 1
    if ($newer) { $needBuild = $true }
}

if ($needBuild) {
    Write-Host "Building LocalOcrWeb (Release)..."
    & $dotnet build $webProj -c Release --nologo -v minimal
    if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }
}

# 3. Launch server cleanly
if ($Foreground) {
    Write-Host "Starting LocalOcrWeb at $url (Ctrl+C to stop)..."
    if (Test-Path $exePath) {
        & $exePath --urls $url
    } else {
        & $dotnet $dllPath --urls $url
    }
    exit $LASTEXITCODE
}

$logOut = Join-Path $env:TEMP "localocrweb.out.log"
$logErr = Join-Path $env:TEMP "localocrweb.err.log"
$proc = Start-Process -FilePath $dotnet -ArgumentList $dllPath, "--urls", $url -WorkingDirectory $webProjDir -RedirectStandardOutput $logOut -RedirectStandardError $logErr -WindowStyle Hidden -PassThru

$ready = $false
for ($i = 0; $i -lt 60; $i++) {
    if ($proc.HasExited) { break }
    try {
        $resp = Invoke-WebRequest -Uri "$url/api/info" -UseBasicParsing -TimeoutSec 2
        if ($resp.StatusCode -eq 200) { $ready = $true; break }
    } catch { }
    Start-Sleep -Milliseconds 250
}

if (-not $ready) {
    $errText = if (Test-Path $logErr) { Get-Content $logErr -Raw } else { "" }
    throw "LocalOcrWeb failed to become ready at $url (PID $($proc.Id), exited=$($proc.HasExited)). $errText"
}

Write-Host "LocalOcrWeb running at $url (PID $($proc.Id))"
