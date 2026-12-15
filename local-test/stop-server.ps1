param(
    [int]$Port = 5178
)

$ErrorActionPreference = "SilentlyContinue"
$stopped = @()

# Stop any LocalOcrWeb process (direct exe or dotnet LocalOcrWeb.dll)
Get-CimInstance Win32_Process | Where-Object {
    $_.Name -eq "LocalOcrWeb.exe" -or ($_.Name -eq "dotnet.exe" -and $_.CommandLine -like "*LocalOcrWeb*")
} | ForEach-Object {
    Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue
    $stopped += $_.ProcessId
}

# Also free the configured port if another dotnet/LocalOcrWeb process still holds it
$listeners = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue
foreach ($l in $listeners) {
    $proc = Get-Process -Id $l.OwningProcess -ErrorAction SilentlyContinue
    if ($proc -and ($proc.ProcessName -in @("LocalOcrWeb", "dotnet"))) {
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        if ($stopped -notcontains $proc.Id) { $stopped += $proc.Id }
    }
}

# Wait briefly for port release
for ($i = 0; $i -lt 20; $i++) {
    $still = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue
    if (-not $still) { break }
    Start-Sleep -Milliseconds 150
}

if ($stopped.Count -gt 0) {
    Write-Host "Stopped LocalOcrWeb process(es): $($stopped -join ', ')"
} else {
    Write-Host "No running LocalOcrWeb server found on port $Port."
}
