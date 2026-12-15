# Synthetic test for the private-value check in Invoke-PublishedReviewSmoke.ps1. Starts no server or database.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$smokeScript = Join-Path $root 'tools/PhotoIdentity.ReviewVerification/Invoke-PublishedReviewSmoke.ps1'

# Load only the check itself; running the whole script needs the published application.
$ast = [System.Management.Automation.Language.Parser]::ParseFile($smokeScript, [ref] $null, [ref] $null)
$check = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -eq 'Assert-PrivacyLimitedJson'
    }, $true)
if ($null -eq $check) { throw 'Assert-PrivacyLimitedJson was not found in the smoke script.' }
. ([scriptblock]::Create($check.Extent.Text))

# The same property names that the PhotoIdentity.ReviewVerification tool writes.
$Manifest = [pscustomobject]@{
    DatabaseName = 'photoidentity_review_synthetic'
    ArtifactDirectory = 'C:\synthetic\review-artifacts'
}

function Assert-Rejected {
    param([string] $Content, [string] $Expected)
    $message = $null
    try { Assert-PrivacyLimitedJson -Content $Content -Description 'Synthetic response' }
    catch { $message = $_.Exception.Message }
    if ($message -ne $Expected) { throw "Expected '$Expected', got '$message'." }
}

Assert-PrivacyLimitedJson -Content '{"items":[],"total":0}' -Description 'Clean response'
Assert-Rejected '{"source":"PhotoIdentity_Review_Synthetic"}' 'Synthetic response exposed a private verification path.'
Assert-Rejected '{"file":"C:\synthetic\review-artifacts\a.jpg"}' 'Synthetic response exposed a private verification path.'
Assert-Rejected '{"rootLocator":"x"}' "Synthetic response exposed private field 'rootLocator'."

Write-Host 'review-smoke-privacy tests passed (4 cases).'
