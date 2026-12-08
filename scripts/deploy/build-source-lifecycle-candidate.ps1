#Requires -Version 7.5
[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputRoot)

$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'incremental-source-lifecycle-iis.ps1')
Import-Module (Join-Path $PSScriptRoot 'incremental-hybrid-passage-rebuild.psm1') -ErrorAction Stop
$checkout=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$commit=Get-SourceLifecycleCheckoutCommit $checkout
if (![IO.Path]::IsPathFullyQualified($OutputRoot)) { throw 'source-lifecycle-build-absolute-path-required' }
$output=[IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($OutputRoot))
if ($output -inotlike 'I:\*' -or $output -ilike 'I:\FluxKnowledge*' -or
    $output -ieq $checkout -or $output -ilike "$checkout\*" -or (Test-Path -LiteralPath $output)) {
    throw 'source-lifecycle-build-new-external-output-directory-required'
}
Assert-SourceLifecycleUnlinked ([IO.Path]::GetDirectoryName($output))
$null=New-Item -ItemType Directory -Path $output -ErrorAction Stop
foreach ($role in @('Web','OutlookHost')) {
    $project=Join-Path $checkout "src/FluxKnowledge.$role/FluxKnowledge.$role.csproj"
    $destination=Join-Path $output $role
    & dotnet publish $project -c Release --no-restore --nologo -o $destination | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "source-lifecycle-build-failed: $role" }
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'run-outlook-host.ps1') -Destination (Join-Path $output 'OutlookHost/run-outlook-host.ps1')
if ((Get-SourceLifecycleCheckoutCommit $checkout) -cne $commit) { throw 'source-lifecycle-build-checkout-drift' }
[ordered]@{Mode='candidate-built';Commit=$commit;CandidateRoot=$output;
    Web=(Get-SourceLifecyclePayloadHash (Join-Path $output 'Web'));
    OutlookHost=(Get-SourceLifecyclePayloadHash (Join-Path $output 'OutlookHost'))} | ConvertTo-Json
