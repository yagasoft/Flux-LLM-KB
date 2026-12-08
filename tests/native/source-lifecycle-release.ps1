#Requires -Version 7.5
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot '../../scripts/deploy/incremental-source-lifecycle-release.psm1') -Force

function Assert-Equal($Actual,$Expected) {
    if (($Actual -join ',') -cne ($Expected -join ',')) {throw "Expected [$Expected], got [$Actual]"}
}

function New-Fixture([string]$Failure) {
    $trace=[Collections.Generic.List[string]]::new()
    $state=@{Schema='Old';Hold=$false;Failure=$Failure;ReleaseFailure='';Trace=$trace;Phase='';Checkpoints='same';
        AppCheckpoints='';Proof='';ForeignHold=$false;BoundaryDrift=$false;Companion=$false;ArchiveFailure=$false;Archived=$false}
    $ports=@{
        WritePhase={param($phase) $state.Phase=$phase; $trace.Add($phase)}.GetNewClosure()
        AssertPrepared={$trace.Add('prepared')}.GetNewClosure()
        CreateHold={$trace.Add('hold');if($state.Failure -ceq 'hold-before'){throw 'hold-create-interrupted'};$state.Hold=$true}.GetNewClosure()
        AssertHold={if(!$state.Hold){throw 'hold-not-owned'}}.GetNewClosure()
        ReadSchema={if($state.Failure -ceq 'outcome-unknown' -and $state.Phase -ceq 'MigrationAttempted'){throw 'sql-unavailable'}; $state.Schema}.GetNewClosure()
        StopAll={
            $trace.Add('stop-all')
            if($state.Failure -ceq 'stop'){throw 'stop-failed'}
        }.GetNewClosure()
        AssertStopped={$trace.Add('stopped')}.GetNewClosure()
        SaveCheckpoints={$trace.Add('capture'); $state.AppCheckpoints=$state.Checkpoints}.GetNewClosure()
        AssertCheckpoints={if($state.AppCheckpoints -cne $state.Checkpoints){throw 'checkpoint-drift'}}.GetNewClosure()
        Migrate={
            $trace.Add('migrate')
            if($state.Failure -cin @('before-commit','outcome-unknown')){throw 'migration-failed'}
            $state.Schema='New'
            if($state.Failure -ceq 'lost-ack'){throw 'lost-ack'}
        }.GetNewClosure()
        InstallCandidate={$trace.Add('install')}.GetNewClosure()
        StartCandidate={$trace.Add('start-held')}.GetNewClosure()
        VerifyCandidate={
            $trace.Add('verify-held')
            if($state.Failure -ceq 'verify'){throw 'direct-proof-failed'}
            if($state.Failure -ceq 'drift'){$state.Checkpoints='different'}
        }.GetNewClosure()
        StopCandidate={$trace.Add('stop-candidate')}.GetNewClosure()
        RestorePredecessor={$trace.Add('restore');if($state.Failure -ceq 'stop'){throw 'predecessor-unproved'}}.GetNewClosure()
        SaveReleaseProof={param($kind) $state.Proof=$kind}.GetNewClosure()
        ReadReleaseHold={if ($state.ForeignHold){'Foreign'} elseif ($state.Hold){'Owned'} else{'Absent'}}.GetNewClosure()
        AssertReleaseBoundary={
            param($kind,$hold)
            if ($state.Proof -cne $kind -or $state.BoundaryDrift -or ($hold -ceq 'Owned' -and $state.Companion)) {throw 'release-proof-invalid'}
        }.GetNewClosure()
        ReleaseHold={
            param($kind)
            $trace.Add('release-'+$kind)
            if($state.Failure -ceq 'release' -or $state.ReleaseFailure -ceq 'before'){throw 'release-outcome-unknown'}
            $state.Hold=$false
            if($state.ReleaseFailure -ceq 'after'){throw 'release-outcome-unknown'}
        }.GetNewClosure()
        RestoreCompanion={
            param($kind)
            if (!$state.Companion) { $trace.Add('companion-'+$kind);$state.Companion=$true }
            if ($state.ReleaseFailure -ceq 'companion') { throw 'companion-outcome-unknown' }
        }.GetNewClosure()
        VerifyReleased={param($kind) $trace.Add('released-'+$kind)}.GetNewClosure()
        ArchiveRollback={
            if ($state.ArchiveFailure) {throw 'archive-disposition-interrupted'}
            $state.Archived=$true
        }.GetNewClosure()
    }
    @{State=$state;Ports=$ports}
}

