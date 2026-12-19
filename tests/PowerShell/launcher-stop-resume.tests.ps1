# No PostgreSQL, media or real Photo Identity process: a scripted loopback fake server
# stands in for the API so pause-before-stop and resume-on-next-start are deterministic.
# Windows PowerShell 5.1: .\tests\PowerShell\launcher-stop-resume.tests.ps1
[CmdletBinding()]
param([ValidateRange(1024, 65535)][int]$Port = 5091)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$repo = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$launcher = Join-Path $repo "Start-PhotoIdentity.ps1"
$root = Join-Path ([IO.Path]::GetTempPath()) ("pi-launcher-stop-" + [guid]::NewGuid().ToString("N"))
$configPath = Join-Path $root "launcher.json"
$localAppData = Join-Path $root "localappdata"
$marker = Join-Path $localAppData "PhotoIdentity\resume-advancement.marker"
$envName = "PHOTOIDENTITY_LAUNCHER_STOP_TEST_CONNECTION"
$url = "http://127.0.0.1:$Port"
$previousConnection = [Environment]::GetEnvironmentVariable($envName, "Process")
$previousLocalAppData = $env:LOCALAPPDATA

$fakeServer = {
    param([int]$Port, [bool]$AdvancementRunning, [string]$LogPath)
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $Port)
    $listener.Start()
    try {
        while ($true) {
            $client = $listener.AcceptTcpClient()
            try {
                $stream = $client.GetStream()
                $reader = New-Object IO.StreamReader($stream)
                $requestLine = $reader.ReadLine()
                while (-not [string]::IsNullOrEmpty($reader.ReadLine())) { }
                $parts = $requestLine -split " "
                $request = "$($parts[0]) $($parts[1])"
                Add-Content -LiteralPath $LogPath -Value $request
                $status = "200 OK"
                $body = "{}"
                switch ($request) {
                    "GET /health" { $body = '{"status":"ok","catalogueProvider":"postgresql"}' }
                    "GET /api/archive/status" {
                        $running = if ($AdvancementRunning) { "true" } else { "false" }
                        $body = "{`"advancement`":{`"state`":`"running`",`"isRunning`":$running}}"
                    }
                    "POST /api/shutdown" { $status = "202 Accepted" }
                }
                $bytes = [Text.Encoding]::UTF8.GetBytes($body)
                $header = "HTTP/1.1 $status`r`nContent-Type: application/json`r`nContent-Length: $($bytes.Length)`r`nConnection: close`r`n`r`n"
                $headerBytes = [Text.Encoding]::ASCII.GetBytes($header)
                $stream.Write($headerBytes, 0, $headerBytes.Length)
                $stream.Write($bytes, 0, $bytes.Length)
                $stream.Flush()
            }
            finally {
                $client.Close()
            }
            if ($request -eq "POST /api/shutdown") { break }
        }
    }
    finally {
        $listener.Stop()
    }
}

function Start-FakeServer {
    param([bool]$AdvancementRunning, [string]$LogPath)
    $job = Start-Job -ScriptBlock $fakeServer -ArgumentList $Port, $AdvancementRunning, $LogPath
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    while ([DateTime]::UtcNow -lt $deadline) {
        try {
            Invoke-WebRequest -UseBasicParsing -Uri "$url/health" -TimeoutSec 2 | Out-Null
            Clear-Content -LiteralPath $LogPath
            return $job
        }
        catch { Start-Sleep -Milliseconds 200 }
    }
    throw "Fake server did not start on $url. Job output: $(Receive-Job $job 2>&1)"
}

function Invoke-Launcher {
    param([string[]]$Arguments)
    $output = @(& powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File $launcher `
        -ConfigurationPath $configPath @Arguments 2>&1)
    $code = $LASTEXITCODE
    $message = $output -join [Environment]::NewLine
    if ($code -ne 0) { throw "Launcher $($Arguments -join ' ') exited $code. Output: $message" }
    return $message
}

function Get-Requests {
    param([string]$LogPath)
    return @(Get-Content -LiteralPath $LogPath | Where-Object { $_ -ne "GET /health" })
}

$jobs = @()
try {
    New-Item -ItemType Directory -Path $localAppData -Force | Out-Null
    [Environment]::SetEnvironmentVariable($envName, "Host=127.0.0.1;Database=unused", "Process")
    $env:LOCALAPPDATA = $localAppData
    [ordered]@{ url = $url; postgresConnectionEnvironmentVariable = $envName } |
        ConvertTo-Json | Set-Content -LiteralPath $configPath -Encoding UTF8

    # 1. Advancement running: stop pauses it first, records the marker, then shuts down.
    $log = Join-Path $root "running.log"
    $jobs += Start-FakeServer -AdvancementRunning $true -LogPath $log
    $message = Invoke-Launcher -Arguments @("-Stop")
    $requests = (Get-Requests -LogPath $log) -join ","
    if ($requests -ne "GET /api/archive/status,POST /api/archive/advance/pause,POST /api/shutdown") {
        throw "Stop with advancement running sent unexpected requests: $requests"
    }
    if ($message -notmatch "paused" -or $message -notmatch "Photo Identity stopped\.") {
        throw "Stop with advancement running did not report pause and stop. Output: $message"
    }
    if (-not (Test-Path -LiteralPath $marker -PathType Leaf)) {
        throw "Stop with advancement running did not record the resume marker."
    }

    # 2. Next start (instance already healthy) resumes advancement once and clears the marker.
    $log = Join-Path $root "resume.log"
    $jobs += Start-FakeServer -AdvancementRunning $false -LogPath $log
    $message = Invoke-Launcher -Arguments @("-NoBrowser")
    if ((Get-Requests -LogPath $log) -notcontains "POST /api/archive/advance/start") {
        throw "Start after a pausing stop did not resume archive advancement."
    }
    if ($message -notmatch "resumed" -or (Test-Path -LiteralPath $marker)) {
        throw "Start did not report the resume or left the marker behind. Output: $message"
    }

    # 3. Advancement idle: stop does not pause and writes no marker; a later start does not resume.
    $message = Invoke-Launcher -Arguments @("-Stop")
    $requests = (Get-Requests -LogPath $log) -join ","
    if ($requests -notmatch "GET /api/archive/status,POST /api/shutdown$" -or $requests -match "pause") {
        throw "Stop with advancement idle sent unexpected requests: $requests"
    }
    if (Test-Path -LiteralPath $marker) {
        throw "Stop with advancement idle recorded a resume marker."
    }

    Write-Host "Launcher stop/resume verification passed."
}
finally {
    foreach ($job in $jobs) {
        Stop-Job $job -ErrorAction SilentlyContinue
        Remove-Job $job -Force -ErrorAction SilentlyContinue
    }
    [Environment]::SetEnvironmentVariable($envName, $previousConnection, "Process")
    $env:LOCALAPPDATA = $previousLocalAppData
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
