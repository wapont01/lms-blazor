$AppUrl = "http://127.0.0.1:5000/"
$Workspace = "C:\Users\LENOVO\lms-blazor"
$LogPath = "C:\Users\LENOVO\lms-blazor\src\Lms.Web\App_Data\minnesota-process-watchdog.log"

while ($true) {
    $reachable = $false
    try {
        $response = Invoke-WebRequest -Uri $AppUrl -UseBasicParsing -TimeoutSec 5
        $reachable = $response.StatusCode -ge 200 -and $response.StatusCode -lt 500
    }
    catch {
        $reachable = $false
    }

    if (-not $reachable) {
        $ports = Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue |
            Where-Object { $_.LocalAddress -eq "127.0.0.1" -and $_.LocalPort -eq 5000 }
        if (-not $ports) {
            $timestamp = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
            Add-Content -Path $LogPath -Value "$timestamp LMS app unavailable; starting detached dotnet process."
            Start-Process -FilePath "dotnet" `
                -ArgumentList "run --no-build --launch-profile http" `
                -WorkingDirectory (Join-Path $Workspace "src\Lms.Web") `
                -WindowStyle Hidden
        }
    }

    Start-Sleep -Seconds 15
}
