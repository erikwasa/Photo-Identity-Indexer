[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [ValidateRange(1024, 65535)]
    [int]$Port = 5082,
    [switch]$SkipPublish
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\.."))
$artifactRoot = Join-Path $repositoryRoot ".artifacts\launcher-verification"
$publishPath = Join-Path $artifactRoot "app"
$configurationPath = Join-Path $artifactRoot "launcher.json"
$invalidConfigurationPath = Join-Path $artifactRoot "launcher-invalid-geonames-timing.json"
$invalidPrimaryUrlConfigurationPath = Join-Path $artifactRoot "launcher-invalid-primary-url.json"
$invalidMobileHttpConfigurationPath = Join-Path $artifactRoot "launcher-invalid-mobile-http.json"
$invalidMobileWildcardConfigurationPath = Join-Path $artifactRoot "launcher-invalid-mobile-wildcard.json"
$invalidMobileCertificateConfigurationPath = Join-Path $artifactRoot "launcher-invalid-mobile-certificate.json"
$legacyProviderConfigurationPath = Join-Path $artifactRoot "launcher-legacy-provider.json"
$missingPostgresEnvironmentConfigurationPath = Join-Path $artifactRoot "launcher-missing-postgres-env.json"
$directPostgresSecretConfigurationPath = Join-Path $artifactRoot "launcher-direct-postgres-secret.json"
$validPostgresValidationConfigurationPath = Join-Path $artifactRoot "launcher-valid-postgres-reference.json"
$invalidVideoBooleanPath = Join-Path $artifactRoot "launcher-invalid-video-boolean.json"
$missingVideoRootPath = Join-Path $artifactRoot "launcher-missing-video-root.json"
$invalidVideoRootPath = Join-Path $artifactRoot "launcher-invalid-video-root.json"
$validVideoSettingsPath = Join-Path $artifactRoot "launcher-valid-video-opt-in.json"
$launcherPath = Join-Path $repositoryRoot "Start-PhotoIdentity.ps1"
$analysisPath = Join-Path $artifactRoot "analysis"
$reviewProxyPath = Join-Path $artifactRoot "review-proxies"
$url = "http://127.0.0.1:$Port"
$postgresEnvironmentName = "PHOTOIDENTITY_LAUNCHER_VERIFICATION_POSTGRES_CONNECTION"
$postgresSentinelConnection = "Host=127.0.0.1;Port=65432;Database=launcher_validation_only;Username=test;Password=launcher-secret-sentinel"

function Get-LauncherServerProcesses {
    $processes = @(Get-CimInstance Win32_Process | Where-Object {
        ($_.Name -ieq "dotnet.exe" -or $_.Name -ieq "PhotoIdentity.Api.exe") -and
        -not [string]::IsNullOrWhiteSpace($_.CommandLine) -and
        $_.CommandLine -like "*PhotoIdentity.Api*" -and
        $_.CommandLine -like "*$Port*"
    })

    return $processes
}

function Invoke-Launcher {
    & powershell.exe `
        -NoLogo `
        -NoProfile `
        -ExecutionPolicy Bypass `
        -File $launcherPath `
        -ConfigurationPath $configurationPath `
        -NoBrowser `
        -StartupTimeoutSeconds 30

    if ($LASTEXITCODE -ne 0) {
        throw "Launcher exited with code $LASTEXITCODE."
    }
}

function Invoke-LauncherStop {
    $output = @(& powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File $launcherPath -ConfigurationPath $configurationPath -Stop 2>&1)
    $exitCode = $LASTEXITCODE
    $message = $output -join [Environment]::NewLine
    Write-Host $message
    if ($exitCode -ne 0) {
        throw "Launcher -Stop exited with code $exitCode. Output: $message"
    }

    return $message
}

function Invoke-LauncherExpectFailure {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$ExpectedPattern,
        [Parameter(Mandatory = $true)][string]$Description
    )

    $output = @(& powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File $launcherPath -ConfigurationPath $Path -NoBrowser -StartupTimeoutSeconds 5 2>&1)
    $exitCode = $LASTEXITCODE
    $message = $output -join [Environment]::NewLine

    if ($exitCode -eq 0) {
        throw "Launcher accepted invalid configuration: $Description."
    }
    if ($message -notmatch $ExpectedPattern) {
        throw "Launcher rejected '$Description' without the expected message '$ExpectedPattern'. Output: $message"
    }
    if (@(Get-LauncherServerProcesses).Count -ne 0) {
        throw "Invalid launcher configuration '$Description' started a server before being rejected."
    }
}

function Assert-PostgresLauncherConfiguration {
    $legacyProvider = [ordered]@{
        publishPath = $publishPath
        url = $url
        postgresConnectionEnvironmentVariable = $postgresEnvironmentName
        settings = [ordered]@{
            PhotoIdentity__CatalogueProvider = "sqlite"
        }
    }
    $legacyProvider | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $legacyProviderConfigurationPath -Encoding UTF8
    Invoke-LauncherExpectFailure -Path $legacyProviderConfigurationPath -ExpectedPattern "Unsupported launcher setting.*CatalogueProvider" -Description "removed catalogue-provider switch"

    $missingEnvironmentName = "PHOTOIDENTITY_LAUNCHER_MISSING_$([Guid]::NewGuid().ToString('N'))"
    [Environment]::SetEnvironmentVariable($missingEnvironmentName, $null, "Process")
    $missingPostgresEnvironment = [ordered]@{
        publishPath = $publishPath
        url = $url
        postgresConnectionEnvironmentVariable = $missingEnvironmentName
        settings = [ordered]@{}
    }
    $missingPostgresEnvironment | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $missingPostgresEnvironmentConfigurationPath -Encoding UTF8
    Invoke-LauncherExpectFailure -Path $missingPostgresEnvironmentConfigurationPath -ExpectedPattern "empty or missing" -Description "missing PostgreSQL launcher secret"

    $directSecret = [ordered]@{
        publishPath = $publishPath
        url = $url
        settings = [ordered]@{
            PhotoIdentity__Postgres__ConnectionString = $postgresSentinelConnection
        }
    }
    $directSecret | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $directPostgresSecretConfigurationPath -Encoding UTF8
    Invoke-LauncherExpectFailure -Path $directPostgresSecretConfigurationPath -ExpectedPattern "Unsupported launcher setting.*Postgres__ConnectionString" -Description "PostgreSQL connection string stored directly in launcher settings"

    $previous = [Environment]::GetEnvironmentVariable($postgresEnvironmentName, "Process")
    try {
        [Environment]::SetEnvironmentVariable($postgresEnvironmentName, $postgresSentinelConnection, "Process")
        $validReference = [ordered]@{
            publishPath = $publishPath
            url = $url
            postgresConnectionEnvironmentVariable = $postgresEnvironmentName
            settings = [ordered]@{}
        }
        $validReference | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $validPostgresValidationConfigurationPath -Encoding UTF8

        $validationOutput = @(& powershell.exe `
            -NoLogo `
            -NoProfile `
            -ExecutionPolicy Bypass `
            -File $launcherPath `
            -ConfigurationPath $validPostgresValidationConfigurationPath `
            -ValidateConfigurationOnly 2>&1)
        $validationExitCode = $LASTEXITCODE
        $validationMessage = $validationOutput -join [Environment]::NewLine
        if ($validationExitCode -ne 0) {
            throw "Launcher rejected a valid PostgreSQL environment-reference configuration. Output: $validationMessage"
        }
        if ($validationMessage -notmatch "catalogueProvider: postgresql") {
            throw "PostgreSQL launcher validation did not report the selected provider. Output: $validationMessage"
        }
        if ($validationMessage -notmatch [regex]::Escape($postgresEnvironmentName)) {
            throw "PostgreSQL launcher validation did not report the configured environment-variable name. Output: $validationMessage"
        }
        if ($validationMessage -match [regex]::Escape($postgresSentinelConnection) -or
            $validationMessage -match "launcher-secret-sentinel") {
            throw "PostgreSQL launcher validation leaked the connection string or password."
        }
        if (@(Get-LauncherServerProcesses).Count -ne 0) {
            throw "ValidateConfigurationOnly unexpectedly started Photo Identity."
        }

        # Keep the opt-in feature OFF by default. Reject invalid values,
        # missing derivative roots and unsafe relative roots before process start.
        $invalidVideoBoolean = [ordered]@{
            publishPath = $publishPath
            url = $url
            postgresConnectionEnvironmentVariable = $postgresEnvironmentName
            settings = [ordered]@{ PhotoIdentity__VideoLibraryEnabled = "sometimes" }
        }
        $invalidVideoBoolean | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $invalidVideoBooleanPath -Encoding UTF8
        Invoke-LauncherExpectFailure -Path $invalidVideoBooleanPath -ExpectedPattern "VideoLibraryEnabled must be true or false" -Description "invalid video feature flag"

        $missingVideoRoot = [ordered]@{
            publishPath = $publishPath
            url = $url
            postgresConnectionEnvironmentVariable = $postgresEnvironmentName
            settings = [ordered]@{ PhotoIdentity__VideoLibraryEnabled = "true" }
        }
        $missingVideoRoot | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $missingVideoRootPath -Encoding UTF8
        Invoke-LauncherExpectFailure -Path $missingVideoRootPath -ExpectedPattern "requires an explicit PhotoIdentity__VideoPosterRoot" -Description "video enabled without derivative root"

        $invalidVideoRoot = [ordered]@{
            publishPath = $publishPath
            url = $url
            postgresConnectionEnvironmentVariable = $postgresEnvironmentName
            settings = [ordered]@{
                PhotoIdentity__VideoLibraryEnabled = "true"
                PhotoIdentity__VideoPosterRoot = "relative\\video-derivatives"
            }
        }
        $invalidVideoRoot | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $invalidVideoRootPath -Encoding UTF8
        Invoke-LauncherExpectFailure -Path $invalidVideoRootPath -ExpectedPattern "existing absolute local directory" -Description "relative video derivative root"

        $videoRoot = Join-Path $artifactRoot "video-derivatives"
        New-Item -ItemType Directory -Path $videoRoot -Force | Out-Null
        $validVideoSettings = [ordered]@{
            publishPath = $publishPath
            url = $url
            postgresConnectionEnvironmentVariable = $postgresEnvironmentName
            settings = [ordered]@{
                PhotoIdentity__VideoLibraryEnabled = "true"
                PhotoIdentity__VideoPosterRoot = $videoRoot
            }
        }
        $validVideoSettings | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $validVideoSettingsPath -Encoding UTF8
        $videoOutput = @(& powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File $launcherPath -ConfigurationPath $validVideoSettingsPath -ValidateConfigurationOnly 2>&1)
        if ($LASTEXITCODE -ne 0) {
            throw "Launcher rejected a valid explicit video-library opt-in. Output: $($videoOutput -join [Environment]::NewLine)"
        }
        if (@(Get-LauncherServerProcesses).Count -ne 0) {
            throw "Video settings validation started a server."
        }

        # Packaged video processing must be configurable without editing the
        # replaceable app payload. Synthetic binaries here are never executed.
        $syntheticToolRoot = Join-Path $artifactRoot "launcher-video-tools"
        New-Item -ItemType Directory -Path $syntheticToolRoot -Force | Out-Null
        $syntheticFfmpeg = Join-Path $syntheticToolRoot "ffmpeg.exe"
        $syntheticFfprobe = Join-Path $syntheticToolRoot "ffprobe.exe"
        [IO.File]::WriteAllBytes($syntheticFfmpeg, [byte[]](1, 2, 3))
        [IO.File]::WriteAllBytes($syntheticFfprobe, [byte[]](4, 5, 6))
        $syntheticFfmpegHash = (Get-FileHash -LiteralPath $syntheticFfmpeg -Algorithm SHA256).Hash.ToLowerInvariant()
        $syntheticFfprobeHash = (Get-FileHash -LiteralPath $syntheticFfprobe -Algorithm SHA256).Hash.ToLowerInvariant()

        $validVideoToolSettings = [ordered]@{
            publishPath = $publishPath
            url = $url
            postgresConnectionEnvironmentVariable = $postgresEnvironmentName
            settings = [ordered]@{
                PhotoIdentity__VideoProcessing__FfmpegPath = $syntheticFfmpeg
                PhotoIdentity__VideoProcessing__FfmpegSha256 = $syntheticFfmpegHash
                PhotoIdentity__VideoProcessing__FfprobePath = $syntheticFfprobe
                PhotoIdentity__VideoProcessing__FfprobeSha256 = $syntheticFfprobeHash
            }
        }
        $validVideoToolPath = Join-Path $artifactRoot "launcher-valid-video-tools.json"
        $validVideoToolSettings | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $validVideoToolPath -Encoding UTF8
        $toolOutput = @(& powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File $launcherPath -ConfigurationPath $validVideoToolPath -ValidateConfigurationOnly 2>&1)
        if ($LASTEXITCODE -ne 0) {
            throw "Launcher rejected complete validated video tool settings. Output: $($toolOutput -join [Environment]::NewLine)"
        }
        if (@(Get-LauncherServerProcesses).Count -ne 0) {
            throw "Video tool settings validation started a server."
        }

        $partialTools = [ordered]@{
            publishPath = $publishPath
            url = $url
            postgresConnectionEnvironmentVariable = $postgresEnvironmentName
            settings = [ordered]@{
                PhotoIdentity__VideoProcessing__FfmpegPath = $syntheticFfmpeg
            }
        }
        $partialToolsPath = Join-Path $artifactRoot "launcher-incomplete-video-tools.json"
        $partialTools | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $partialToolsPath -Encoding UTF8
        Invoke-LauncherExpectFailure -Path $partialToolsPath -ExpectedPattern "requires all four FFmpeg/FFprobe" -Description "incomplete video tool configuration"

        $invalidHash = [ordered]@{
            publishPath = $publishPath
            url = $url
            postgresConnectionEnvironmentVariable = $postgresEnvironmentName
            settings = [ordered]@{
                PhotoIdentity__VideoProcessing__FfmpegPath = $syntheticFfmpeg
                PhotoIdentity__VideoProcessing__FfmpegSha256 = "not-a-sha256"
                PhotoIdentity__VideoProcessing__FfprobePath = $syntheticFfprobe
                PhotoIdentity__VideoProcessing__FfprobeSha256 = $syntheticFfprobeHash
            }
        }
        $invalidHashPath = Join-Path $artifactRoot "launcher-invalid-video-digest.json"
        $invalidHash | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $invalidHashPath -Encoding UTF8
        Invoke-LauncherExpectFailure -Path $invalidHashPath -ExpectedPattern "lowercase SHA-256 digest" -Description "invalid executable digest"
    }
    finally {
        [Environment]::SetEnvironmentVariable($postgresEnvironmentName, $previous, "Process")
    }
}

function Assert-RejectsUnsafeMobileAccess {
    $primaryRemote = [ordered]@{
        publishPath = $publishPath
        url = "http://0.0.0.0:$Port"
        postgresConnectionEnvironmentVariable = $postgresEnvironmentName
    }
    $primaryRemote | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $invalidPrimaryUrlConfigurationPath -Encoding UTF8
    Invoke-LauncherExpectFailure -Path $invalidPrimaryUrlConfigurationPath -ExpectedPattern "absolute loopback HTTP URL" -Description "remote primary launcher URL"

    $mobileHttp = [ordered]@{
        publishPath = $publishPath
        url = $url
        postgresConnectionEnvironmentVariable = $postgresEnvironmentName
        mobileAccess = [ordered]@{
            enabled = $true
            listenUrl = "http://192.0.2.10:5443"
            certificatePath = "missing.pfx"
        }
    }
    $mobileHttp | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $invalidMobileHttpConfigurationPath -Encoding UTF8
    Invoke-LauncherExpectFailure -Path $invalidMobileHttpConfigurationPath -ExpectedPattern "absolute HTTPS URL" -Description "insecure mobile HTTP listener"

    $mobileWildcard = [ordered]@{
        publishPath = $publishPath
        url = $url
        postgresConnectionEnvironmentVariable = $postgresEnvironmentName
        mobileAccess = [ordered]@{
            enabled = $true
            listenUrl = "https://0.0.0.0:5443"
            certificatePath = "missing.pfx"
        }
    }
    $mobileWildcard | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $invalidMobileWildcardConfigurationPath -Encoding UTF8
    Invoke-LauncherExpectFailure -Path $invalidMobileWildcardConfigurationPath -ExpectedPattern "specific non-loopback IP address" -Description "wildcard mobile HTTPS listener"

    $mobileMissingCertificate = [ordered]@{
        publishPath = $publishPath
        url = $url
        postgresConnectionEnvironmentVariable = $postgresEnvironmentName
        mobileAccess = [ordered]@{
            enabled = $true
            listenUrl = "https://192.0.2.10:5443"
            phoneUrl = "https://photoidentity.invalid:5443"
            certificatePath = "missing-mobile.pfx"
        }
    }
    $mobileMissingCertificate | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $invalidMobileCertificateConfigurationPath -Encoding UTF8
    Invoke-LauncherExpectFailure -Path $invalidMobileCertificateConfigurationPath -ExpectedPattern "certificatePath does not exist" -Description "missing mobile TLS certificate"
}

function Assert-RejectsInvalidGeoNamesTiming {
    $invalidConfiguration = [ordered]@{
        publishPath = $publishPath
        url = $url
        postgresConnectionEnvironmentVariable = $postgresEnvironmentName
        settings = [ordered]@{
            PhotoIdentity__GeoNames__AutomaticMinimumRequestIntervalMilliseconds = "-1"
        }
    }
    $invalidConfiguration | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $invalidConfigurationPath -Encoding UTF8

    $output = @(& powershell.exe `
        -NoLogo `
        -NoProfile `
        -ExecutionPolicy Bypass `
        -File $launcherPath `
        -ConfigurationPath $invalidConfigurationPath `
        -NoBrowser `
        -StartupTimeoutSeconds 5 2>&1)
    $exitCode = $LASTEXITCODE
    $message = $output -join [Environment]::NewLine

    if ($exitCode -eq 0) {
        throw "Launcher accepted a negative GeoNames automatic request interval."
    }
    if ($message -notmatch "between 0 and 600000 milliseconds") {
        throw "Launcher rejected the invalid GeoNames interval without the expected range message. Output: $message"
    }
    if (@(Get-LauncherServerProcesses).Count -ne 0) {
        throw "Invalid GeoNames launcher configuration started a server before being rejected."
    }
}

