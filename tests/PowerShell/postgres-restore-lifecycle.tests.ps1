# Source-free, Podman-free destructive-path guard checks for WI-0208.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'scripts\db\postgres-restore-lifecycle.ps1')

$script:validName = 'photoidentity_restore_20261031235500_abcdef'
$script:validMarker = 'photoidentity-restore:v1:' + ('a' * 32) + ':' + ('b' * 64)
$script:dropCalls = 0
$script:throwDrop = $false
$script:record = $null
$script:postDropMissing = $true
$script:checked = 0
$script:detailChecks = 0
$script:transientBusyChecks = 0
$script:markerFlipAfterChecks = 0

function Assert-Condition {
    param([bool]$Condition, [string]$Message)
    $script:checked++
    if (-not $Condition) { throw "ASSERTION FAILED: $Message" }
}

function Assert-Throws {
    param([scriptblock]$Action, [string]$Message)
    $script:checked++
    try { & $Action } catch { return }
    throw "ASSERTION FAILED (expected failure): $Message"
}

# Override only the Podman/SQL boundary, not the ownership gate under test.
function Get-RestoreDatabaseDetails {
    param([string]$Name)
    $script:detailChecks++
    if ($script:dropCalls -gt 0 -and $script:postDropMissing) { return $null }
    if ($null -eq $script:record) { return $null }
    if ($script:markerFlipAfterChecks -gt 0 -and
        $script:detailChecks -gt $script:markerFlipAfterChecks) {
        $script:record.Marker = 'photoidentity-restore:v1:' + ('c' * 32) + ':' + ('b' * 64)
    }
    if ($script:transientBusyChecks -gt 0) {
        $script:transientBusyChecks--
        return [pscustomobject]@{
            Name = $script:record.Name
            Marker = $script:record.Marker
            Owned = $script:record.Owned
            Bytes = $script:record.Bytes
            Sessions = 1
        }
    }
    return $script:record
}
function Invoke-RestoreDrop {
    param([string]$Name)
    $script:dropCalls++
    if ($script:throwDrop) { throw 'simulated drop failure' }
}
function Reset-Record {
    $script:dropCalls = 0
    $script:detailChecks = 0
    $script:transientBusyChecks = 0
    $script:markerFlipAfterChecks = 0
    $script:throwDrop = $false
    $script:postDropMissing = $true
    $script:record = [pscustomobject]@{
        Name = $script:validName
        Marker = $script:validMarker
        Owned = $true
        Bytes = 4096L
        Sessions = 0
    }
}

Assert-Condition (Test-GeneratedRestoreName $script:validName) 'exact generated name accepted'
Assert-Condition (-not (Test-GeneratedRestoreName 'photoidentity_main')) 'production name excluded'
Assert-Condition (-not (Test-GeneratedRestoreName 'photoidentity_restore_20261031235500_abcdef_extra')) 'suffix excluded'
Assert-Condition (-not (Test-GeneratedRestoreName "photoidentity_restore_20261031235500_abcdef';drop database x;--")) 'SQL injection excluded'
Assert-Condition (Test-RestoreOwnershipMarker $script:validMarker) 'valid marker accepted'
Assert-Condition (-not (Test-RestoreOwnershipMarker 'photoidentity-restore:v1:abc')) 'incomplete marker excluded'

Reset-Record
Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker -SourceDatabase 'photoidentity_main'
Assert-Condition ($script:dropCalls -eq 1) 'owned idle restore drops exactly once'