$fixture=New-Fixture ''
Invoke-SourceLifecycleRelease -Ports $fixture.Ports
Assert-Equal $fixture.State.Phase 'Complete'
Assert-Equal ($fixture.State.Trace | Where-Object {$_ -cin @('stop-all','capture','migrate','install','start-held','verify-held','release-New','companion-New','released-New')}) @(
    'stop-all','capture','migrate','install','start-held','verify-held','release-New','companion-New','released-New')

$fixture=New-Fixture 'before-commit'
try {Invoke-SourceLifecycleRelease $fixture.Ports;throw 'unexpected success'} catch {if($_ -notmatch 'migration-failed'){throw}}
Assert-Equal $fixture.State.Phase 'RolledBack'
Assert-Equal $fixture.State.Hold $false
Assert-Equal ($fixture.State.Trace | Where-Object {$_ -cin @('migrate','stop-candidate','restore','release-Old','companion-Old','install')}) @(
    'migrate','stop-candidate','restore','release-Old','companion-Old')

$fixture=New-Fixture 'lost-ack'
Invoke-SourceLifecycleRelease $fixture.Ports
Assert-Equal $fixture.State.Phase 'Complete'
Assert-Equal @($fixture.State.Trace|Where-Object {$_ -ceq 'migrate'}).Count 1

foreach($failure in @('outcome-unknown','verify','drift','release','stop')){
    $fixture=New-Fixture $failure
    try {Invoke-SourceLifecycleRelease $fixture.Ports;throw 'unexpected success'} catch {if($_ -match 'unexpected success'){throw}}
    Assert-Equal $fixture.State.Hold $true
    Assert-Equal @($fixture.State.Trace|Where-Object {$_ -ceq 'companion-New'}).Count 0
    if($failure -cne 'stop'){
        Assert-Equal @($fixture.State.Trace|Where-Object {$_ -ceq 'restore'}).Count 0
    }
    if($failure -ceq 'release'){Assert-Equal $fixture.State.Phase 'ReleaseAttempted'}
}

$fixture=New-Fixture 'verify'
try {Invoke-SourceLifecycleRelease $fixture.Ports;throw 'unexpected success'} catch {if($_ -notmatch 'direct-proof-failed'){throw}}
$fixture.State.Failure=''
Invoke-SourceLifecycleRelease -Ports $fixture.Ports -ResumePhase $fixture.State.Phase
Assert-Equal $fixture.State.Phase 'Complete'
Assert-Equal @($fixture.State.Trace|Where-Object {$_ -ceq 'migrate'}).Count 1
Assert-Equal $fixture.State.Hold $false

$fixture=New-Fixture 'outcome-unknown'
try {Invoke-SourceLifecycleRelease $fixture.Ports;throw 'unexpected success'} catch {if($_ -notmatch 'schema-outcome-unproved'){throw}}
$fixture.State.Failure=''
Invoke-SourceLifecycleRelease -Ports $fixture.Ports -ResumePhase $fixture.State.Phase
Assert-Equal $fixture.State.Phase 'RolledBack'
Assert-Equal @($fixture.State.Trace|Where-Object {$_ -ceq 'migrate'}).Count 1
Assert-Equal $fixture.State.Hold $false

$fixture=New-Fixture ''
$fixture.State.Hold=$true
try {Invoke-SourceLifecycleRelease -Ports $fixture.Ports -ResumePhase 'MigrationConfirmed';throw 'unexpected success'}
catch {if($_ -notmatch 'resume-exact-successor-required'){throw}}
Assert-Equal $fixture.State.Hold $true
Assert-Equal $fixture.State.Trace.Count 0

