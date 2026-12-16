<#
.SYNOPSIS
Runs the live PostgreSQL test suite against a disposable container.

.DESCRIPTION
Starts a new postgres:18 container with Podman on a free local port, runs the tests against it and
removes it afterwards. It never uses the deploy/postgres service or its .env file, so the tests cannot
reach the production catalogue.

.EXAMPLE
./scripts/db/verify-postgres.ps1
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\.."))
$adminVariable = "PHOTOIDENTITY_TEST_POSTGRES_ADMIN_CONNECTION_STRING"
# Keep in step with deploy/postgres/compose.yaml.
$image = "docker.io/library/postgres:18"
$containerName = "photoidentity-verify-$([Guid]::NewGuid().ToString('N'))"
$password = [Guid]::NewGuid().ToString("N")

function Invoke-Dotnet {
    param([Parameter(Mandatory = $true)][string[]]$ArgumentList)

    & dotnet @ArgumentList
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($ArgumentList[0]) failed with exit code $LASTEXITCODE."
    }
}

if ($null -eq (Get-Command podman -ErrorAction SilentlyContinue)) {
    throw "Podman was not found on PATH."
}

$previousAdmin = [Environment]::GetEnvironmentVariable($adminVariable, "Process")
try {
    Write-Host "Starting disposable PostgreSQL container $containerName..."
    & podman run -d --name $containerName --shm-size 128m -e "POSTGRES_PASSWORD=$password" -p 5432 $image | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Could not start the disposable PostgreSQL container. Check that the Podman machine is running (podman machine start)."
    }

    # Check over TCP: the image's temporary initialization server listens on the Unix socket only.
    $ready = $false
    for ($attempt = 0; $attempt -lt 60 -and -not $ready; $attempt++) {
        Start-Sleep -Seconds 1
        & podman exec $containerName pg_isready -q -h 127.0.0.1 -U postgres
        $ready = $LASTEXITCODE -eq 0
    }
    if (-not $ready) {
        throw "The disposable PostgreSQL container did not become ready."
    }

    $portMapping = [string](& podman port $containerName 5432/tcp | Select-Object -First 1)
    if ($portMapping -notmatch ':(\d+)\s*$') {
        throw "Podman did not report a published port for the disposable PostgreSQL container."
    }
    $port = $Matches[1]

    [Environment]::SetEnvironmentVariable(
        $adminVariable,
        ("Host=127.0.0.1;Port=$port;Database=postgres;Username=postgres;Password=$password;" +
            "SSL Mode=Disable;GSS Encryption Mode=Disable;Pooling=false;Timeout=5;Command Timeout=10"),
        "Process")

    Write-Host "Building the Release solution before live PostgreSQL acceptance..."
    Invoke-Dotnet @("build", (Join-Path $root "PhotoIdentity.slnx"), "--configuration", "Release")

    Write-Host "Running PostgreSQL persistence and video derivative maintenance acceptance..."
    # Keep this filter aligned with the required package-verification CI gate.
    # Video derivative maintenance tests exercise PostgreSQL despite their names.
    Invoke-Dotnet @(
        "test", (Join-Path $root "tests/PhotoIdentity.Persistence.Tests/PhotoIdentity.Persistence.Tests.csproj"),
        "--configuration", "Release", "--no-build",
        "--filter", "FullyQualifiedName~Postgres|FullyQualifiedName~VideoRegisteredDerivativeMaintenanceTests|FullyQualifiedName~VideoDerivativeRecoveryJanitorTests|FullyQualifiedName~VideoScopedOneShotControlTests|FullyQualifiedName~VideoDerivativePublicationTests")

    Write-Host "Running PostgreSQL runtime/composition and archive alias pilot acceptance..."
    Invoke-Dotnet @(
        "test", (Join-Path $root "tests/PhotoIdentity.Integration.Tests/PhotoIdentity.Integration.Tests.csproj"),
        "--configuration", "Release", "--no-build",
        "--filter", "FullyQualifiedName~PostgresRuntimeApplicationTests|FullyQualifiedName~CataloguePersistenceCompositionTests|FullyQualifiedName~DetectorRolloutCommandTests.Status_and_apply_use_only_selected_postgres_catalogue_when_live_postgres_is_configured|FullyQualifiedName~ArchiveCaseAliasPilotCommandTests")

    Write-Host "PostgreSQL runtime acceptance verification passed."
}
finally {
    [Environment]::SetEnvironmentVariable($adminVariable, $previousAdmin, "Process")
    # The name is unique to this run. -v also removes the container's anonymous data volume.
    & podman rm -f -v --ignore $containerName | Out-Null
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "Could not remove the disposable container. Remove it with: podman rm -f -v $containerName"
    }
}