Reset-Record
Assert-Throws { Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker -SourceDatabase $script:validName } 'production/source exclusion'
Assert-Condition ($script:dropCalls -eq 0) 'source guard blocks drop'
Assert-Throws { Remove-OwnedRestoreDatabase -Name 'photoidentity_main' -ExpectedMarker $script:validMarker -SourceDatabase 'other' } 'non-generated target'
Assert-Condition ($script:dropCalls -eq 0) 'non-generated target never dropped'
Reset-Record
$script:record.Marker = 'not-owned'
$script:record.Owned = $false
Assert-Throws { Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker -SourceDatabase 'photoidentity_main' } 'unmarked legacy database'
Assert-Condition ($script:dropCalls -eq 0) 'unmarked database never dropped'
Reset-Record
$script:record.Marker = 'photoidentity-restore:v1:' + ('c' * 32) + ':' + ('b' * 64)
Assert-Throws { Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker -SourceDatabase 'photoidentity_main' } 'mismatched ownership token'
Assert-Condition ($script:dropCalls -eq 0) 'mismatched marker never dropped'
Reset-Record
$script:record.Sessions = 1
Assert-Throws { Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker -SourceDatabase 'photoidentity_main' } 'live session'
Assert-Condition ($script:dropCalls -eq 0) 'active connection never terminated'

# Automatic cleanup tolerates short-lived sessions, with strict bounds and
# revalidated marker on EVERY attempt. Manual cleanup above remains immediate.
Reset-Record
$script:transientBusyChecks = 2
Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker `
    -SourceDatabase 'photoidentity_main' -SessionWaitAttempts 3 -SessionWaitMilliseconds 1
Assert-Condition ($script:dropCalls -eq 1) 'transient sessions allow one safe drop after becoming idle'
Assert-Condition ($script:detailChecks -eq 4) 'two busy probes, idle probe, and post-drop check'

Reset-Record
$script:record.Sessions = 1
Assert-Throws {
    Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker `
        -SourceDatabase 'photoidentity_main' -SessionWaitAttempts 3 -SessionWaitMilliseconds 1
} 'persistent sessions still prevent automatic cleanup'
Assert-Condition ($script:detailChecks -eq 3 -and $script:dropCalls -eq 0) 'bounded busy probes never drop'