if (-not (Test-Path -LiteralPath $launcherPath -PathType Leaf)) {
    throw "Launcher script was not found: $launcherPath"
}

if (-not $SkipPublish) {
    Remove-Item -LiteralPath $artifactRoot -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Path $publishPath -Force | Out-Null

    & dotnet publish `
        (Join-Path $repositoryRoot "src\PhotoIdentity.Api\PhotoIdentity.Api.csproj") `
        --configuration $Configuration `
        --no-build `
        --no-restore `
        --output $publishPath

    if ($LASTEXITCODE -ne 0) {
        throw "Launcher verification publish failed with code $LASTEXITCODE."
    }
}
elseif (-not (Test-Path -LiteralPath $publishPath -PathType Container)) {
    throw "-SkipPublish requires existing output at $publishPath."
}

New-Item -ItemType Directory -Path $artifactRoot -Force | Out-Null

$launcherConfiguration = [ordered]@{
    publishPath = $publishPath
    url = $url
    postgresConnectionEnvironmentVariable = $postgresEnvironmentName
    settings = [ordered]@{
        PhotoIdentity__ArchiveAnalysisOutputRoot = $analysisPath
        PhotoIdentity__ReviewProxyRoot = $reviewProxyPath
        PhotoIdentity__GeoNames__Username = "launcher-verification"
        PhotoIdentity__GeoNames__BaseUrl = "https://secure.geonames.org/"
        PhotoIdentity__GeoNames__Language = "en"
        PhotoIdentity__GeoNames__AutomaticEnrichmentEnabled = "false"
        PhotoIdentity__GeoNames__AutomaticMinimumRequestIntervalMilliseconds = "5000"
        PhotoIdentity__GeoNames__AutomaticIdlePollIntervalMilliseconds = "7000"
        PhotoIdentity__RepositoryRoot = $repositoryRoot
    }
}
$launcherConfiguration | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $configurationPath -Encoding UTF8

$startedProcessIds = @()
try {
    $preexisting = @(Get-LauncherServerProcesses)
    if ($preexisting.Count -ne 0) {
        throw "Port-specific Photo Identity process already exists before launcher verification: $($preexisting.ProcessId -join ', ')."
    }

    # Enforce the new inference/bridge allowlist and approved-model resolver
    # with synthetic data before starting the real test host.
    $inferenceVerification = Join-Path $repositoryRoot "tests\PowerShell\inference-launcher.tests.ps1"
    & powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File $inferenceVerification
    if ($LASTEXITCODE -ne 0) {
        throw "Synthetic inference launcher verification failed."
    }

    Assert-RejectsInvalidGeoNamesTiming
    Assert-RejectsUnsafeMobileAccess
    Assert-PostgresLauncherConfiguration
    Invoke-Launcher

    $firstProcesses = @(Get-LauncherServerProcesses)
    if ($firstProcesses.Count -ne 1) {
        throw "Expected exactly one Photo Identity process after first launch; found $($firstProcesses.Count)."
    }

    $firstProcessId = [int]$firstProcesses[0].ProcessId
    $startedProcessIds = @($firstProcessId)

    $health = Invoke-WebRequest -UseBasicParsing -Uri "$url/health" -TimeoutSec 3
    $payload = $health.Content | ConvertFrom-Json
    if ($health.StatusCode -ne 200 -or [string]$payload.status -ne "ok") {
        throw "Launcher-started application did not return the expected health response."
    }
    if ([string]$payload.catalogueProvider -ne "postgresql") {
        throw "PostgreSQL-only launcher verification expected catalogueProvider=postgresql."
    }

    # The video library is opt-in and disabled in the normal launcher. Even
    # 404 results for private video metadata and poster routes must not be cached.
    Add-Type -AssemblyName System.Net.Http
    $videoClient = [System.Net.Http.HttpClient]::new()
    try {
        foreach ($relative in @(
            "/api/videos?offset=0&limit=1",
            "/api/videos/00000000-0000-0000-0000-000000000001/poster"
        )) {
            $videoResponse = $videoClient.GetAsync("$url$relative").GetAwaiter().GetResult()
            try {
                if ($videoResponse.StatusCode -ne [System.Net.HttpStatusCode]::NotFound) {
                    throw "Default-off video route unexpectedly returned $($videoResponse.StatusCode)."
                }
                $cacheHeader = if ($videoResponse.Headers.Contains("Cache-Control")) {
                    @($videoResponse.Headers.GetValues("Cache-Control")) -join ","
                }
                else { "" }
                if ($cacheHeader -notmatch "(^|[, ])no-store([, ]|$)") {
                    throw "Default-off private video route did not return Cache-Control: no-store."
                }
            }
            finally {
                $videoResponse.Dispose()
            }
        }
    }
    finally {
        $videoClient.Dispose()
    }

    $geoNamesStatus = Invoke-RestMethod -Method Get -Uri "$url/api/place-enrichment/status" -TimeoutSec 5
    if ([bool]$geoNamesStatus.automaticEnrichmentEnabled) {
        throw "Launcher GeoNames verification expected automatic enrichment to be disabled for the external-provider-safe test run."
    }
    if ([int]$geoNamesStatus.automaticMinimumRequestIntervalMilliseconds -ne 5000) {
        throw "Launcher did not pass the configured 5000 ms GeoNames automatic request interval to the API without hidden clamping."
    }
    if ([int]$geoNamesStatus.minimumRequestIntervalMilliseconds -ne 5000) {
        throw "GeoNames provider request pacing did not inherit the explicit 5000 ms automatic interval."
    }
    if ([int]$geoNamesStatus.automaticIdlePollIntervalMilliseconds -ne 7000) {
        throw "Launcher did not pass the configured 7000 ms GeoNames automatic idle poll interval to the API."
    }

    Invoke-Launcher

    $secondProcesses = @(Get-LauncherServerProcesses)
    if ($secondProcesses.Count -ne 1) {
        throw "Repeated launch created a conflicting process. Expected one server; found $($secondProcesses.Count)."
    }

    $secondProcessId = [int]$secondProcesses[0].ProcessId
    if ($secondProcessId -ne $firstProcessId) {
        throw "Repeated launch replaced or duplicated the healthy server. Expected PID $firstProcessId; found PID $secondProcessId."
    }

    # Supported stop: graceful shutdown of the running instance, then a no-op when nothing runs.
    $stopMessage = Invoke-LauncherStop
    if ($stopMessage -notmatch "Photo Identity stopped\.") {
        throw "Launcher -Stop did not report that Photo Identity stopped. Output: $stopMessage"
    }
    if ($stopMessage -match "ended forcibly") {
        throw "Launcher -Stop had to end the process forcibly instead of shutting down gracefully."
    }
    if (@(Get-LauncherServerProcesses).Count -ne 0) {
        throw "Photo Identity process is still running after launcher -Stop."
    }
    $healthAfterStop = $null
    try {
        $healthAfterStop = Invoke-WebRequest -UseBasicParsing -Uri "$url/health" -TimeoutSec 3
    }
    catch {
    }
    if ($null -ne $healthAfterStop) {
        throw "/health still answers after launcher -Stop."
    }
    $startedProcessIds = @()

    $idleStopMessage = Invoke-LauncherStop
    if ($idleStopMessage -notmatch "is not running") {
        throw "Launcher -Stop without a running instance did not report that nothing was running. Output: $idleStopMessage"
    }

    # Pause-before-stop and resume-on-next-start, against a scripted fake server.
    $stopResumeVerification = Join-Path $repositoryRoot "tests\PowerShell\launcher-stop-resume.tests.ps1"
    & powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File $stopResumeVerification -Port $Port
    if ($LASTEXITCODE -ne 0) {
        throw "Launcher stop/resume verification failed."
    }

    Write-Host "Windows launcher verification passed. Healthy server PID: $firstProcessId"
}
finally {
    foreach ($processId in $startedProcessIds) {
        Stop-Process -Id $processId -Force -ErrorAction SilentlyContinue
        Wait-Process -Id $processId -Timeout 10 -ErrorAction SilentlyContinue
    }

    $remaining = @(Get-LauncherServerProcesses)
    if ($remaining.Count -ne 0) {
        Write-Warning "Launcher verification cleanup still sees Photo Identity process IDs: $($remaining.ProcessId -join ', ')."
        foreach ($remainingProcess in $remaining) {
            Stop-Process -Id ([int]$remainingProcess.ProcessId) -Force -ErrorAction SilentlyContinue
            Wait-Process -Id ([int]$remainingProcess.ProcessId) -Timeout 10 -ErrorAction SilentlyContinue
        }
    }
}