foreach ($kind in @('Old','New')) {
    foreach ($failure in @('before','after','companion')) {
        $fixture=New-Fixture $(if ($kind -ceq 'Old') {'before-commit'}else{''})
        $fixture.State.ReleaseFailure=$failure
        try { Invoke-SourceLifecycleRelease $fixture.Ports; throw 'unexpected success' }
        catch { if ($_ -notmatch 'release-outcome-unknown|companion-outcome-unknown') {throw} }
        Assert-Equal $fixture.State.Phase $(if ($kind -ceq 'Old') {'RollbackReleaseAttempted'}else{'ReleaseAttempted'})
        Assert-Equal $fixture.State.Hold ($failure -ceq 'before')
        $fixture.State.ReleaseFailure=''
        $fixture.State.Trace.Clear()
        Invoke-SourceLifecycleRelease -Ports $fixture.Ports -ResumePhase $fixture.State.Phase
        Assert-Equal $fixture.State.Phase $(if ($kind -ceq 'Old') {'RolledBack'}else{'Complete'})
        Assert-Equal $fixture.State.Hold $false
        Assert-Equal $fixture.State.Companion $true
        Assert-Equal @($fixture.State.Trace|Where-Object {$_ -cin @('migrate','install','restore','stop-candidate','start-held','verify-held')}).Count 0
        Assert-Equal @($fixture.State.Trace|Where-Object {$_ -ceq ('release-'+$kind)}).Count ([int]($failure -ceq 'before'))
        Assert-Equal @($fixture.State.Trace|Where-Object {$_ -ceq ('companion-'+$kind)}).Count ([int]($failure -cne 'companion'))
    }
}

foreach ($reason in @('ForeignHold','BoundaryDrift')) {
    $fixture=New-Fixture ''
    $fixture.State.ReleaseFailure='after'
    try { Invoke-SourceLifecycleRelease $fixture.Ports;throw 'unexpected success' } catch { if ($_ -notmatch 'release-outcome-unknown'){throw} }
    $fixture.State[$reason]=$true
    $fixture.State.ReleaseFailure=''
    $fixture.State.Trace.Clear()
    try { Invoke-SourceLifecycleRelease -Ports $fixture.Ports -ResumePhase $fixture.State.Phase;throw 'unexpected success' }
    catch { if ($_ -notmatch 'release-hold-state-unproved|release-proof-invalid') {throw} }
    Assert-Equal $fixture.State.Trace.Count 0
}
$fixture=New-Fixture 'before-commit'
$fixture.State.ArchiveFailure=$true
try { Invoke-SourceLifecycleRelease $fixture.Ports;throw 'unexpected success' }
catch { if ($_ -notmatch 'archive-disposition-interrupted'){throw} }
Assert-Equal $fixture.State.Phase 'RolledBack'
Assert-Equal $fixture.State.Hold $false
Assert-Equal $fixture.State.Archived $false
$fixture.State.ArchiveFailure=$false
$fixture.State.Trace.Clear()
Invoke-SourceLifecycleRelease -Ports $fixture.Ports -ResumePhase 'RolledBack'
Assert-Equal $fixture.State.Archived $true
Assert-Equal $fixture.State.Trace.ToArray() @('released-Old')
foreach ($phase in @('Preparing','Prepared')) {
    $fixture=New-Fixture 'hold-before'
    try { Invoke-SourceLifecycleRelease $fixture.Ports;throw 'unexpected success' }
    catch { if ($_ -notmatch 'hold-create-interrupted'){throw} }
    Assert-Equal $fixture.State.Hold $false
    Assert-Equal @($fixture.State.Trace|Where-Object {$_ -ceq 'migrate'}).Count 0
    $fixture.State.Failure=''
    Invoke-SourceLifecycleRelease -Ports $fixture.Ports -ResumePhase $phase
    Assert-Equal $fixture.State.Phase 'Complete'
    Assert-Equal @($fixture.State.Trace|Where-Object {$_ -ceq 'migrate'}).Count 1
}
'Source lifecycle release state machine passed.'