Reset-Record
$script:transientBusyChecks = 1
$script:markerFlipAfterChecks = 1
Assert-Throws {
    Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker `
        -SourceDatabase 'photoidentity_main' -SessionWaitAttempts 3 -SessionWaitMilliseconds 1
} 'changed ownership during retry fails closed'
Assert-Condition ($script:dropCalls -eq 0 -and $script:detailChecks -eq 2) 'ownership rechecked before drop'

Reset-Record
$script:record = $null
Assert-Throws { Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker -SourceDatabase 'photoidentity_main' } 'missing target'
Assert-Condition ($script:dropCalls -eq 0) 'missing target never dropped'
Reset-Record
$script:throwDrop = $true
Assert-Throws { Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker -SourceDatabase 'photoidentity_main' } 'failed drop propagated'
Assert-Condition ($script:dropCalls -eq 1) 'failed drop attempted only once'
Reset-Record
$script:postDropMissing = $false
Assert-Throws { Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker -SourceDatabase 'photoidentity_main' } 'database remains after nominal drop'

$root = Join-Path ([IO.Path]::GetTempPath()) ('wi0208-report-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($root) | Out-Null
try {
    $path = Join-Path $root 'verification.json'
    $report = [ordered]@{ passed = $true; cleanupStatus = 'pending'; cleanupRequired = $false }
    Write-RestoreVerificationReport -Path $path -Report $report
    Assert-Condition ((Get-Content $path -Raw | ConvertFrom-Json).cleanupStatus -eq 'pending') 'initial report precedes drop'
    $report.cleanupStatus = 'removed'
    Write-RestoreVerificationReport -Path $path -Report $report
    Assert-Condition ((Get-Content $path -Raw | ConvertFrom-Json).cleanupStatus -eq 'removed') 'atomic report replacement'
    Assert-Condition (@(Get-ChildItem $root -Filter '*.tmp').Count -eq 0) 'no temporary report artifacts'
    Assert-Throws { Write-RestoreVerificationReport -Path (Join-Path $root 'missing\verification.json') -Report $report } 'report publication failure propagates'
}
finally {
    Remove-Item -LiteralPath $root -Force -Recurse -ErrorAction SilentlyContinue
}
# A cleanup failure can report only fixed backend-type aggregates,
# never user/application/query identities or unrestricted worker labels.
$script:sessionRows = @('autovacuum worker|2', 'client backend|1')
function Invoke-RestoreAdminSql {
    param([string]$Sql)
    if ($Sql.StartsWith("SELECT 'activity|'")) {
        return $script:diagnosticRows
    }
    if ($Sql -notmatch '^SELECT kind \|\| ') {
        throw 'Unexpected session-summary SQL.'
    }
    return $script:sessionRows
}
$summary = @(Get-RestoreSessionSummary -Name $script:validName)
Assert-Condition ($summary.Count -eq 2) 'two aggregate backend types returned'
Assert-Condition ($summary[0].backendType -eq 'autovacuum worker' -and $summary[0].sessions -eq 2) 'internal worker summary has count only'
Assert-Condition ($summary[1].backendType -eq 'client backend' -and $summary[1].sessions -eq 1) 'client backend summary has count only'
Assert-Throws { Get-RestoreSessionSummary -Name 'photoidentity_main' } 'arbitrary database name summary refused'
$script:sessionRows = @('supersecret-backend|1')
Assert-Throws { Get-RestoreSessionSummary -Name $script:validName } 'unexpected backend type rejected'
$script:sessionRows = @('client backend|nope')
Assert-Throws { Get-RestoreSessionSummary -Name $script:validName } 'malformed count rejected'

# The broader one-shot probe records aggregate backend, client category,
# and maintenance work at the exact moment an automatic drop is blocked.
$script:diagnosticRows = @(
    'activity|autovacuum worker|internal|other|1',
    'activity|client backend|psql|idle|2',
    'analyze|progress|internal|active|1',
    'vacuum|progress|internal|active|0'
)
$diagnosis = Get-RestoreBusyDiagnostic -Name $script:validName
Assert-Condition ($diagnosis.activity.Count -eq 2) 'two categorized activity groups'
Assert-Condition ($diagnosis.activity[0].backendType -eq 'autovacuum worker' -and
    $diagnosis.activity[0].sessions -eq 1) 'worker activity is classified'
Assert-Condition ($diagnosis.activity[1].clientKind -eq 'psql' -and
    $diagnosis.activity[1].state -eq 'idle') 'client type and state are classified'
Assert-Condition ($diagnosis.analyzeRunning -eq 1 -and $diagnosis.vacuumRunning -eq 0) 'maintenance progress counts'
Assert-Throws { Get-RestoreBusyDiagnostic -Name 'photoidentity_main' } 'arbitrary database diagnostic refused'

Reset-Record
$script:transientBusyChecks = 1
$diagnosticSamples = [System.Collections.ArrayList]::new()
Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker `
    -SourceDatabase 'photoidentity_main' -SessionWaitAttempts 2 -SessionWaitMilliseconds 1 `
    -BusyDiagnostics $diagnosticSamples
Assert-Condition ($diagnosticSamples.Count -eq 1 -and
    $diagnosticSamples[0].attempt -eq 1) 'busy attempt records one snapshot'
Assert-Condition ($diagnosticSamples[0].snapshot.analyzeRunning -eq 1 -and
    $script:dropCalls -eq 1) 'snapshot did not prevent later safe cleanup'

$script:diagnosticRows = @(
    'activity|private_extension_data|internal|other|1',
    'analyze|progress|internal|active|0',
    'vacuum|progress|internal|active|0'
)
Assert-Throws { Get-RestoreBusyDiagnostic -Name $script:validName } 'unrecognized backend diagnostic rejected'
$script:diagnosticRows = @(
    'activity|client backend|other-client|active|1'
)
Assert-Throws { Get-RestoreBusyDiagnostic -Name $script:validName } 'missing maintenance diagnostics rejected'

# Extended automatic cleanup is reserved for autovacuum only. Use
# millisecond-scale synthetic retries; never wait minutes during CI.
$script:diagnosticRows = @(
    'activity|autovacuum worker|internal|active|1',
    'analyze|progress|internal|active|0',
    'vacuum|progress|internal|active|1'
)
Reset-Record
$script:transientBusyChecks = 5
$autovacuumSamples = [System.Collections.ArrayList]::new()
Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker `
    -SourceDatabase 'photoidentity_main' -SessionWaitAttempts 2 -SessionWaitMilliseconds 1 `
    -AutovacuumWaitAttempts 5 -AutovacuumWaitMilliseconds 1 `
    -BusyDiagnostics $autovacuumSamples
Assert-Condition ($script:dropCalls -eq 1) 'autovacuum-only workers clear after regular wait'
Assert-Condition ($autovacuumSamples.Count -eq 5) 'all extended worker observations were captured'

Reset-Record
$script:record.Sessions = 1
$script:diagnosticRows = @(
    'activity|autovacuum worker|internal|active|1',
    'analyze|progress|internal|active|0',
    'vacuum|progress|internal|active|1'
)
Assert-Throws {
    Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker `
        -SourceDatabase 'photoidentity_main' -SessionWaitAttempts 2 -SessionWaitMilliseconds 1 `
        -AutovacuumWaitAttempts 2 -AutovacuumWaitMilliseconds 1
} 'persistent autovacuum is bounded'
Assert-Condition ($script:dropCalls -eq 0 -and $script:detailChecks -eq 4) 'maintenance bound never terminates or drops'

Reset-Record
$script:record.Sessions = 1
$script:diagnosticRows = @(
    'activity|client backend|psql|idle|1',
    'analyze|progress|internal|active|0',
    'vacuum|progress|internal|active|0'
)
Assert-Throws {
    Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker `
        -SourceDatabase 'photoidentity_main' -SessionWaitAttempts 2 -SessionWaitMilliseconds 1 `
        -AutovacuumWaitAttempts 5 -AutovacuumWaitMilliseconds 1
} 'client backend never earns extended wait'
Assert-Condition ($script:dropCalls -eq 0 -and $script:detailChecks -eq 2) 'client backend fails at original deadline'

Reset-Record
$script:record.Sessions = 1
$script:diagnosticRows = @(
    'activity|autovacuum worker|internal|active|1',
    'activity|client backend|psql|idle|1',
    'analyze|progress|internal|active|0',
    'vacuum|progress|internal|active|1'
)
Assert-Throws {
    Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker `
        -SourceDatabase 'photoidentity_main' -SessionWaitAttempts 2 -SessionWaitMilliseconds 1 `
        -AutovacuumWaitAttempts 5 -AutovacuumWaitMilliseconds 1
} 'mixed client and autovacuum must not extend cleanup'
Assert-Condition ($script:dropCalls -eq 0) 'mixed sessions cannot cause drop'

Reset-Record
$script:record.Sessions = 1
$script:diagnosticRows = @('malformed diagnostic')
Assert-Throws {
    Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker `
        -SourceDatabase 'photoidentity_main' -SessionWaitAttempts 2 -SessionWaitMilliseconds 1 `
        -AutovacuumWaitAttempts 5 -AutovacuumWaitMilliseconds 1
} 'unavailable backend classification fails closed'
Assert-Condition ($script:dropCalls -eq 0) 'invalid diagnostic never authorizes drop'

Reset-Record
$script:record.Sessions = 1
$script:markerFlipAfterChecks = 2
$script:diagnosticRows = @(
    'activity|autovacuum worker|internal|active|1',
    'analyze|progress|internal|active|0',
    'vacuum|progress|internal|active|1'
)
Assert-Throws {
    Remove-OwnedRestoreDatabase -Name $script:validName -ExpectedMarker $script:validMarker `
        -SourceDatabase 'photoidentity_main' -SessionWaitAttempts 2 -SessionWaitMilliseconds 1 `
        -AutovacuumWaitAttempts 5 -AutovacuumWaitMilliseconds 1
} 'ownership change in extended wait fails immediately'
Assert-Condition ($script:dropCalls -eq 0 -and $script:detailChecks -eq 3) 'provenance remains authoritative in extended window'

Write-Host "WI-0208 synthetic safety/report assertions: $script:checked passed."
