Set-StrictMode -Version Latest

function Complete-SourceLifecycleHoldRelease([hashtable]$Ports,[string]$Kind) {
    $hold=& $Ports.ReadReleaseHold
    if ($hold -cnotin @('Owned','Absent')) { throw 'source-lifecycle-release-hold-state-unproved' }
    if ((& $Ports.ReadSchema) -cne $Kind) { throw 'source-lifecycle-release-schema-drift' }
    & $Ports.AssertReleaseBoundary $Kind $hold
    if ($hold -ceq 'Owned') { & $Ports.ReleaseHold $Kind }
    if ((& $Ports.ReadReleaseHold) -cne 'Absent') { throw 'source-lifecycle-released-hold-absence-unproved' }
    & $Ports.RestoreCompanion $Kind
    & $Ports.VerifyReleased $Kind
    $complete=if ($Kind -ceq 'Old') {'RolledBack'}else{'Complete'}
    & $Ports.WritePhase $complete
    if ($Kind -ceq 'Old') { & $Ports.ArchiveRollback }
}

function Restore-SourceLifecyclePredecessor([hashtable]$Ports) {
    & $Ports.StopCandidate
    & $Ports.RestorePredecessor
    & $Ports.AssertHold
    if ((& $Ports.ReadSchema) -cne 'Old') { throw 'source-lifecycle-predecessor-schema-drift' }
    & $Ports.SaveReleaseProof 'Old'
    & $Ports.WritePhase 'RollbackReleaseAttempted'
    Complete-SourceLifecycleHoldRelease $Ports 'Old'
}

function Invoke-SourceLifecycleRelease {
    [CmdletBinding()]
    param([Parameter(Mandatory)][hashtable]$Ports,
        [ValidateSet('','Preparing','Prepared','MigrationAttempted','MigrationConfirmed','CandidateHeld',
            'ReleaseAttempted','RollbackReleaseAttempted','RolledBack')][string]$ResumePhase='')

    foreach ($name in @('WritePhase','AssertPrepared','CreateHold','AssertHold','ReadSchema','StopAll',
            'AssertStopped','SaveCheckpoints','AssertCheckpoints','Migrate','InstallCandidate','StartCandidate',
            'VerifyCandidate','StopCandidate','RestorePredecessor','SaveReleaseProof','ReadReleaseHold','AssertReleaseBoundary',
            'ReleaseHold','RestoreCompanion','VerifyReleased','ArchiveRollback')) {
        if (!$Ports.ContainsKey($name) -or $Ports[$name] -isnot [scriptblock]) {
            throw "source-lifecycle-release-port-missing: $name"
        }
    }
    if ($ResumePhase -cin @('ReleaseAttempted','RollbackReleaseAttempted')) {
        $kind=if ($ResumePhase -ceq 'ReleaseAttempted') {'New'}else{'Old'}
        Complete-SourceLifecycleHoldRelease $Ports $kind
        return
    }
    if ($ResumePhase -ceq 'RolledBack') {
        if ((& $Ports.ReadReleaseHold) -cne 'Absent' -or (& $Ports.ReadSchema) -cne 'Old') {
            throw 'source-lifecycle-rollback-disposition-unproved'
        }
        & $Ports.AssertReleaseBoundary 'Old' 'Absent'
        & $Ports.VerifyReleased 'Old'
        & $Ports.ArchiveRollback
        return
    }
    $begin=!$ResumePhase -or $ResumePhase -ceq 'Preparing' -or
        ($ResumePhase -ceq 'Prepared' -and (& $Ports.ReadReleaseHold) -ceq 'Absent')
    if (!$begin) {
        & $Ports.AssertHold
        $schema=& $Ports.ReadSchema
        if ($schema -ceq 'Old' -and $ResumePhase -cin @('Prepared','MigrationAttempted')) {
            Restore-SourceLifecyclePredecessor $Ports
            return
        }
        if ($schema -cne 'New' -or $ResumePhase -ceq 'Prepared') { throw 'source-lifecycle-resume-exact-successor-required' }
    } else {
        if ((& $Ports.ReadReleaseHold) -cne 'Absent') { throw 'source-lifecycle-preparation-hold-not-absent' }
        & $Ports.AssertPrepared
        if ((& $Ports.ReadSchema) -cne 'Old') { throw 'source-lifecycle-exact-predecessor-required' }
        & $Ports.WritePhase 'Prepared'
        & $Ports.CreateHold
    }

    $releaseAttempted=$false
    try {
        & $Ports.AssertHold
        if ($begin) {
            & $Ports.StopAll
            & $Ports.AssertStopped
            & $Ports.SaveCheckpoints
            & $Ports.WritePhase 'MigrationAttempted'
            try { & $Ports.Migrate }
            catch {
                $migrationFailure=$_
                # A lost acknowledgement is recoverable only when a fresh read
                # confirms the exact committed successor.
                if ((& $Ports.ReadSchema) -cne 'New') { throw $migrationFailure }
            }
        } else {
            & $Ports.StopCandidate
        }
        & $Ports.AssertStopped
        if ((& $Ports.ReadSchema) -cne 'New') { throw 'source-lifecycle-exact-successor-required' }
        & $Ports.AssertCheckpoints
        & $Ports.WritePhase 'MigrationConfirmed'
        & $Ports.InstallCandidate
        & $Ports.AssertStopped
        & $Ports.WritePhase 'CandidateHeld'
        & $Ports.StartCandidate
        & $Ports.VerifyCandidate
        & $Ports.AssertHold
        & $Ports.AssertCheckpoints
        if ((& $Ports.ReadSchema) -cne 'New') { throw 'source-lifecycle-successor-drift' }
        & $Ports.SaveReleaseProof 'New'
        $releaseAttempted=$true
        & $Ports.WritePhase 'ReleaseAttempted'
        Complete-SourceLifecycleHoldRelease $Ports 'New'
    } catch {
        $failure=$_
        if ($releaseAttempted) {
            throw "source-lifecycle-release-boundary-needs-reconciliation: $($failure.Exception.Message)"
        }
        try {
            & $Ports.AssertHold
            $observedSchema=& $Ports.ReadSchema
        } catch {
            throw "source-lifecycle-schema-outcome-unproved-retain-hold: $($failure.Exception.Message). $($_.Exception.Message)"
        }
        if ($observedSchema -ceq 'Old' -and $begin) {
            try {
                Restore-SourceLifecyclePredecessor $Ports
            } catch {
                throw "source-lifecycle-predecessor-restoration-unproved: $($failure.Exception.Message). $($_.Exception.Message)"
            }
            throw $failure
        }
        try { & $Ports.StopCandidate }
        catch {
            throw "source-lifecycle-candidate-stop-unproved-retain-hold: $($failure.Exception.Message). $($_.Exception.Message)"
        }
        throw "source-lifecycle-forward-recovery-required-retain-hold: $($failure.Exception.Message)"
    }
}

Export-ModuleMember -Function Invoke-SourceLifecycleRelease
