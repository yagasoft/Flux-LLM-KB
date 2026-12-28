[CmdletBinding()]
param(
    [string]$SourceRoot = "",
    [string]$SiteName = "FluxKnowledge",
    [string]$SiteUrl = "http://127.0.0.1:5137",
    [string]$DeployRoot = "I:\FluxKnowledge\App",
    [ValidateRange(10, 300)]
    [int]$ReadinessTimeoutSeconds = 120,
    [switch]$ApplyMigrations,
    [switch]$ApplyVectorPublicationMetadataMigration,
    [switch]$ApplyPassageWindowEligibilityMigration,
    [switch]$ApplyOutlookWatchedSourceMigration,
    [switch]$ApplyCodexWorkspaceNotesMigration,
    [switch]$ApplyMediaTranscriptionGpuMigration,
    [switch]$ApplyGpuModelResidencyMigration,
    [switch]$ApplyAncestorReconciliationMigration,
    [switch]$ApplyOutlookRecursiveCaptureMigration,
    [string]$MediaTranscriptionOptionsPath = '',
    [string]$ExpectedMediaTranscriptionOptionsSha256 = '',
    [string]$ExpectedMediaConfigurationBeforeSha256 = '',
    [string]$ExpectedMediaConfigurationAfterSha256 = '',
    [string]$RecoverUnattemptedMediaTranscriptionRelease = '',
    [string]$RecoverUnattemptedGpuModelResidencyRelease = '',
    [string]$ContinueHeldMediaTranscriptionRelease = '',
    [string]$RecoverUnattemptedPassageWindowRelease='',
    [string]$RecoverUnattemptedOutlookRelease='',
    [string]$RecoverUnattemptedCodexWorkspaceNotesRelease='',
    [string]$ExpectedUnattemptedPassageWindowBindingSha256='',
    [switch]$EnsureSourceDeletionPendingQueueIndex,
    [switch]$ApplyResumableSourceDeletionCleanupMigration,
    [switch]$EnterSourceDeletionAcceptanceMaintenance,
    [string]$SourceDeletionAcceptanceMaintenanceReceipt = '',
    [string]$ExpectedSourceDeletionAcceptanceMaintenanceReceiptSha256 = '',
    [string]$ExpectedMaintenanceImplementationSha256 = '',
    [switch]$ApplyCorpusChunkFullTextMigration,
    [switch]$ApplyCodeDisclosureProofMigration,
    [switch]$ApplyRepositoryRecoveryAuthorityMigration,
    [switch]$ApplyOcrLifecycleRecovery,
    [switch]$OcrCleanupOnly,
    [switch]$OcrStoredExecution,
    [string]$OcrPredecessorBindingPath='',
    [string]$ExpectedOcrPredecessorBindingSha256='',
    [string]$OcrRecoveryOperationRoot='',
    [string]$OcrDesktopClassificationsPath='',
    [string]$OcrRecoveryPlanPath='',
    [string]$ExpectedOcrRecoveryPlanSha256='',
    [Guid]$OcrRecoveryBatchId=[Guid]::Empty,
    [switch]$ResumeOcrLifecycleRecovery,
    [string]$ReconcileRepositoryRecoveryRelease = '',
    [string]$ResumeRepositoryRecoveryPreparedRelease = '',
    [string]$ResumeRepositoryRecoveryActivationRelease = '',
    [string]$AcknowledgeCancelledQueryTaskId = '',
    [string]$ExpectedCancelledQueryTaskSha256 = '',
    [switch]$ApplyHybridPassageRebuild,
    [string]$ResumeHybridRebuildRelease = '',
    [string]$ReplaceHybridRebuildRelease = '',
    [string]$PatchHybridRebuildRelease = '',
    [string]$ResumeHybridPatchRelease = '',
    [string]$ExpectedPatchCandidateHash = '',
    [string]$ExpectedPatchOperatorHash = '',
    [ValidateRange(30, 3600)][int]$RebuildTimeoutSeconds = 1800,
    [switch]$DeferReadinessForScopedRemediation,
    [switch]$RecoverStoppedPool,
    [string]$StoppedRecoveryBindingPath = '',
    [string]$ExpectedStoppedRecoveryBindingSha256 = '',
    [ValidateRange(0, 900)]
    [int]$StoppedRecoveryReadinessBudgetSeconds = 0,
    [string]$OfflineCodeMaintenanceReceipt = '',
    [string]$ExpectedOfflineCodeMaintenanceReceiptSha256 = '',
    [switch]$EnableDashboardSnapshots,
    [switch]$EnableUnattendedDiscovery,
    [string]$SourceAccessPipeName = '',
    [switch]$DisableSourceAccessRecovery,
    [switch]$ApplySegmentedIndexProjection,
    [switch]$OfflineProjectionMaintenance,
    [switch]$ResumeOfflineProjectionMaintenance,
    [string]$ProjectionPayloadRoot='',
    [string]$ProjectionOperationRoot='',
    [string]$SegmentedIndexPlanPath='',
    [string]$ExpectedSegmentedIndexPlanSha256='',
    [string]$ProjectionStoppedOwnersReceipt='',
    [string]$ExpectedProjectionStoppedOwnersReceiptSha256='',
    [ValidatePattern('^(Web|OutlookHost|Cli)=[A-Fa-f0-9]{64}$')]
    [string[]]$ReviewedLegacyIndexPayloads = @(),
    [ValidatePattern('^(Web|OutlookHost|Cli)=[A-Fa-f0-9]{64}$')]
    [string[]]$ReviewedSourceJournalPayloads = @(),
    [string]$ExpectedSourceJournalDatabaseIdentity = '',
    [switch]$RefreshSourceAccessHelper,
    [string]$ExpectedSourceAccessHelperBeforeSha256='',
    [string]$ExpectedSourceAccessHelperRefreshPlanSha256='',
    [switch]$ApplyIncrementalSourceScanning,
    [switch]$DisableIncrementalSourceScanning,
    [string]$SourceJournalOptionsPath = '',
    [string]$ExpectedSourceJournalOptionsSha256 = '',
    [switch]$SourceJournalAllowlistOnly,
    [string]$SourceJournalPolicyOperatorRoot = '',
    [string]$ExpectedSourceJournalPolicyOperatorSha256 = '',
    [string]$SourceJournalWebBootstrapPacket = '',
    [string]$ExpectedSourceJournalWebBootstrapPacketSha256 = '',
    [string]$ResumeSourceJournalWebBootstrap = '',
    [switch]$ApplySourceLifecycleRelease,
    [string]$SourceLifecycleCandidateRoot = '',
    [string]$ExpectedSourceLifecycleDatabaseIdentity = '',
    [ValidatePattern('^$|^[A-F0-9]{64}$')][string]$ExpectedSourceLifecyclePlanSha256 = '',
    [ValidatePattern('^$|^\d{8}T\d{6}Z-[a-f0-9]{12}$')][string]$ResumeSourceLifecycleRelease = '',
    [ValidatePattern('^$|^[a-f0-9]{40}$')][string]$ExpectedSourceLifecycleRecoveryToolCommit = '',
    [switch]$InspectIndexAdmissionPayloads,
    [switch]$PlanOnly,
    [switch]$Apply
)

$ErrorActionPreference = "Stop"

$sourceLifecycleRequested=$ApplySourceLifecycleRelease -or $SourceLifecycleCandidateRoot -or $ExpectedSourceLifecycleDatabaseIdentity -or
    $ExpectedSourceLifecyclePlanSha256 -or $ResumeSourceLifecycleRelease -or $ExpectedSourceLifecycleRecoveryToolCommit
if ($sourceLifecycleRequested) {
    $allowed=@('ApplySourceLifecycleRelease','SourceLifecycleCandidateRoot','ExpectedSourceLifecycleDatabaseIdentity',
        'ExpectedSourceLifecyclePlanSha256','ResumeSourceLifecycleRelease','ExpectedSourceLifecycleRecoveryToolCommit','PlanOnly','Apply','ReadinessTimeoutSeconds')
    if (!$ApplySourceLifecycleRelease -or $PlanOnly -eq $Apply -or
        @($PSBoundParameters.Keys | Where-Object {$_ -cnotin $allowed}).Count -or
        [string]::IsNullOrWhiteSpace($ExpectedSourceLifecycleDatabaseIdentity) -or
        ($Apply -and !$ExpectedSourceLifecyclePlanSha256) -or
        ($ResumeSourceLifecycleRelease -and !$ExpectedSourceLifecyclePlanSha256) -or
        ($ExpectedSourceLifecycleRecoveryToolCommit -and !$ResumeSourceLifecycleRelease) -or
        ($SourceLifecycleCandidateRoot -and ![IO.Path]::IsPathFullyQualified($SourceLifecycleCandidateRoot)) -or
        (!$ResumeSourceLifecycleRelease -and !$SourceLifecycleCandidateRoot)) {
        throw 'source-lifecycle-release-exclusive-plan-or-apply-required'
    }
}

if ($SourceJournalWebBootstrapPacket -or $ExpectedSourceJournalWebBootstrapPacketSha256 -or $ResumeSourceJournalWebBootstrap) {
    $allowed = @('SourceJournalWebBootstrapPacket','ExpectedSourceJournalWebBootstrapPacketSha256','ResumeSourceJournalWebBootstrap','PlanOnly','Apply','ReadinessTimeoutSeconds')
    if (@($PSBoundParameters.Keys | Where-Object { $_ -cnotin $allowed }).Count -or $PlanOnly -eq $Apply) {
        throw 'web-bootstrap-requires-exclusive-plan-or-apply'
    }
}
$CanonicalLiveRoot = "I:\FluxKnowledge"
$CanonicalDeployRoot = "$CanonicalLiveRoot\App"
$CanonicalRecoveryRoot = "$CanonicalLiveRoot\Recovery"
$IncrementalRecoveryRoot = "$CanonicalRecoveryRoot\IncrementalUpdates"
$ValidationHoldPath = "$CanonicalLiveRoot\Runtime\deployment-validation-hold.json"
$CpuSearchOwnerPath = "$CanonicalLiveRoot\Runtime\bge-cpu-search-owner.lock"
$SourceVerificationReaderPath = "$CanonicalLiveRoot\Runtime\source-verification.lock"
$InteractiveHostRoot = "C:\inetpub\FluxKnowledge\outlook-host"
$InteractiveHostTaskName = "FluxKnowledge.OutlookHost"
$SourceJournalHelperRoot = 'I:\FluxKnowledgeSourceAccess'
$sourceJournalMigrationState = $null
$sourceJournalChange = $null
$sourceJournalHelperState = $null
$sourceJournalNativePorts = $null
$sourceJournalRelease = @{ TransportDeferred=$false; TransportConfirmed=$false; RetirementConfirmed=$false; StopProof=$null; RepairMode=$null }
$SourceDeletionMigrationBaseline = "20260826160702_AddEmptyCatalogueReadiness"
$SourceDeletionMigrationTarget = "20260918121829_AddSourceDeletionOperations"
$SourceDeletionMigrationScriptSha256 = "355F7B8499D0CE333E6FA50142B76C9F7B6CA92B3057A5F1A740C794756ABC90"
$vectorMetadataMigrationState = $null
$vectorMetadataReleaseBinding = $null
$vectorMetadataPreparationStarted = $false
$pendingQueueIndexState = $null
$pendingQueueIndexBinding = $null
$pendingQueuePreparationStarted = $false
$windowEligibilityMigrationState = $null
$windowEligibilityReleaseBinding = $null
$windowEligibilityPreparationStarted = $false

function Assert-SourceDeletionPendingQueueUpdateOptions {
    param([Collections.IDictionary]$Parameters)
    if(!$Parameters['EnsureSourceDeletionPendingQueueIndex']){return}
    $allowed=@('SourceRoot','SiteName','SiteUrl','DeployRoot','ReadinessTimeoutSeconds','PlanOnly','Apply',
        'EnsureSourceDeletionPendingQueueIndex','ReviewedSourceJournalPayloads','ExpectedSourceJournalDatabaseIdentity','ReviewedLegacyIndexPayloads')
    if(@($Parameters.Keys|Where-Object {$_ -cnotin $allowed}).Count){throw 'pending-queue-index-incompatible-deployment-mode'}
    if(!$Parameters['ExpectedSourceJournalDatabaseIdentity']){throw 'pending-queue-index-reviewed-database-required'}
    if($Parameters['Apply'] -and @($Parameters['ReviewedSourceJournalPayloads']).Count -ne 3){throw 'pending-queue-index-reviewed-payload-set-required'}
}

function Get-SourceDeletionPendingQueueUpdateSql {
    param([string]$Root)
    $contract=Get-SourceDeletionPendingQueueContract
    $path=Assert-SegmentedUpdatePath (Join-Path $Root 'scripts/deploy/source-deletion-pending-queue-index.sql')
    if((Get-FileHash -LiteralPath $path).Hash -cne $contract.UpSha256){throw 'pending-queue-index-reviewed-sql-changed'}
    @{Path=$path;Sha256=$contract.UpSha256}
}

function Get-SourceDeletionPendingQueueUpdatePlan {
    param($DatabaseState,[string]$ExpectedDatabaseIdentity,$Sql)
    $contract=Get-SourceDeletionPendingQueueContract
    $kind=Get-SourceDeletionPendingQueueStateKind $DatabaseState $ExpectedDatabaseIdentity
    if($kind -ceq 'Old' -and !$DatabaseState.CanAlter){throw 'pending-queue-index-alter-permission-required'}
    if($Sql.Sha256 -cne $contract.UpSha256){throw 'pending-queue-index-reviewed-sql-changed'}
    @{state=$kind;database_identity=$DatabaseState.Identity;target=$contract.Target;sql_sha256=$Sql.Sha256;
        current_history=@($DatabaseState.History);history_sha256=$contract.HistorySha256;timeout_seconds=$contract.TimeoutSeconds;
        ddl=$(if($kind -ceq 'New'){'none'}else{'one non-unique operational index; migration history unchanged'});
        recovery='reconcile exact absent/present state; retain stopped hosts, payloads and hold on failure; no Down, automatic replay or predecessor start'}
}

function Assert-SourceDeletionPendingQueueStopped {
    param([hashtable]$State,[hashtable]$Binding)
    Assert-StoppedPoolRecoveryBaseline
    Assert-HybridDeploymentHoldOwner -Path $ValidationHoldPath -ReleaseId $State.ReleaseId
    $task=Get-RepositoryRecoveryTaskObservation
    if($task.Enabled -or $task.State -ceq 'Running' -or $task.IdentityHash -cne $Binding.TaskIdentityHash -or
        $task.LauncherSha256 -cne $Binding.LauncherSha256){throw 'pending-queue-index-stopped-task-changed'}
    Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
    Assert-DeploymentSourceJournalCliWritersStopped
    foreach($pair in @(@{Path=(Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json');Hash=$Binding.ConfigurationSha256},
        @{Path=(Join-Path (Split-Path -Parent $InteractiveHostRoot) 'appsettings.Production.json');Hash=$Binding.CompanionConfigurationSha256})){
        if((Get-FileHash -LiteralPath (Assert-SegmentedUpdatePath $pair.Path)).Hash -cne $pair.Hash){throw 'pending-queue-index-configuration-changed'}
    }
    foreach($payload in $Binding.CandidatePayloads){
        $original=@($Binding.OriginalPayloads|Where-Object Role -CEQ $payload.Role)[0]
        $hash=Get-HybridPayloadFingerprint (Assert-SegmentedUpdatePath $payload.Root)
        if($hash -cnotin @($payload.Sha256,$original.Sha256)){throw 'pending-queue-index-installed-payload-unrecognised'}
    }
    foreach($connection in @((Get-DeploymentSqlConnectionString),(Get-RepositoryRecoveryCompanionConnectionString))){
        $null=Get-SourceDeletionPendingQueueStateKind (Get-SourceDeletionPendingQueueDatabaseState -ConnectionString $connection) $State.Identity
    }
}

function Invoke-SourceDeletionPendingQueueStoppedAttempt {
    param([hashtable]$State,[hashtable]$Binding,[string]$SqlPath)
    if($State.Attempted){
        $null=Confirm-SourceDeletionPendingQueueOutcome -State $State `
            -ReadState {Get-SourceDeletionPendingQueueDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)}
    } else {
        Invoke-SourceDeletionPendingQueueAttempt -State $State `
            -AssertStopped {Assert-SourceDeletionPendingQueueStopped $State $Binding} `
            -ReadState {Get-SourceDeletionPendingQueueDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)} `
            -RunUp {Invoke-SourceDeletionPendingQueueSql -ConnectionString (Get-DeploymentSqlConnectionString) `
                -SqlPath $SqlPath -ExpectedDatabaseIdentity $State.Identity}
    }
}

function Invoke-SourceDeletionPendingQueuePreparation {
    param([hashtable]$State,[hashtable]$Binding,[string]$SqlPath)
    $task=Get-ScheduledTask -TaskName $InteractiveHostTaskName -ErrorAction Stop
    if($task.Settings.Enabled){Disable-ScheduledTask -TaskName $InteractiveHostTaskName -ErrorAction Stop|Out-Null}
    Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
    Stop-HybridIisAfterGpuDrain
    [void](New-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $State.ReleaseId)
    $deploymentValidation.HoldCreated=$true
    if($null -eq $deploymentValidation.Baseline){$deploymentValidation.Baseline=Get-RetainedPipelineStateBaseline}
    Invoke-SourceDeletionPendingQueueStoppedAttempt $State $Binding $SqlPath
}

function Test-AncestorReconciliationRequiresOperatorRefresh {
    $installed = (Test-Path -LiteralPath 'I:\FluxKnowledgeSourceJournalOperator') -or @(
        Get-ScheduledTask -TaskPath '\' -ErrorAction Stop |
            Where-Object TaskName -CEQ 'FluxKnowledge.SourceJournalOperator'
    ).Count -ne 0
    if (!$installed) { return $false }
    try {
        Test-InstalledAncestorReconciliationOperator
        return $false
    } catch {
        Write-Verbose ("Installed allowlist operator refresh validation failed: " + $_.Exception.Message)
        return $true
    }
}

function Test-InstalledAncestorReconciliationOperator {
    & (Join-Path $PSScriptRoot 'refresh-source-journal-allowlist-operator.ps1') -Verify -RequireRunning
}

function Assert-PassageWindowEligibilityUpdateOptions {
    param([Collections.IDictionary]$Parameters)
    $modes = @('ApplyPassageWindowEligibilityMigration','ApplyOutlookWatchedSourceMigration','ApplyCodexWorkspaceNotesMigration','ApplyMediaTranscriptionGpuMigration','ApplyGpuModelResidencyMigration','ApplyAncestorReconciliationMigration','ApplyOutlookRecursiveCaptureMigration' |
        Where-Object { $Parameters[$_] })
    $mediaOptions=@('MediaTranscriptionOptionsPath','ExpectedMediaTranscriptionOptionsSha256','ExpectedMediaConfigurationBeforeSha256','ExpectedMediaConfigurationAfterSha256')
    if ($Parameters.ContainsKey('ContinueHeldMediaTranscriptionRelease')) {
        if (!$Parameters['ApplyMediaTranscriptionGpuMigration'] -or
            $Parameters['ContinueHeldMediaTranscriptionRelease'] -cnotmatch '^\d{8}T\d{6}Z-[a-f0-9]{12}$' -or
            $Parameters['ExpectedUnattemptedPassageWindowBindingSha256'] -cnotmatch '^[A-Fa-f0-9]{64}$') {
            throw 'media-continuation-reviewed-predecessor-required'
        }
        $mediaOptions+=@('ContinueHeldMediaTranscriptionRelease','ExpectedUnattemptedPassageWindowBindingSha256')
    }
    if ($Parameters['ApplyMediaTranscriptionGpuMigration']) {
        if ([string]::IsNullOrWhiteSpace($Parameters['MediaTranscriptionOptionsPath']) -or
            $Parameters['ExpectedMediaTranscriptionOptionsSha256'] -cnotmatch '^[A-Fa-f0-9]{64}$') { throw 'media-transcription-reviewed-options-pair-required' }
        if ($Parameters['Apply'] -or $Parameters.ContainsKey('ExpectedMediaConfigurationBeforeSha256') -or $Parameters.ContainsKey('ExpectedMediaConfigurationAfterSha256')) {
            if ($Parameters['ExpectedMediaConfigurationBeforeSha256'] -cnotmatch '^[A-Fa-f0-9]{64}$' -or
                $Parameters['ExpectedMediaConfigurationAfterSha256'] -cnotmatch '^[A-Fa-f0-9]{64}$') { throw 'media-configuration-reviewed-hash-pair-required' }
        }
    } elseif (@($mediaOptions | Where-Object { $Parameters.ContainsKey($_) }).Count) { throw 'media-options-require-typed-migration' }
    if (!$modes.Count) { return }
    if ($modes.Count -ne 1) { throw 'typed-schema-migration-modes-are-mutually-exclusive' }
    $mode = $modes[0]
    $allowed=@('SourceRoot','SiteName','SiteUrl','DeployRoot','ReadinessTimeoutSeconds','PlanOnly','Apply',
        $mode,'ReviewedSourceJournalPayloads','ExpectedSourceJournalDatabaseIdentity','ReviewedLegacyIndexPayloads')
    if ($mode -ceq 'ApplyMediaTranscriptionGpuMigration') { $allowed+=$mediaOptions }
    if(@($Parameters.Keys|Where-Object {$_ -cnotin $allowed}).Count){throw 'window-eligibility-incompatible-deployment-mode'}
    if(!$Parameters['ExpectedSourceJournalDatabaseIdentity']){throw 'window-eligibility-reviewed-database-required'}
    if($Parameters['Apply'] -and @($Parameters['ReviewedSourceJournalPayloads']).Count -ne 3){throw 'window-eligibility-reviewed-payload-set-required'}
}

function Get-PassageWindowEligibilityUpdateSql {
    param([string]$Root)
    $contract=Get-PassageWindowEligibilityMigrationContract -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration
    $path=Assert-SegmentedUpdatePath (Join-Path $Root ("scripts/deploy/{0}-up.sql" -f $contract.ArtifactPrefix))
    if((Get-FileHash -LiteralPath $path).Hash -cne $contract.UpSha256){throw 'window-eligibility-reviewed-sql-changed'}
    @{Path=$path;Sha256=$contract.UpSha256;From=$contract.Baseline;To=$contract.Target}
}

function Get-PassageWindowEligibilityUpdatePlan {
    param($DatabaseState,[string]$ExpectedDatabaseIdentity,$Sql)
    $contract=Get-PassageWindowEligibilityMigrationContract -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration
    $kind=Get-PassageWindowEligibilityStateKind -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration $DatabaseState $ExpectedDatabaseIdentity
    if($kind -ceq 'Old' -and !$DatabaseState.CanAlter){throw 'window-eligibility-alter-permission-required'}
    if($Sql.Sha256 -cne $contract.UpSha256){throw 'window-eligibility-reviewed-sql-changed'}
    @{state=$kind;database_identity=$DatabaseState.Identity;target=$contract.Target;sql_sha256=$Sql.Sha256;
        current_history=@($DatabaseState.History);history_sha256=$contract.PriorHistorySha256;timeout_seconds=$contract.TimeoutSeconds;
        ddl=$(if($kind -ceq 'New'){'none'}else{$contract.Description});
        recovery='reconcile exact absent/present state; retain stopped hosts, payloads and hold on failure; no Down, automatic replay or predecessor start'}
}

function Assert-PassageWindowEligibilityStopped {
    param([hashtable]$State,[hashtable]$Binding)
    Assert-StoppedPoolRecoveryBaseline
    Assert-HybridDeploymentHoldOwner -Path $ValidationHoldPath -ReleaseId $State.ReleaseId
    $task=Get-RepositoryRecoveryTaskObservation
    if($task.Enabled -or $task.State -ceq 'Running' -or $task.IdentityHash -cne $Binding.TaskIdentityHash -or
        $task.LauncherSha256 -cne $Binding.LauncherSha256){throw 'window-eligibility-stopped-task-changed'}
    Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
    Assert-DeploymentSourceJournalCliWritersStopped
    foreach($pair in @(@{Path=(Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json');Hash=$Binding.ConfigurationSha256},
        @{Path=(Join-Path (Split-Path -Parent $InteractiveHostRoot) 'appsettings.Production.json');Hash=$Binding.CompanionConfigurationSha256})){
        if((Get-FileHash -LiteralPath (Assert-SegmentedUpdatePath $pair.Path)).Hash -cne $pair.Hash){throw 'window-eligibility-configuration-changed'}
    }
    foreach($payload in $Binding.CandidatePayloads){
        $original=@($Binding.OriginalPayloads|Where-Object Role -CEQ $payload.Role)[0]
        $hash=Get-HybridPayloadFingerprint (Assert-SegmentedUpdatePath $payload.Root)
        if($hash -cnotin @($payload.Sha256,$original.Sha256)){throw 'window-eligibility-installed-payload-unrecognised'}
    }
    foreach($connection in @((Get-DeploymentSqlConnectionString),(Get-RepositoryRecoveryCompanionConnectionString))){
        $null=Get-PassageWindowEligibilityStateKind -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration (Get-PassageWindowEligibilityDatabaseState -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration -ConnectionString $connection) $State.Identity
    }
}

function Invoke-PassageWindowEligibilityStoppedAttempt {
    param([hashtable]$State,[hashtable]$Binding,[string]$SqlPath)
    if($State.Attempted){
        $null=Confirm-PassageWindowEligibilityMigrationOutcome -State $State `
            -ReadState {Get-PassageWindowEligibilityDatabaseState -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration -ConnectionString (Get-DeploymentSqlConnectionString)}
    } else {
        if(!$sourceJournalHelperState.Completed){throw 'window-eligibility-helper-must-complete-before-ddl'}
        Invoke-PassageWindowEligibilityMigrationAttempt -State $State `
            -AssertStopped {Assert-PassageWindowEligibilityStopped $State $Binding} `
            -ReadState {Get-PassageWindowEligibilityDatabaseState -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration -ConnectionString (Get-DeploymentSqlConnectionString)} `
            -RunUp {Invoke-PassageWindowEligibilityMigrationSql -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration -ConnectionString (Get-DeploymentSqlConnectionString) `
                -SqlPath $SqlPath -ExpectedDatabaseIdentity $State.Identity}
    }
}

function Invoke-PassageWindowEligibilityPreparation {
    param([hashtable]$State,[hashtable]$Binding,[string]$SqlPath)
    $task=Get-ScheduledTask -TaskName $InteractiveHostTaskName -ErrorAction Stop
    if($task.Settings.Enabled){Disable-ScheduledTask -TaskName $InteractiveHostTaskName -ErrorAction Stop|Out-Null}
    Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
    Stop-HybridIisAfterGpuDrain
    [void](New-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $State.ReleaseId)
    $deploymentValidation.HoldCreated=$true
    if($null -eq $deploymentValidation.Baseline){$deploymentValidation.Baseline=Get-RetainedPipelineStateBaseline}
    Invoke-SourceJournalHelperUpdate -State $sourceJournalHelperState -Ports $sourceJournalNativePorts
    Assert-PassageWindowEligibilityStopped $State $Binding
    Invoke-PassageWindowEligibilityStoppedAttempt $State $Binding $SqlPath
}

function Assert-PassageWindowEligibilityActivation {
    if ($ApplyMediaTranscriptionGpuMigration -and $mediaConfigurationChange) {
        Assert-SourceAccessConfigurationChange $mediaConfigurationChange
        if ((Get-FileHash -LiteralPath $windowEligibilityReleaseBinding.MediaConfigurationBackup).Hash -cne $mediaConfigurationChange.BeforeHash) {
            throw 'media-configuration-predecessor-evidence-changed'
        }
    }
    if(!$windowEligibilityMigrationState.Applied -or !$sourceJournalHelperState.Completed -or
        (Confirm-PassageWindowEligibilityMigrationOutcome -State $windowEligibilityMigrationState `
            -ReadState {Get-PassageWindowEligibilityDatabaseState -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration -ConnectionString (Get-DeploymentSqlConnectionString)}) -cne 'New'){
        throw 'typed-schema-start-requires-exact-successor-and-helper'
    }
    if((Get-PassageWindowEligibilityStateKind -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration (Get-PassageWindowEligibilityDatabaseState -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration `
        -ConnectionString (Get-RepositoryRecoveryCompanionConnectionString)) $windowEligibilityMigrationState.Identity) -cne 'New'){
        throw 'typed-schema-companion-successor-invalid'
    }
    Assert-DeploymentSourceJournalReleasePayloadSet $true
    Assert-SourceAccessConfigurationChange -Change $sourceJournalHelperState.Policy
    Assert-SourceJournalHelperBindings $sourceJournalHelperState $sourceJournalNativePorts
    $helperTask=&$sourceJournalNativePorts.ReadTask
    if($helperTask.Enabled -cne $sourceJournalHelperState.OriginalTask.Enabled -or
        $helperTask.Running -cne $sourceJournalHelperState.OriginalTask.Running){throw 'window-eligibility-helper-task-state-changed'}
}

function Assert-StoppedRecoveryReadinessBudgetOptions {
    param([Collections.IDictionary]$Parameters,[hashtable]$Binding=$null)
    $budget=[int]$Parameters['StoppedRecoveryReadinessBudgetSeconds']
    if($budget -eq 0){return}
    $requestLimit=if($Parameters.Keys -contains 'ReadinessTimeoutSeconds'){[int]$Parameters['ReadinessTimeoutSeconds']}else{120}
    if($budget -lt $requestLimit -or $budget -gt 900 -or !$Parameters['RecoverStoppedPool'] -or
        !$Parameters['StoppedRecoveryBindingPath'] -or
        $Parameters['ExpectedStoppedRecoveryBindingSha256'] -cnotmatch '^[A-Fa-f0-9]{64}$' -or
        $Parameters['DeferReadinessForScopedRemediation']){
        throw 'Extended readiness polling requires exact bound stopped-release recovery without readiness deferral.'
    }
    if($null -ne $Binding -and ($Binding.Version -ne 1 -or $Binding.Purpose -cne 'incremental-stopped-release')){
        throw 'Extended readiness polling requires a version 1 incremental-stopped-release binding.'
    }
}

function Assert-VectorPublicationMetadataUpdateOptions {
    param([Collections.IDictionary]$Parameters)
    if($Parameters.Keys -cnotcontains 'ApplyVectorPublicationMetadataMigration' -or !$Parameters['ApplyVectorPublicationMetadataMigration']){return}
    $allowed=@('SourceRoot','SiteName','SiteUrl','DeployRoot','ReadinessTimeoutSeconds','PlanOnly','Apply',
        'ApplyVectorPublicationMetadataMigration','RecoverStoppedPool','StoppedRecoveryBindingPath',
        'ExpectedStoppedRecoveryBindingSha256','ReviewedSourceJournalPayloads','ExpectedSourceJournalDatabaseIdentity','ReviewedLegacyIndexPayloads')
    if(@($Parameters.Keys|Where-Object {$_ -cnotin $allowed}).Count){throw 'vector-metadata-incompatible-deployment-mode'}
    if(!$Parameters['ExpectedSourceJournalDatabaseIdentity']){throw 'vector-metadata-reviewed-database-identity-required'}
    if($Parameters['RecoverStoppedPool']){
        if(!$Parameters['StoppedRecoveryBindingPath'] -or $Parameters['ExpectedStoppedRecoveryBindingSha256'] -cnotmatch '^[A-Fa-f0-9]{64}$'){
            throw 'vector-metadata-resume-requires-exact-stopped-binding'
        }
    } elseif($Parameters['StoppedRecoveryBindingPath'] -or $Parameters['ExpectedStoppedRecoveryBindingSha256']){
        throw 'vector-metadata-binding-requires-stopped-recovery'
    }
}

function Get-VectorPublicationMetadataUpdateSql {
    param([string]$Root)
    $contract=Get-VectorPublicationMetadataMigrationContract
    $path=Assert-SegmentedUpdatePath (Join-Path $Root 'scripts/deploy/vector-publication-metadata-up.sql')
    $migration=Assert-SegmentedUpdatePath (Join-Path $Root ('src/FluxKnowledge.Infrastructure.SqlServer/Persistence/Migrations/'+$contract.Target+'.cs'))
    if((Get-FileHash -LiteralPath $path).Hash -cne $contract.UpSha256){throw 'vector-metadata-reviewed-up-sql-changed'}
    @{From=$contract.Baseline;To=$contract.Target;Path=$path;Sha256=$contract.UpSha256;MigrationFileSha256=(Get-FileHash -LiteralPath $migration).Hash}
}

function Get-VectorPublicationMetadataUpdatePlan {
    param($DatabaseState,[string]$ExpectedDatabaseIdentity,$Sql)
    $contract=Get-VectorPublicationMetadataMigrationContract
    $kind=Get-VectorPublicationMetadataStateKind $DatabaseState $ExpectedDatabaseIdentity
    if(!$DatabaseState.ResolvesDbo -or ($kind -ceq 'Old' -and !$DatabaseState.CanAlter)){throw 'vector-metadata-ddl-identity-or-permission-invalid'}
    if($Sql.Sha256 -cne $contract.UpSha256){throw 'vector-metadata-reviewed-up-sql-changed'}
    [ordered]@{baseline=$contract.Baseline;target=$contract.Target;database_identity=$DatabaseState.Identity;
        current_history=@($DatabaseState.History);prior_history_sha256=$contract.PriorHistorySha256;
        state=$kind;already_applied=($kind -ceq 'New');ddl=$(if($kind -ceq 'New'){'none'}else{'one additive publication metadata index and migration history row'});
        generated_up_sha256=$contract.UpSha256;migration_timeout_seconds=$contract.TimeoutSeconds;
        rollback='no Down or predecessor start; retain exact old/new schema, payloads and hold for typed stopped recovery';
        resume='same commit and bound payloads; Old creates a linked attempt; New performs zero DDL'}
}

function Assert-VectorPublicationMetadataStopped {
    param([hashtable]$State,[hashtable]$Binding)
    Assert-StoppedPoolRecoveryBaseline
    Assert-HybridDeploymentHoldOwner -Path $ValidationHoldPath -ReleaseId $State.ReleaseId
    $task=Get-RepositoryRecoveryTaskObservation
    if($task.Enabled -or $task.State -ceq 'Running' -or $task.IdentityHash -cne $Binding.TaskIdentityHash -or
        $task.LauncherSha256 -cne $Binding.LauncherSha256){throw 'vector-metadata-stopped-task-binding-changed'}
    Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
    Assert-DeploymentSourceJournalCliWritersStopped
    foreach($pair in @(@{Path=(Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json');Hash=$Binding.ConfigurationSha256},
        @{Path=(Join-Path (Split-Path -Parent $InteractiveHostRoot) 'appsettings.Production.json');Hash=$Binding.CompanionConfigurationSha256})){
        if((Get-FileHash -LiteralPath (Assert-SegmentedUpdatePath $pair.Path)).Hash -cne $pair.Hash){throw 'vector-metadata-configuration-changed'}
    }
    foreach($payload in $Binding.CandidatePayloads){
        $original=@($Binding.OriginalPayloads|Where-Object Role -CEQ $payload.Role)[0]
        $hash=Get-HybridPayloadFingerprint (Assert-SegmentedUpdatePath $payload.Root)
        if($hash -cnotin @($payload.Sha256,$original.Sha256)){throw 'vector-metadata-installed-payload-unrecognised'}
    }
    foreach($connection in @((Get-DeploymentSqlConnectionString),(Get-RepositoryRecoveryCompanionConnectionString))){
        $null=Get-VectorPublicationMetadataStateKind (Get-VectorPublicationMetadataDatabaseState -ConnectionString $connection) $State.Identity
    }
}

function Invoke-VectorPublicationMetadataStoppedAttempt {
    param([hashtable]$State,[hashtable]$Binding,[string]$SqlPath)
    # The payload swap can stop again on failure. A fresh observation is safe;
    # replaying this release's migration intent is not.
    if($State.Attempted){
        $null=Confirm-VectorPublicationMetadataMigrationOutcome -State $State `
            -ReadState {Get-VectorPublicationMetadataDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)}
    } else {
        Invoke-VectorPublicationMetadataMigrationAttempt -State $State `
            -AssertStopped {Assert-VectorPublicationMetadataStopped $State $Binding} `
            -ReadState {Get-VectorPublicationMetadataDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)} `
            -RunUp {Invoke-VectorPublicationMetadataMigrationSql -ConnectionString (Get-DeploymentSqlConnectionString) `
                -SqlPath $SqlPath -ExpectedDatabaseIdentity $State.Identity}
    }
}

function Invoke-VectorPublicationMetadataPreparation {
    param([hashtable]$State,[hashtable]$Binding,[string]$SqlPath)
    $task=Get-ScheduledTask -TaskName $InteractiveHostTaskName -ErrorAction Stop
    if($task.Settings.Enabled){Disable-ScheduledTask -TaskName $InteractiveHostTaskName -ErrorAction Stop|Out-Null}
    Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
    Stop-HybridIisAfterGpuDrain
    [void](New-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $State.ReleaseId)
    $deploymentValidation.HoldCreated=$true
    if($null -eq $deploymentValidation.Baseline){$deploymentValidation.Baseline=Get-RetainedPipelineStateBaseline}
    Invoke-VectorPublicationMetadataStoppedAttempt $State $Binding $SqlPath
}

function Assert-CanonicalPath {
    param(
        [Parameter(Mandatory)]
        [string]$RequestedPath,
        [Parameter(Mandatory)]
        [string]$ExpectedPath,
        [Parameter(Mandatory)]
        [string]$Message
    )

    try {
        $canonicalRequestedPath = [IO.Path]::GetFullPath($RequestedPath).TrimEnd(
            [IO.Path]::DirectorySeparatorChar,
            [IO.Path]::AltDirectorySeparatorChar)
    }
    catch {
        throw $Message
    }

    if (-not [string]::Equals($canonicalRequestedPath, $ExpectedPath, [StringComparison]::OrdinalIgnoreCase)) {
        throw $Message
    }
}

function Wait-IisAppPoolState {
    param(
        [Parameter(Mandatory)]
        [string]$Name,
        [Parameter(Mandatory)]
        [ValidateSet("Started", "Stopped")]
        [string]$ExpectedState,
        [Parameter(Mandatory)]
        [int]$TimeoutSeconds
    )

    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        if ((Get-WebAppPoolState -Name $Name).Value -eq $ExpectedState) {
            return
        }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)

    throw "IIS application pool $Name did not reach $ExpectedState within $TimeoutSeconds seconds."
}

function Test-ApplicationPayload {
    param([Parameter(Mandatory)][string]$Path)

    foreach ($requiredFile in @("FluxKnowledge.Web.dll", "FluxKnowledge.Web.runtimeconfig.json", "web.config")) {
        if (-not (Test-Path -LiteralPath (Join-Path $Path $requiredFile) -PathType Leaf)) {
            throw "The staged application payload is missing $requiredFile."
        }
    }
}

function Assert-ApplicationPayloadReadAccess {
    param([Parameter(Mandatory)][string]$Path)

    $requiredRights = [int][Security.AccessControl.FileSystemRights]::ReadAndExecute
    foreach ($payloadPath in @($Path, (Join-Path $Path "web.config"))) {
        $rules = @((Get-Acl -LiteralPath $payloadPath -ErrorAction Stop).Access | Where-Object {
            $_.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow -and
            $_.IdentityReference.Value -ieq "IIS APPPOOL\FluxKnowledge" -and
            (([int]$_.FileSystemRights -band $requiredRights) -eq $requiredRights)
        })
        if ($rules.Count -lt 1) {
            throw "The activated application payload does not grant IIS APPPOOL\FluxKnowledge read and execute access: $payloadPath"
        }
    }
}

function Invoke-CandidatePayloadActivation {
    param(
        [Parameter(Mandatory)]
        [string]$CandidateRoot,
        [Parameter(Mandatory)]
        [string]$ApplicationRoot
    )

    Ensure-SourceVerificationReaderFile
    New-Item -ItemType Directory -Path $ApplicationRoot -ErrorAction Stop | Out-Null
    Assert-NotReparsePoint `
        -Path $ApplicationRoot `
        -Message "The activated application payload root cannot be a reparse point."
    $robocopyOutput = @(& robocopy $CandidateRoot $ApplicationRoot /E /COPY:DAT /DCOPY:DAT /XJ /R:0 /W:0 /NFL /NDL /NP 2>&1)
    $robocopyExitCode = $LASTEXITCODE
    if ($robocopyExitCode -gt 7) {
        throw "Copying the staged application payload into the live root failed with robocopy exit code $robocopyExitCode."
    }
    Test-ApplicationPayload -Path $ApplicationRoot
    Assert-ApplicationPayloadReadAccess -Path $ApplicationRoot
}

function Test-InteractiveHostPayload {
    param([Parameter(Mandatory)][string]$Path)

    foreach ($requiredFile in @("FluxKnowledge.OutlookHost.exe", "FluxKnowledge.OutlookHost.runtimeconfig.json", "run-outlook-host.ps1")) {
        if (-not (Test-Path -LiteralPath (Join-Path $Path $requiredFile) -PathType Leaf)) {
            throw "The staged interactive-host payload is missing $requiredFile."
        }
    }
}

function Publish-InteractiveHostCandidate {
    param(
        [Parameter(Mandatory)][string]$SourceRoot,
        [Parameter(Mandatory)][string]$CandidateRoot
    )

    $project = Join-Path $SourceRoot "src\FluxKnowledge.OutlookHost\FluxKnowledge.OutlookHost.csproj"
    & dotnet publish $project -c Release --no-restore --nologo -o $CandidateRoot
    if ($LASTEXITCODE -ne 0) {
        throw "Publishing the interactive-host candidate failed."
    }
    Copy-Item -LiteralPath (Join-Path $SourceRoot "scripts\deploy\run-outlook-host.ps1") `
        -Destination (Join-Path $CandidateRoot "run-outlook-host.ps1") -Force
    Test-InteractiveHostPayload -Path $CandidateRoot
}

function Wait-InteractiveHostStopped {
    param(
        [Parameter(Mandatory)][string]$TaskName,
        [Parameter(Mandatory)][int]$TimeoutSeconds
    )

    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        $task = Get-ScheduledTask -TaskName $TaskName -ErrorAction Stop
        if ($task.State -ne 'Running' -and
            @(Get-Process -Name "FluxKnowledge.OutlookHost" -ErrorAction SilentlyContinue).Count -eq 0) {
            return
        }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "The interactive host did not stop within $TimeoutSeconds seconds."
}

function Copy-InteractiveHostPayload {
    param(
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Destination
    )

    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    $output = @(& robocopy $Source $Destination /MIR /COPY:DAT /DCOPY:DAT /XJ /R:0 /W:0 /NFL /NDL /NP 2>&1)
    if ($LASTEXITCODE -gt 7) {
        throw "Copying the interactive-host payload failed with robocopy exit code $LASTEXITCODE."
    }
    Test-InteractiveHostPayload -Path $Destination
}

function Restore-InteractiveHostPayload {
    param(
        [Parameter(Mandatory)][string]$PreviousRoot,
        [Parameter(Mandatory)][string]$LiveRoot
    )

    Copy-InteractiveHostPayload -Source $PreviousRoot -Destination $LiveRoot
}

function Invoke-RequiredLoopbackProbes {
    param(
        [Parameter(Mandatory)]
        [string]$Origin,
        [Parameter(Mandatory)]
        [int]$TimeoutSeconds,
        [ValidateRange(0, 900)][int]$ReadinessBudgetSeconds = 0
    )

    foreach ($path in @("/health/live", "/health/ready", "/api/index-health")) {
        if ($path -eq '/health/ready') {
            # SQL/index startup validation runs asynchronously. Wait for readiness,
            # but never accept 503 or restart the original deadline per request.
            $total=if($ReadinessBudgetSeconds -gt 0){$ReadinessBudgetSeconds}else{$TimeoutSeconds}
            $deadline = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds($total))
            try {
                while ($true) {
                    $deadline.Token.ThrowIfCancellationRequested()
                    $response = $null
                    try {
                        $response = Invoke-FixedLoopbackProbe -Uri "$Origin$path" -TimeoutSeconds $TimeoutSeconds `
                            -CancellationToken $deadline.Token
                        $deadline.Token.ThrowIfCancellationRequested()
                        break
                    }
                    catch {
                        if ($_.Exception.Message -cne 'The fixed-loopback endpoint returned HTTP 503; exact HTTP 200 is required.') {
                            throw
                        }
                    }
                    finally {
                        if ($null -ne $response) { $response.Dispose() }
                    }
                    [void]$deadline.Token.WaitHandle.WaitOne(500)
                }
            }
            finally { $deadline.Dispose() }
            continue
        }
        $response = Invoke-FixedLoopbackProbe -Uri "$Origin$path" -TimeoutSeconds $TimeoutSeconds
        $response.Dispose()
    }
}

function Invoke-ScopedReadinessRemediationProbes {
    param(
        [Parameter(Mandatory)]
        [string]$Origin,
        [Parameter(Mandatory)]
        [int]$TimeoutSeconds,
        [switch]$AfterHoldRelease
    )

    foreach ($path in @("/health/live", "/api/index-health")) {
        $response = Invoke-FixedLoopbackProbe -Uri "$Origin$path" -TimeoutSeconds $TimeoutSeconds
        $response.Dispose()
    }

    $readinessWasUnavailable = $false
    try {
        $response = Invoke-FixedLoopbackProbe -Uri "$Origin/health/ready" -TimeoutSeconds $TimeoutSeconds
        $response.Dispose()
    }
    catch {
        if ($_.Exception.Message -ceq "The fixed-loopback endpoint returned HTTP 503; exact HTTP 200 is required.") {
            $readinessWasUnavailable = $true
        }
        else {
            throw
        }
    }
    if (-not $readinessWasUnavailable -and -not $AfterHoldRelease) {
        throw "Scoped readiness remediation requires readiness to return exact HTTP 503."
    }
    return $(if ($readinessWasUnavailable) { 'pending' } else { 'ready' })
}

function New-DeploymentValidationHold {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$ReleaseId
    )

    $runtimeRoot = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $runtimeRoot -PathType Container)) {
        throw "The deployment-validation runtime root is missing."
    }
    Assert-NotReparsePoint -Path $runtimeRoot -Message "The deployment-validation runtime root cannot be a reparse point."
    $payload = [Text.Encoding]::UTF8.GetBytes(($ReleaseId | ConvertTo-Json -Compress))
    try {
        $stream = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::Read)
    }
    catch [IO.IOException] {
        Assert-NotReparsePoint `
            -Path $Path `
            -Message "The deployment-validation hold cannot be a reparse point."
        $expected = $ReleaseId | ConvertTo-Json -Compress
        $actual = [IO.File]::ReadAllText($Path, [Text.Encoding]::UTF8)
        if ([string]::Equals($actual, $expected, [StringComparison]::Ordinal)) {
            return $false
        }
        throw "A deployment-validation hold already exists; inspect and remove it through the recovery procedure before retrying."
    }
    try {
        $stream.Write($payload, 0, $payload.Length)
        $stream.Flush($true)
    }
    finally {
        $stream.Dispose()
    }
    return $true
}

function Remove-DeploymentValidationHold {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$ReleaseId,
        [switch]$RequireOwned
    )

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        if ($RequireOwned) { throw 'typed-release-owned-hold-missing' }
        return
    }
    $expected = $ReleaseId | ConvertTo-Json -Compress
    $actual = [IO.File]::ReadAllText($Path, [Text.Encoding]::UTF8)
    if (-not [string]::Equals($actual, $expected, [StringComparison]::Ordinal)) {
        throw "The deployment-validation hold is not owned by this release."
    }
    Invoke-DeploymentIndexAdmission -Action {
        if ($RequireOwned) {
            Assert-HybridDeploymentHoldOwner -Path $Path -ReleaseId $ReleaseId
            if ([IO.File]::ReadAllText($Path,[Text.Encoding]::UTF8) -cne $expected) { throw 'typed-release-owned-hold-changed' }
        }
        Remove-Item -LiteralPath $Path -Force -ErrorAction Stop
    }
    if ($RequireOwned) { [pscustomobject]@{Path=$Path;ReleaseId=$ReleaseId} }
}

function ConvertTo-DeploymentValidationConnectionString {
    param([Parameter(Mandatory)][string]$ConnectionString)

    $normalised = [regex]::Replace(
        $ConnectionString,
        '(?i)(^|;)\s*Trust Server Certificate\s*=',
        '$1TrustServerCertificate=')
    return [regex]::Replace(
        $normalised,
        '(?i)(^|;)\s*Connect Retry Count\s*=',
        '$1ConnectRetryCount=')
}

function Get-DeploymentSqlConnectionString {
    $configurationPath = "$CanonicalLiveRoot\Config\appsettings.Production.json"
    if (-not (Test-Path -LiteralPath $configurationPath -PathType Leaf)) {
        throw "The production configuration required for SQL deployment validation is missing."
    }
    $configuration = Get-Content -LiteralPath $configurationPath -Raw | ConvertFrom-Json
    $connectionString = $configuration.ConnectionStrings.FluxKnowledge
    if ([string]::IsNullOrWhiteSpace($connectionString)) {
        throw "The production connection string required for SQL deployment validation is missing."
    }
    return ConvertTo-DeploymentValidationConnectionString -ConnectionString $connectionString
}

function Invoke-DeploymentIndexAdmission {
    param([Parameter(Mandatory)][scriptblock]$Action, [string[]]$Roles = @('Web','OutlookHost'))
    $configuration = Get-Content -LiteralPath "$CanonicalLiveRoot\Config\appsettings.Production.json" -Raw | ConvertFrom-Json -AsHashtable
    $mode = if ($configuration.ContainsKey('IndexPublication') -and $configuration.IndexPublication.ContainsKey('Mode')) { $configuration.IndexPublication.Mode } else { 'Legacy' }
    $payloads = @($Roles | ForEach-Object { @{Role=$_; Root=$(if ($_ -ceq 'Web') { $CanonicalDeployRoot } else { $InteractiveHostRoot })} })
    $sourceJournalGuardedAction = $Action
    Invoke-IndexFormatAdmission -ConnectionString (Get-DeploymentSqlConnectionString) -Payloads $payloads `
        -ReadPayloadFingerprint { param($root) Get-HybridPayloadFingerprint -Path $root } `
        -ReviewedLegacyPayloads $ReviewedLegacyIndexPayloads -WebIndexMode $mode `
        -Action { Invoke-DeploymentSourceJournalAdmission -Action $sourceJournalGuardedAction }
}

function Get-DeploymentSourceJournalBoundary {
    $database=Get-SourceJournalDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)
    $intent=Get-SourceJournalHeldMigrationIntent -HoldPath $ValidationHoldPath -RecoveryRoot $IncrementalRecoveryRoot `
        -ExpectedDatabaseIdentity $database.Identity
    $contract=Get-SourceJournalMigrationContract
    $feature=@($database.History|Where-Object {$_ -cin $contract.Migrations}).Count -gt 0 -or
        $database.SchemaSha256 -cne $contract.BaselineSchemaSha256
    $settings=ConvertFrom-UniqueConfigurationJson (Get-SourceAccessConfigurationBytes (Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json'))
    $configured=$false
    if($settings.Contains('SourceJournal')){
        if($settings.SourceJournal -isnot [Collections.IDictionary]){throw 'journal-schema-configuration-invalid'}
        foreach($key in @('Enabled','SealingEnabled')){
            if($settings.SourceJournal.Contains($key)){
                if($settings.SourceJournal[$key] -isnot [bool]){throw 'journal-schema-configuration-invalid'}
                $configured=$configured -or $settings.SourceJournal[$key]
            }
        }
    }
    $attempt=$null -ne $sourceJournalMigrationState -and ($sourceJournalMigrationState.Attempted -or
        (Test-Path -LiteralPath $sourceJournalMigrationState.IntentPath))
    $helperRecovery=($null -ne $sourceJournalHelperState -and $sourceJournalHelperState.Attempted -and
        !$sourceJournalHelperState.Completed -and !$sourceJournalHelperState.RollbackVerified) -or
        (Test-SourceJournalHeldHelperRecovery -HoldPath $ValidationHoldPath -InstallRoot $SourceJournalHelperRoot)
    @{Database=$database;IntentPath=$intent;Configured=$configured;HelperRecoveryRequired=$helperRecovery;
        Protected=($feature -or $configured -or !!$intent -or $attempt -or $helperRecovery)}
}

function Get-DeploymentSourceJournalPayloads {
    @(@{Role='Web';Root=$CanonicalDeployRoot},@{Role='Cli';Root=(Join-Path $SourceJournalHelperRoot 'payload')},
        @{Role='OutlookHost';Root=$InteractiveHostRoot})
}

function Assert-DeploymentSourceJournalLegacyMigrationAllowed {
    if ((Get-DeploymentSourceJournalBoundary).Protected) {
        throw 'journal-schema-legacy-migration-or-down-forbidden-retain-hold'
    }
}

function Assert-DeploymentSourceJournalPredecessorRestorationAllowed {
    if (Get-Variable -Name stoppedRecoveryBinding -Scope Script -ValueOnly -ErrorAction SilentlyContinue) {
        throw 'stopped-release-forward-recovery-required-retain-candidate-set-and-hold'
    }
    if ($null -ne $deploymentValidation -and $deploymentValidation.ContainsKey('JournalRecoveryRequired') -and
        $deploymentValidation.JournalRecoveryRequired) {
        throw 'journal-schema-predecessor-restoration-forbidden-retain-candidate-set-and-hold'
    }
    try {
        if ((Get-DeploymentSourceJournalBoundary).Protected) {
            throw 'journal-schema-predecessor-restoration-forbidden-retain-candidate-set-and-hold'
        }
    }
    catch {
        if ($null -ne $deploymentValidation) { $deploymentValidation.JournalRecoveryRequired = $true }
        throw
    }
}

function Invoke-DeploymentSourceJournalAdmission {
    param([Parameter(Mandatory)][scriptblock]$Action, [hashtable[]]$CandidatePayloads = @())
    $boundary=Get-DeploymentSourceJournalBoundary
    if(!$boundary.Protected){
        if($CandidatePayloads.Count -gt 0){throw 'journal-routine-release-protection-changed'}
        &$Action
        return
    }
    if($boundary.HelperRecoveryRequired){
        # Matching schema and payloads cannot confirm an interrupted helper
        # upgrade. Only the explicit feature-off path, after bound stopped
        # reader retirement, may proceed without recovering helper transport.
        if(!$DisableIncrementalSourceScanning -or $boundary.Configured -or !$sourceJournalRelease.RetirementConfirmed -or
            $null -eq $sourceJournalChange -or $sourceJournalChange.Enabled -cne $false){
            throw 'journal-helper-recovery-required-before-activation-or-release'
        }
        Assert-SourceAccessConfigurationChange -Change $sourceJournalChange
    }
    $current=if($CandidatePayloads.Count -gt 0){$CandidatePayloads}else{@(Get-DeploymentSourceJournalPayloads)}
    $reviewed=@(foreach($payload in $current){
        $matches=@($ReviewedSourceJournalPayloads|Where-Object {$_ -cmatch ('^'+$payload.Role+'=')})
        if($matches.Count -ne 1){throw 'journal-schema-reviewed-installed-payloads-required'}
        @{Role=$payload.Role;Root=$payload.Root;Sha256=$matches[0].Split('=')[1]}
    })
    if($ReviewedSourceJournalPayloads.Count -ne 3){throw 'journal-schema-complete-reviewed-installed-set-required'}
    Invoke-SourceJournalApplicationAdmission -ReadState {Get-SourceJournalDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)} `
        -ExpectedDatabaseIdentity $ExpectedSourceJournalDatabaseIdentity -ReviewedPayloads $reviewed -CurrentPayloads $current `
        -MigrationState $sourceJournalMigrationState -IntentPath $boundary.IntentPath -RequireFeatureSchema `
        -ReadPayloadFingerprint {param($root) Get-HybridPayloadFingerprint -Path $root} -Action $Action
}

function Start-IndexCompatibleWebAppPool {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Name,[string]$RequiredHoldReleaseId='')
    Invoke-DeploymentIndexAdmission -Roles @('Web') -Action {
        if (!$RequiredHoldReleaseId) { Start-WebAppPool -Name $Name; return }
        $hold=[IO.File]::Open($ValidationHoldPath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        try {
            Assert-HybridDeploymentHoldOwner -Path $ValidationHoldPath -ReleaseId $RequiredHoldReleaseId
            if ([IO.File]::ReadAllText($ValidationHoldPath,[Text.Encoding]::UTF8) -cne ($RequiredHoldReleaseId | ConvertTo-Json -Compress)) {
                throw 'typed-start-owned-hold-changed'
            }
            Start-WebAppPool -Name $Name
        } finally { $hold.Dispose() }
    }
}

function Enable-IndexCompatibleOutlookTask {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$TaskName, [ValidateSet('\')][string]$TaskPath = '\',
        $ReleasedHold=$null,[string]$ExpectedReleaseId='')
    Invoke-DeploymentIndexAdmission -Roles @('OutlookHost') -Action {
        if ($ExpectedReleaseId) {
            if (!$ReleasedHold -or $ReleasedHold.ReleaseId -cne $ExpectedReleaseId -or $ReleasedHold.Path -cne $ValidationHoldPath) {
                throw 'typed-companion-owned-release-required'
            }
            $parent=Split-Path -Parent $ValidationHoldPath
            if (@([IO.Directory]::EnumerateFileSystemEntries($parent,(Split-Path -Leaf $ValidationHoldPath))).Count) {
                throw 'typed-companion-deployment-hold-present'
            }
        }
        Enable-ScheduledTask -TaskName $TaskName -TaskPath $TaskPath -ErrorAction Stop
    }
}

function Assert-ReviewedLegacyIndexBinding {
    param([Parameter(Mandatory)][System.Collections.IDictionary]$Binding)
    $saved = if ($Binding.Contains('ReviewedLegacyIndexPayloads')) { @($Binding.ReviewedLegacyIndexPayloads) } else { @() }
    if (($saved -join '|') -cne ($ReviewedLegacyIndexPayloads -join '|')) { throw 'index-admission-reviewed-legacy-binding-changed' }
}

function Get-DeploymentIndexAdmissionPlan {
    $bindings = @()
    if ($InspectIndexAdmissionPayloads) {
        foreach ($payload in @(@{Role='Web';Root=$CanonicalDeployRoot},@{Role='OutlookHost';Root=$InteractiveHostRoot})) {
            if (Test-Path -LiteralPath $payload.Root -PathType Container) {
                $bindings += Get-IndexEntryBinding -Role $payload.Role -Root $payload.Root `
                    -ReadPayloadFingerprint { param($root) Get-HybridPayloadFingerprint -Path $root } -ReviewedLegacyPayloads $ReviewedLegacyIndexPayloads
            }
        }
    }
    return @{ CurrentPayloads=$bindings; ReviewedLegacyIndexPayloads=@($ReviewedLegacyIndexPayloads);
        PayloadInspectionPerformed=[bool]$InspectIndexAdmissionPayloads;
        Inspection='PlanOnly -InspectIndexAdmissionPayloads reads the current payload identities for operational review';
        RequiredFormat='read from SQL inside both fences immediately before each action';
        UnknownLegacy='requires exact reviewed Role=SHA256 assertion; v1 only' }
}

function Get-AppliedMigrationIds {
    $connection = [System.Data.SqlClient.SqlConnection]::new((Get-DeploymentSqlConnectionString))
    try {
        $connection.Open()
        $permission = $connection.CreateCommand()
        try {
            $permission.CommandText = "SELECT HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER');"
            if ($permission.ExecuteScalar() -ne 1) {
                throw "The production SQL principal lacks ALTER permission required for the reviewed source-deletion migration."
            }
        }
        finally {
            $permission.Dispose()
        }
        $command = $connection.CreateCommand()
        try {
            $command.CommandText = "SELECT [MigrationId] FROM [dbo].[__EFMigrationsHistory] ORDER BY [MigrationId];"
            $reader = $command.ExecuteReader()
            try {
                $ids = [System.Collections.Generic.List[string]]::new()
                while ($reader.Read()) { $ids.Add($reader.GetString(0)) }
                return @($ids)
            }
            finally { $reader.Dispose() }
        }
        finally { $command.Dispose() }
    }
    finally { $connection.Dispose() }
}

function Assert-SourceDeletionMigrationBaseline {
    param([Parameter(Mandatory)][string[]]$AppliedMigrationIds)

    if ($AppliedMigrationIds.Count -eq 0 -or $AppliedMigrationIds[-1] -cne $SourceDeletionMigrationBaseline -or
        $AppliedMigrationIds -contains $SourceDeletionMigrationTarget) {
        throw "The production migration history is not at the reviewed source-deletion baseline."
    }
}

function New-SourceDeletionMigrationScript {
    param(
        [Parameter(Mandatory)][string]$SourceRoot,
        [Parameter(Mandatory)][ValidateSet("up", "down")][string]$Direction,
        [Parameter(Mandatory)][string]$OutputPath
    )

    $project = Join-Path $SourceRoot "src\FluxKnowledge.Infrastructure.SqlServer\FluxKnowledge.Infrastructure.SqlServer.csproj"
    $startup = Join-Path $SourceRoot "src\FluxKnowledge.Web\FluxKnowledge.Web.csproj"
    $from = if ($Direction -ceq "up") { $SourceDeletionMigrationBaseline } else { $SourceDeletionMigrationTarget }
    $to = if ($Direction -ceq "up") { $SourceDeletionMigrationTarget } else { $SourceDeletionMigrationBaseline }
    & dotnet ef migrations script $from $to --configuration Release --project $project --startup-project $startup --no-build --output $OutputPath
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $OutputPath -PathType Leaf)) {
        throw "Generating the reviewed source-deletion migration script failed."
    }
    $hash = (Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256).Hash
    if ($Direction -ceq "up" -and $hash -cne $SourceDeletionMigrationScriptSha256) {
        throw "The generated source-deletion migration script does not match the reviewed SHA-256."
    }
    return [pscustomobject]@{ From = $from; To = $to; Path = $OutputPath; Sha256 = $hash }
}

function New-SourceDeletionCleanupMigrationScript {
    param([Parameter(Mandatory)][string]$SourceRoot,[Parameter(Mandatory)][string]$OutputPath)
    $contract=Get-SourceDeletionCleanupMigrationContract
    & dotnet ef migrations script $contract.Baseline $contract.Target --configuration Release `
        --project (Join-Path $SourceRoot 'src/FluxKnowledge.Infrastructure.SqlServer/FluxKnowledge.Infrastructure.SqlServer.csproj') `
        --startup-project (Join-Path $SourceRoot 'src/FluxKnowledge.Web/FluxKnowledge.Web.csproj') --idempotent --no-build --output $OutputPath
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $OutputPath -PathType Leaf)) { throw 'Generating source deletion cleanup migration SQL failed.' }
    $hash=(Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256).Hash
    if ($hash -cne $contract.UpSha256) { throw 'Generated source deletion cleanup SQL differs from the reviewed SHA-256.' }
    [pscustomobject]@{ From=$contract.Baseline; To=$contract.Target; Path=$OutputPath; Sha256=$hash }
}

function Assert-SourceDeletionCleanupReleaseBinding {
    param([Parameter(Mandatory)][hashtable]$State)
    Assert-HybridDeploymentHoldOwner -Path $ValidationHoldPath -ReleaseId $State.Binding.ReleaseId
    $task=Get-RepositoryRecoveryTaskObservation
    if ($task.Enabled -or $task.State -ceq 'Running' -or $task.IdentityHash -cne $State.Binding.Task.IdentityHash -or
        $task.LauncherSha256 -cne $State.Binding.Task.LauncherSha256 -or
        (Get-FileHash -LiteralPath (Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json') -Algorithm SHA256).Hash -cne $State.Binding.ConfigurationSha256 -or
        (Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $InteractiveHostRoot) 'appsettings.Production.json') -Algorithm SHA256).Hash -cne $State.Binding.CompanionConfigurationSha256) {
        throw 'Source deletion deployment hold, task, launcher or configuration binding changed; hold retained.'
    }
}

function Assert-SourceDeletionCleanupCompanionDatabase {
    param([Parameter(Mandatory)]$Expected)
    $companion=Get-SourceDeletionCleanupDatabaseState -ConnectionString (Get-RepositoryRecoveryCompanionConnectionString)
    if ($companion.Identity -cne $Expected.Identity) { throw 'Source deletion deployment web and companion must target the same migrated database.' }
}

function Get-SourceDeletionCleanupCandidateDatabase {
    param([string]$Root,[bool]$MigrationMode,[scriptblock]$ReadState)
    $path=Join-Path $Root ("src/FluxKnowledge.Infrastructure.SqlServer/Persistence/Migrations/{0}.cs" -f (Get-SourceDeletionCleanupMigrationContract).Target)
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
        if ($MigrationMode) { throw 'The reviewed source deletion cleanup migration is missing from SourceRoot.' }
        return $null
    }
    $database=& $ReadState
    if ($MigrationMode) { Assert-SourceDeletionCleanupMigrationBaseline $database }
    else {
        $projectionContract=Get-SegmentedIndexMigrationContract
        $journalContract=Get-SourceJournalMigrationContract
        if(@($database.History|Where-Object {$_ -cin $journalContract.Migrations}).Count){
            if(!$database.SchemaValid){throw 'Source deletion cleanup schema is incomplete beneath the source journal migrations.'}
            $journal=Get-SourceJournalDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)
            $projection=Get-SegmentedIndexDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)
            Assert-SourceJournalComposedApplicationSchema -JournalState $journal -ProjectionState $projection
            if(!$database.PSObject.Properties['IncarnationIdentity'] -or !$database.IncarnationIdentity -or
                $journal.Identity -cne $database.IncarnationIdentity -or ($journal.History -join '|') -cne ($database.History -join '|')){
                throw 'Source journal schema changed during candidate admission.'
            }
        } elseif(@($database.History)[-1] -cin @($projectionContract.Migrations[-1],$projectionContract.CompatibleApplicationSuccessor)) {
            if(!$database.SchemaValid){throw 'Source deletion cleanup schema is incomplete beneath the index projection migrations.'}
            $projection=Get-SegmentedIndexDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)
            Assert-SegmentedIndexApplicationSchema $projection
            if(($projection.History -join '|') -cne ($database.History -join '|')) {throw 'Index projection schema changed during candidate admission.'}
        } else {Assert-SourceDeletionCleanupApplicationSchema $database}
    }
    $database
}

function Write-SourceDeletionAcceptanceReceipt {
    param([Parameter(Mandatory)][string]$Path,[Parameter(Mandatory)]$Value)
    if (![IO.Path]::IsPathFullyQualified($Path)) { throw 'Maintenance receipts require an absolute path.' }
    $absolute=[IO.Path]::GetFullPath($Path)
    foreach($protected in @((Join-Path $CanonicalLiveRoot 'Recovery'),(Join-Path $CanonicalLiveRoot 'Data/Index'))) {
        $boundary=[IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($protected))
        if($absolute.Equals($boundary,[StringComparison]::OrdinalIgnoreCase) -or
            $absolute.StartsWith($boundary+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) {
            throw 'Maintenance receipts must stay outside live Index and Recovery storage.'
        }
    }
    $parent=Split-Path -Parent $Path
    while ($parent) {
        Assert-NotReparsePoint -Path $parent -Message 'Maintenance receipt ancestor is unsafe.'
        $parent=Split-Path -Parent $parent
    }
    $bytes=[Text.UTF8Encoding]::new($false).GetBytes(($Value | ConvertTo-Json -Depth 20))
    $stream=[IO.FileStream]::new($Path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
    try { $stream.Write($bytes,0,$bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
}

function Read-SourceDeletionAcceptanceReceipt {
    param([Parameter(Mandatory)][string]$Path,[Parameter(Mandatory)][string]$ExpectedSha256)
    if ($ExpectedSha256 -cnotmatch '^[A-Fa-f0-9]{64}$') { throw 'Maintenance receipt requires its reviewed SHA-256.' }
    $candidate=$Path
    while ($candidate) {
        Assert-NotReparsePoint -Path $candidate -Message 'Maintenance receipt or ancestor is unsafe.'
        $candidate=Split-Path -Parent $candidate
    }
    Assert-NotReparsePoint -Path ($Path+'.prepared.json') -Message 'Maintenance preparation is unsafe.'
    $stream=[IO.FileStream]::new($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        $copy=[IO.MemoryStream]::new()
        try {
            $stream.CopyTo($copy); $bytes=$copy.ToArray()
            $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
            if ($hash -ine $ExpectedSha256) { throw 'Maintenance receipt SHA-256 changed.' }
            $receipt=[Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
        } finally { $copy.Dispose() }
    } finally { $stream.Dispose() }
    if ($receipt.Version -ne 1 -or $receipt.Purpose -cne 'source-deletion-coordinated-acceptance' -or
        $receipt.Phase -cne 'Stopped' -or !$receipt.ExitProof.VerifiedAtUtc -or
        $null -eq $receipt.ExitProof.ExitedIdentities -or $null -eq $receipt.Original.Task.Enabled -or
        (Get-FileHash -LiteralPath ($Path+'.prepared.json') -Algorithm SHA256).Hash -cne $receipt.PreparedSha256) {
        throw 'Maintenance stopped receipt is incomplete or its preparation changed.'
    }
    $receipt
}

function Get-SourceDeletionAcceptanceIisHash {
    $manager=New-IncrementalIisServerManager
    try {
        $site=$manager.Sites[$SiteName]; $pool=$manager.ApplicationPools[$SiteName]
        if ($null -eq $site -or $null -eq $pool -or [string]$site.State -cne 'Started') { throw 'Maintenance requires the canonical started site.' }
        $apps=@(foreach ($candidateSite in $manager.Sites) {
            foreach ($app in $candidateSite.Applications) {
                if ($app.ApplicationPoolName -ieq $SiteName) { [ordered]@{ Site=$candidateSite.Name; Path=$app.Path; Root=$app.VirtualDirectories['/'].PhysicalPath } }
            }
        })
        if ($apps.Count -ne 1 -or $apps[0].Site -cne $SiteName -or $apps[0].Path -cne '/') { throw 'Maintenance refuses a shared or changed application pool.' }
        Assert-CanonicalPath -RequestedPath $apps[0].Root -ExpectedPath $CanonicalDeployRoot -Message 'Maintenance application path changed.'
        $bindings=@($site.Bindings | ForEach-Object { $_.Protocol+'|'+$_.BindingInformation } | Sort-Object -CaseSensitive)
        if (@($bindings | Where-Object { $_ -ceq 'http|127.0.0.1:5137:' }).Count -ne 1) { throw 'Maintenance loopback binding changed.' }
        $settings=Get-IncrementalIisHostingSettings -Manager $manager
        $value=[ordered]@{ Site=$site.Name; SiteId=$site.Id; Applications=$apps; Bindings=$bindings;
            StartMode=$settings.StartMode; IdleTimeout=$settings.IdleTimeout; PreloadEnabled=$settings.PreloadEnabled; ModuleEnabled=$settings.ModuleEnabled }
        [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($value | ConvertTo-Json -Depth 8 -Compress))))
    } finally { $manager.Dispose() }
}

function Get-SourceDeletionAcceptanceBinding {
    $database=Get-SourceDeletionCleanupDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)
    Assert-SourceDeletionCleanupMigrationBaseline $database
    Assert-SourceDeletionCleanupCompanionDatabase -Expected $database
    [ordered]@{ IisSha256=(Get-SourceDeletionAcceptanceIisHash);
        WebPayloadSha256=(Get-HybridPayloadFingerprint $CanonicalDeployRoot);
        CompanionPayloadSha256=(Get-HybridPayloadFingerprint $InteractiveHostRoot);
        ConfigurationSha256=(Get-FileHash -LiteralPath (Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json') -Algorithm SHA256).Hash;
        CompanionConfigurationSha256=(Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $InteractiveHostRoot) 'appsettings.Production.json') -Algorithm SHA256).Hash;
        Task=(Get-RepositoryRecoveryTaskObservation); Database=$database }
}

function Assert-SourceDeletionAcceptanceCpuOwnerFree {
    Assert-NotReparsePoint -Path (Split-Path -Parent $CpuSearchOwnerPath) -Message 'Maintenance CPU owner directory is unsafe.'
    Assert-NotReparsePoint -Path $CpuSearchOwnerPath -Message 'Maintenance CPU owner path is missing or unsafe.'
    $owner=[IO.FileStream]::new($CpuSearchOwnerPath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::None)
    $owner.Dispose()
}

function Assert-SourceDeletionAcceptanceBinding {
    param([Parameter(Mandatory)]$Original,[switch]$RequireStopped)
    if (Test-Path -LiteralPath $ValidationHoldPath) { throw 'Maintenance refuses an existing deployment hold.' }
    $current=Get-SourceDeletionAcceptanceBinding
    foreach ($field in @('IisSha256','WebPayloadSha256','CompanionPayloadSha256','ConfigurationSha256','CompanionConfigurationSha256')) {
        if ($current.$field -cne $Original.$field) { throw "Maintenance binding changed: $field" }
    }
    Assert-SourceDeletionCleanupMigrationBaseline $current.Database
    if ($current.Task.IdentityHash -cne $Original.Task.IdentityHash -or $current.Task.LauncherSha256 -cne $Original.Task.LauncherSha256 -or
        $current.Database.Identity -cne $Original.Database.Identity -or $current.Database.LegacySha256 -cne $Original.Database.LegacySha256 -or
        ![string]::Equals(($current.Database.History -join "`n"),($Original.Database.History -join "`n"),[StringComparison]::Ordinal)) { throw 'Maintenance task, launcher, database or deletion state changed.' }
    if ($RequireStopped) {
        Assert-StoppedPoolRecoveryBaseline
        if ($current.Task.Enabled -or $current.Task.State -ceq 'Running') { throw 'Maintenance companion execution fence changed.' }
        Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
        Assert-SourceDeletionAcceptanceCpuOwnerFree
    }
    elseif ($current.Task.Enabled -ne $Original.Task.Enabled) { throw 'Maintenance original task policy changed before entry.' }
}

function Assert-SourceDeletionAcceptanceMaintenance {
    param([Parameter(Mandatory)][string]$ReceiptPath,[Parameter(Mandatory)][string]$ExpectedSha256)
    $receipt=Read-SourceDeletionAcceptanceReceipt -Path $ReceiptPath -ExpectedSha256 $ExpectedSha256
    Assert-SourceDeletionAcceptanceBinding -Original $receipt.Original -RequireStopped
    $receipt
}

function Get-SourceDeletionCleanupOriginalTask {
    param($Maintenance=$null)
    if ($null -ne $Maintenance) { return $Maintenance.Original.Task }
    Get-RepositoryRecoveryTaskObservation
}

function Enter-SourceDeletionAcceptanceMaintenance {
    param([Parameter(Mandatory)][string]$ReceiptPath,[Parameter(Mandatory)]$Original,
        [Parameter(Mandatory)][string]$ImplementationSha256)
    if (Test-Path -LiteralPath $ReceiptPath) { throw 'Maintenance stopped receipt already exists; do not repeat entry.' }
    Assert-SourceDeletionAcceptanceBinding -Original $Original
    Write-SourceDeletionAcceptanceReceipt -Path ($ReceiptPath+'.prepared.json') -Value ([ordered]@{
        Version=1; Purpose='source-deletion-coordinated-acceptance'; Phase='Prepared'; RecordedAtUtc=[DateTime]::UtcNow.ToString('O');
        ImplementationSha256=$ImplementationSha256; Original=$Original })
    # No schema/payload/configuration change or persistent hold at this boundary.
    # Failure preserves the original policy receipt and never restarts automatically.
    if ($Original.Task.Enabled) { Disable-ScheduledTask -TaskName $InteractiveHostTaskName -TaskPath '\' -ErrorAction Stop | Out-Null }
    Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
    $exitProof=Stop-HybridIisAfterGpuDrain -PassThru
    Assert-SourceDeletionAcceptanceBinding -Original $Original -RequireStopped
    Write-SourceDeletionAcceptanceReceipt -Path $ReceiptPath -Value ([ordered]@{
        Version=1; Purpose='source-deletion-coordinated-acceptance'; Phase='Stopped'; RecordedAtUtc=[DateTime]::UtcNow.ToString('O');
        ImplementationSha256=$ImplementationSha256; Original=$Original; ExitProof=$exitProof;
        PreparedSha256=(Get-FileHash -LiteralPath ($ReceiptPath+'.prepared.json') -Algorithm SHA256).Hash })
    [ordered]@{ ok=$true; mode='acceptance-maintenance'; pool='Stopped'; task='Disabled'; receipt=$ReceiptPath;
        Sha256=(Get-FileHash -LiteralPath $ReceiptPath -Algorithm SHA256).Hash; schema_changed=$false; payloads_changed=$false;
        failure_recovery='remain stopped; specific reviewed recovery approval required' }
}

function Get-SourceDeletionMaintenanceImplementationHash {
    param([string]$Root=$PSScriptRoot)
    $files=@('update-native-iis-incremental.ps1','loopback-deployment-safety.ps1','incremental-iis-payload-swap.psm1',
        'incremental-corpus-fulltext-migration.psm1','incremental-code-disclosure-migration.psm1','incremental-source-deletion-cleanup-migration.psm1',
        'source-deletion-cleanup-schema-contract.sql','incremental-hybrid-passage-rebuild.psm1',
        'incremental-repository-recovery-migration.psm1','repository-recovery-row-stream.cs','incremental-repository-recovery-release.psm1')
    $identity=@(foreach ($file in $files) { $file+'|'+(Get-FileHash -LiteralPath (Join-Path $Root $file) -Algorithm SHA256).Hash }) -join "`n"
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($identity)))
}

function Get-CorpusFullTextDatabaseState {
    $history = @(Get-AppliedMigrationIds)
    $connection = [System.Data.SqlClient.SqlConnection]::new((Get-DeploymentSqlConnectionString))
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        try {
            $command.CommandText = @"
SELECT CONVERT(int, SERVERPROPERTY('IsFullTextInstalled')),
 CASE WHEN EXISTS (SELECT 1 FROM sys.fulltext_catalogs WHERE name=N'FluxKnowledge') THEN 1 ELSE 0 END,
 CASE WHEN EXISTS (
   SELECT 1 FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
   JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
   WHERE i.object_id=OBJECT_ID(N'dbo.TextChunks') AND i.name=N'PK_TextChunks' AND i.is_unique=1
     AND i.is_disabled=0 AND c.name=N'Id' AND c.system_type_id=127 AND c.is_nullable=0
     AND ic.key_ordinal=1 AND (SELECT COUNT(*) FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id)=1
 ) THEN 1 ELSE 0 END,
 CASE WHEN EXISTS (SELECT 1 FROM sys.fulltext_indexes WHERE object_id=OBJECT_ID(N'dbo.TextChunks')) THEN 1 ELSE 0 END,
 CASE WHEN EXISTS (
   SELECT 1 FROM sys.fulltext_indexes f
   JOIN sys.fulltext_catalogs fc ON fc.fulltext_catalog_id=f.fulltext_catalog_id
   JOIN sys.indexes i ON i.object_id=f.object_id AND i.index_id=f.unique_index_id
   JOIN sys.fulltext_index_columns c ON c.object_id=f.object_id
   WHERE f.object_id=OBJECT_ID(N'dbo.TextChunks') AND fc.name=N'FluxKnowledge' AND i.name=N'PK_TextChunks'
     AND f.is_enabled=1 AND f.change_tracking_state_desc=N'AUTO'
     AND c.column_id=COLUMNPROPERTY(f.object_id,N'Content','ColumnId') AND c.language_id=1033
     AND (SELECT COUNT(*) FROM sys.fulltext_index_columns x WHERE x.object_id=f.object_id)=1
 ) THEN 1 ELSE 0 END;
"@
            $reader = $command.ExecuteReader()
            try {
                if (!$reader.Read()) { throw 'Full-Text preflight returned no state.' }
                return [pscustomobject]@{
                    History=$history; FullTextInstalled=($reader.GetInt32(0) -eq 1)
                    CataloguePresent=($reader.GetInt32(1) -eq 1); KeyPresent=($reader.GetInt32(2) -eq 1)
                    IndexPresent=($reader.GetInt32(3) -eq 1); IndexValid=($reader.GetInt32(4) -eq 1)
                }
            } finally { $reader.Dispose() }
        } finally { $command.Dispose() }
    } finally { $connection.Dispose() }
}

function New-CorpusFullTextMigrationScript {
    param([string]$SourceRoot, [ValidateSet('up','down')][string]$Direction, [string]$OutputPath)
    $contract = Get-CorpusFullTextMigrationContract
    $from = if ($Direction -ceq 'up') { $contract.Baseline } else { $contract.Target }
    $to = if ($Direction -ceq 'up') { $contract.Target } else { $contract.Baseline }
    $project = Join-Path $SourceRoot 'src/FluxKnowledge.Infrastructure.SqlServer/FluxKnowledge.Infrastructure.SqlServer.csproj'
    $startup = Join-Path $SourceRoot 'src/FluxKnowledge.Web/FluxKnowledge.Web.csproj'
    & dotnet ef migrations script $from $to --configuration Release --project $project --startup-project $startup --no-build --output $OutputPath | Out-Host
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $OutputPath -PathType Leaf)) { throw 'Generating Corpus Full-Text migration SQL failed.' }
    $hash = (Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256).Hash
    $expected = if ($Direction -ceq 'up') { $contract.UpSha256 } else { $contract.DownSha256 }
    if ($hash -cne $expected) { throw 'Generated Corpus Full-Text SQL does not match the reviewed SHA-256.' }
    return [pscustomobject]@{ From=$from; To=$to; Path=$OutputPath; Sha256=$hash }
}

function Invoke-GeneratedSqlScript {
    param([Parameter(Mandatory)][string]$Path)

    Assert-DeploymentSourceJournalLegacyMigrationAllowed
    $script = Get-Content -LiteralPath $Path -Raw
    $connection = [System.Data.SqlClient.SqlConnection]::new((Get-DeploymentSqlConnectionString))
    try {
        $connection.Open()
        foreach ($batch in [regex]::Split($script, "(?im)^\s*GO\s*(?:--.*)?$|(?=^\s*ALTER\s+TRIGGER\b)|(?<=END;)(?=\s*(?:INSERT\s+INTO\s+\[__EFMigrationsHistory\]|COMMIT;))") | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }) {
            $command = $connection.CreateCommand()
            try {
                $command.CommandTimeout = 120
                $command.CommandText = $batch
                [void]$command.ExecuteNonQuery()
            }
            finally { $command.Dispose() }
        }
    }
    finally { $connection.Dispose() }
}

function New-CodeDisclosureMigrationScript {
    param([string]$SourceRoot, [string]$OutputPath)
    $contract = Get-CodeDisclosureMigrationContract
    $project = Join-Path $SourceRoot 'src/FluxKnowledge.Infrastructure.SqlServer/FluxKnowledge.Infrastructure.SqlServer.csproj'
    & dotnet ef migrations script $contract.Baseline $contract.Target --idempotent --configuration Release `
        --project $project --startup-project $project --no-build --output $OutputPath | Out-Host
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $OutputPath -PathType Leaf)) { throw 'Generating code disclosure migration SQL failed.' }
    $hash = (Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256).Hash
    if ($hash -cne $contract.UpSha256) { throw 'Generated code disclosure SQL differs from the reviewed SHA-256.' }
    return [pscustomobject]@{ From=$contract.Baseline; To=$contract.Target; Path=$OutputPath; Sha256=$hash }
}

function Assert-SourceDeletionMigrationRollbackSafe {
    $connection = [System.Data.SqlClient.SqlConnection]::new((Get-DeploymentSqlConnectionString))
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        try {
            $command.CommandText = @"
SELECT CONVERT(int, CASE WHEN
    NOT EXISTS (SELECT 1 FROM [dbo].[SourceDeletionOperations])
    AND NOT EXISTS (SELECT 1 FROM [dbo].[SourceDeletionCleanupItems])
    AND NOT EXISTS (SELECT 1 FROM [dbo].[IndexGenerations] WHERE [RetiredAtUtc] IS NOT NULL)
THEN 1 ELSE 0 END);
"@
            if ($command.ExecuteScalar() -ne 1) {
                throw "The source-deletion migration cannot be reversed after lifecycle state has been created."
            }
        }
        finally { $command.Dispose() }
    }
    finally { $connection.Dispose() }
}

function Get-RetainedPipelineStateBaseline {
    $configurationPath = "$CanonicalLiveRoot\Config\appsettings.Production.json"
    if (-not (Test-Path -LiteralPath $configurationPath -PathType Leaf)) {
        throw "The production configuration required for read-only deployment validation is missing."
    }
    $configuration = Get-Content -LiteralPath $configurationPath -Raw | ConvertFrom-Json
    $connectionString = $configuration.ConnectionStrings.FluxKnowledge
    if ([string]::IsNullOrWhiteSpace($connectionString)) {
        throw "The production connection string required for read-only deployment validation is missing."
    }
    $connectionStringBuilder = [System.Data.SqlClient.SqlConnectionStringBuilder]::new(
        (ConvertTo-DeploymentValidationConnectionString -ConnectionString $connectionString))
    $connection = [System.Data.SqlClient.SqlConnection]::new($connectionStringBuilder.ConnectionString)
    try {
        $connection.Open()
        $tables = @("SourceActivities", "SourceProcessorBranches", "SourceProcessorAttempts", "PipelineRecords", "Jobs", "OutboxMessages")
        $baseline = [ordered]@{}
        foreach ($table in $tables) {
            $command = $connection.CreateCommand()
            try {
                $command.CommandText = @"
SET NOCOUNT ON;
SELECT COUNT_BIG(1) AS [RowCount],
    CONVERT(varchar(64), HASHBYTES('SHA2_256', CONVERT(varbinary(max),
        COALESCE((SELECT * FROM [$table] ORDER BY [Id] FOR JSON PATH, INCLUDE_NULL_VALUES), N'[]'))), 2) AS [Fingerprint]
FROM [$table];
"@
                $reader = $command.ExecuteReader()
                try {
                    if (-not $reader.Read()) {
                        throw "The read-only deployment-validation query returned no result for $table."
                    }
                    $baseline[$table] = [pscustomobject]@{
                        RowCount = $reader.GetInt64(0)
                        Fingerprint = $reader.GetString(1)
                    }
                }
                finally {
                    $reader.Dispose()
                }
            }
            finally {
                $command.Dispose()
            }
        }
        return $baseline
    }
    finally {
        $connection.Dispose()
    }
}

function Assert-RetainedPipelineStateUnchanged {
    param(
        [Parameter(Mandatory)][System.Collections.IDictionary]$Baseline,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Current
    )

    foreach ($table in $Baseline.Keys) {
        $before = $Baseline[$table]
        $after = $Current[$table]
        if ($null -eq $after -or $before.RowCount -ne $after.RowCount -or
            -not [string]::Equals($before.Fingerprint, $after.Fingerprint, [StringComparison]::Ordinal)) {
            throw "Candidate validation changed retained or pipeline state in $table."
        }
    }
}

function Assert-NotReparsePoint {
    param(
        [Parameter(Mandatory)]
        [string]$Path,
        [Parameter(Mandatory)]
        [string]$Message
    )

    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw $Message
    }
}

function Assert-StableRuntimeReaderAcl {
    param([Parameter(Mandatory)][string]$Path)
    $acl = Get-Acl -LiteralPath $Path -ErrorAction Stop
    $unsafeRights = [int]([Security.AccessControl.FileSystemRights]::WriteData -bor
        [Security.AccessControl.FileSystemRights]::AppendData -bor
        [Security.AccessControl.FileSystemRights]::WriteAttributes -bor
        [Security.AccessControl.FileSystemRights]::WriteExtendedAttributes -bor
        [Security.AccessControl.FileSystemRights]::Delete -bor
        [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor
        [Security.AccessControl.FileSystemRights]::ChangePermissions -bor
        [Security.AccessControl.FileSystemRights]::TakeOwnership)
    $workerRead = $false
    foreach ($rule in $acl.Access) {
        if ($rule.AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow) { continue }
        $identity = $rule.IdentityReference.Value
        if ($identity -ieq 'IIS APPPOOL\FluxKnowledge' -and
            (([int]$rule.FileSystemRights -band [int][Security.AccessControl.FileSystemRights]::ReadData) -ne 0)) {
            $workerRead = $true
        }
        if ($identity -notin @('NT AUTHORITY\SYSTEM', 'BUILTIN\Administrators') -and
            (([int]$rule.FileSystemRights -band $unsafeRights) -ne 0)) {
            throw "The stable runtime reader path grants untrusted write or delete access: $Path"
        }
    }
    if (-not $workerRead) { throw "The stable runtime reader path does not grant the IIS worker read access: $Path" }
}

function Get-CpuSearchOwnerFilePlan {
    $runtimeRoot = Join-Path $CanonicalLiveRoot 'Runtime'
    foreach ($path in @($CanonicalLiveRoot, $runtimeRoot)) {
        Assert-NotReparsePoint -Path $path -Message 'cpu-search-owner-directory-unsafe'
        Assert-StableRuntimeReaderAcl -Path $path
    }
    if (Test-Path -LiteralPath $CpuSearchOwnerPath) {
        if (-not (Test-Path -LiteralPath $CpuSearchOwnerPath -PathType Leaf)) { throw 'cpu-search-owner-file-invalid' }
        Assert-NotReparsePoint -Path $CpuSearchOwnerPath -Message 'cpu-search-owner-file-unsafe'
        Assert-StableRuntimeReaderAcl -Path $CpuSearchOwnerPath
        return [ordered]@{ path=$CpuSearchOwnerPath; action='preserve-existing' }
    }
    return [ordered]@{ path=$CpuSearchOwnerPath; action='create-new-before-activation' }
}

function Ensure-CpuSearchOwnerFile {
    $plan = Get-CpuSearchOwnerFilePlan
    if ($plan.action -eq 'create-new-before-activation') {
        $stream = [IO.FileStream]::new($CpuSearchOwnerPath, [IO.FileMode]::CreateNew,
            [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        $stream.Dispose()
    }
    $verified = Get-CpuSearchOwnerFilePlan
    if ($verified.action -ne 'preserve-existing') { throw 'cpu-search-owner-file-unavailable' }
}

function Get-SourceVerificationReaderFilePlan {
    foreach ($path in @($CanonicalLiveRoot, (Join-Path $CanonicalLiveRoot 'Runtime'), $SourceVerificationReaderPath)) {
        if ($path -ceq $SourceVerificationReaderPath -and !(Test-Path -LiteralPath $path)) { continue }
        Assert-NotReparsePoint -Path $path -Message 'source-verification-reader-path-unsafe'
        Assert-StableRuntimeReaderAcl -Path $path
        $owner=(Get-Acl -LiteralPath $path).GetOwner([Security.Principal.SecurityIdentifier]).Value
        if ($owner -notin @('S-1-5-18','S-1-5-32-544')) { throw 'source-verification-reader-owner-unsafe' }
    }
    if (Test-Path -LiteralPath $SourceVerificationReaderPath) {
        if (!(Test-Path -LiteralPath $SourceVerificationReaderPath -PathType Leaf)) { throw 'source-verification-reader-file-invalid' }
        return [ordered]@{path=$SourceVerificationReaderPath;action='preserve-existing'}
    }
    return [ordered]@{path=$SourceVerificationReaderPath;action='create-new-before-activation'}
}

function Assert-SourceVerificationReaderMaintenance {
    $appcmd=Join-Path $env:SystemRoot 'System32\inetsrv\appcmd.exe'
    if ((& $appcmd list apppool FluxKnowledge /text:state) -cne 'Stopped' -or $LASTEXITCODE -ne 0 -or
        @(Get-HybridIisWorkerIds -AppCmdPath $appcmd -PoolName 'FluxKnowledge').Count -ne 0) {
        throw 'source-verification-reader-requires-proved-worker-stop'
    }
    if (!(Test-Path -LiteralPath $ValidationHoldPath -PathType Leaf)) { throw 'source-verification-reader-requires-validation-hold' }
    Assert-NotReparsePoint -Path $ValidationHoldPath -Message 'source-verification-reader-validation-hold-unsafe'
}

function Ensure-SourceVerificationReaderFile {
    Assert-SourceVerificationReaderMaintenance
    $plan=Get-SourceVerificationReaderFilePlan
    if ($plan.action -eq 'create-new-before-activation') {
        $stream=[IO.FileStream]::new($SourceVerificationReaderPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
        $stream.Dispose()
    }
    if ((Get-SourceVerificationReaderFilePlan).action -ne 'preserve-existing') { throw 'source-verification-reader-file-unavailable' }
    # A conflicting external holder is a maintenance failure, never permission
    # to replace the stable file and create a second ownership object.
    $stream=[IO.FileStream]::new($SourceVerificationReaderPath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::None)
    $stream.Dispose()
}

function Get-HybridIisWorkerIds {
    param([Parameter(Mandatory)][string]$AppCmdPath, [Parameter(Mandatory)][string]$PoolName)
    # Obtain the complete inventory, validate it, then select the exact pool.
    # IIS also returns exit 1 when no workers exist. Accept only its strict empty
    # XML response corroborated by an independent successful native inventory.
    $output = (& $AppCmdPath list wp /xml | Out-String)
    $inventoryExitCode = $LASTEXITCODE
    if ($inventoryExitCode -notin @(0, 1)) { throw 'hybrid-iis-worker-inventory-unavailable' }
    try {
        $inventory = [xml]$output
        if ($inventory.DocumentElement.Name -cne 'appcmd') { throw 'Invalid inventory root.' }
        if ($inventoryExitCode -eq 1) {
            if ($inventory.DocumentElement.HasAttributes -or
                @($inventory.DocumentElement.ChildNodes | Where-Object NodeType -ne ([System.Xml.XmlNodeType]::Whitespace)).Count -ne 0 -or
                @(Get-CimInstance Win32_Process -Filter "Name='w3wp.exe'" -OperationTimeoutSec 5 -ErrorAction Stop).Count -ne 0) {
                throw 'Empty worker inventory is not corroborated.'
            }
            return
        }
        foreach ($worker in $inventory.DocumentElement.ChildNodes) {
            if ($worker.NodeType -eq [System.Xml.XmlNodeType]::Whitespace) { continue }
            $id = 0
            if ($worker.Name -cne 'WP' -or
                -not [int]::TryParse($worker.GetAttribute('WP.NAME'), [ref]$id) -or $id -le 0 -or
                [string]::IsNullOrWhiteSpace($worker.GetAttribute('APPPOOL.NAME'))) { throw 'Invalid worker identity.' }
            if ([string]::Equals($worker.GetAttribute('APPPOOL.NAME'), $PoolName, [StringComparison]::OrdinalIgnoreCase)) { $id }
        }
    }
    catch { throw 'hybrid-iis-worker-inventory-unavailable' }
}

function Stop-HybridIisAfterGpuDrain {
    param([scriptblock]$OnStopRequested, [switch]$PassThru)
    if ($OfflineCodeMaintenanceReceipt) {
        Assert-OfflineCodeMaintenance -RequireStopped
        return # Physical exit proof only. Historical GPU reservations remain intact.
    }
    $stopProof=@{ Identities=@() }
    Invoke-WithHybridGpuDrain -ConnectionString (Get-DeploymentSqlConnectionString) -TimeoutSeconds $RebuildTimeoutSeconds -StopApplication {
        param($sessionId)
        $appcmd = Join-Path $env:SystemRoot 'System32/inetsrv/appcmd.exe'
        $workerIds = @(Get-HybridIisWorkerIds -AppCmdPath $appcmd -PoolName $SiteName)
        $identities = [Collections.Generic.List[object]]::new()
        $processes = @(Get-CimInstance Win32_Process -ErrorAction Stop)
        $pending = [Collections.Generic.Queue[int]]::new()
        foreach ($id in $workerIds) { $pending.Enqueue($id) }
        while ($pending.Count -gt 0) {
            $id = $pending.Dequeue()
            $process = @($processes | Where-Object ProcessId -eq $id)
            if ($process.Count -ne 1) { throw 'hybrid-iis-process-identity-ambiguous' }
            $identities.Add(@{ ProcessId=$id; Created=$process[0].CreationDate })
            foreach ($child in @($processes | Where-Object ParentProcessId -eq $id)) { $pending.Enqueue([int]$child.ProcessId) }
        }
        $stopProof.Identities=$identities.ToArray()
        if ((Get-WebAppPoolState -Name $SiteName).Value -ne 'Stopped') {
            if ($OnStopRequested) { & $OnStopRequested }
            Stop-WebAppPool -Name $SiteName
        }
        Wait-IisAppPoolState -Name $SiteName -ExpectedState 'Stopped' -TimeoutSeconds $ReadinessTimeoutSeconds
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while ($true) {
            $remaining = @()
            foreach ($identity in $identities) {
                $current = @(Get-CimInstance Win32_Process -Filter "ProcessId = $($identity.ProcessId)" -ErrorAction Stop)
                $remaining += @($current | Where-Object CreationDate -eq $identity.Created)
            }
            $currentWorkers = @(Get-HybridIisWorkerIds -AppCmdPath $appcmd -PoolName $SiteName)
            if ($remaining.Count -eq 0 -and $currentWorkers.Count -eq 0) { break }
            if ($timer.Elapsed.TotalSeconds -ge $ReadinessTimeoutSeconds) { throw 'hybrid-iis-worker-exit-not-proven' }
            Start-Sleep -Milliseconds 250
        }
    }
    if ($PassThru) { [pscustomobject]@{ ExitedIdentities=$stopProof.Identities; VerifiedAtUtc=[DateTime]::UtcNow.ToString('O') } }
}

function Stop-JournalFailureApplication {
    param([Collections.IDictionary]$DeploymentValidation)
    if($DeploymentValidation['ApplicationStopFailed']){
        # The initial stop is unproved. Preserve the observed worker and held
        # payloads for explicit recovery instead of repeating its drain window.
        throw 'journal-recovery-initial-stop-unproven'
    }
    Stop-HybridIisAfterGpuDrain
}

function New-IncrementalIisServerManager {
    [void][Reflection.Assembly]::LoadFrom((Join-Path $env:SystemRoot 'System32/inetsrv/Microsoft.Web.Administration.dll'))
    return [Microsoft.Web.Administration.ServerManager]::new()
}

function Get-IncrementalIisHostingSettings {
    param([object]$Manager = $null)
    $ownsManager = $null -eq $Manager
    if ($ownsManager) { $Manager = New-IncrementalIisServerManager }
    try {
        $pool = $Manager.ApplicationPools[$SiteName]
        $site = $Manager.Sites[$SiteName]
        if ($null -eq $pool -or $null -eq $site) { throw 'The canonical IIS pool/site is missing.' }
        $application = $site.Applications['/']
        if ($null -eq $application -or $application.ApplicationPoolName -cne $SiteName -or
            $null -eq $application.VirtualDirectories['/']) { throw 'The canonical IIS application binding changed.' }
        Assert-CanonicalPath -RequestedPath $application.VirtualDirectories['/'].PhysicalPath `
            -ExpectedPath $CanonicalDeployRoot -Message 'The canonical IIS application path changed.'
        $modules = @($Manager.GetWebConfiguration($SiteName).GetSection('system.webServer/modules').GetCollection() |
            Where-Object { $_.GetAttributeValue('name') -ceq 'ApplicationInitializationModule' })
        return [pscustomobject]@{
            StartMode = [string]$pool.StartMode
            IdleTimeout = $pool.ProcessModel.IdleTimeout.ToString()
            PreloadEnabled = [bool]$application.GetAttributeValue('preloadEnabled')
            ModuleEnabled = $modules.Count -eq 1
            PoolState = [string]$pool.State
        }
    }
    finally { if ($ownsManager) { $Manager.Dispose() } }
}

function Test-IisHostingSettingsMatch {
    param([object]$Left, [object]$Right)
    return [bool]($Left.StartMode -ceq $Right.StartMode -and $Left.IdleTimeout -ceq $Right.IdleTimeout -and
        $Left.PreloadEnabled -eq $Right.PreloadEnabled)
}

function Set-IncrementalIisHostingSettings {
    param([Parameter(Mandatory)][object]$Expected, [Parameter(Mandatory)][object]$Desired)
    $manager = New-IncrementalIisServerManager
    try {
        $current = Get-IncrementalIisHostingSettings -Manager $manager
        if ($current.PoolState -cne 'Stopped') { throw 'Hosting changes require the IIS pool to be stopped.' }
        if (!(Test-IisHostingSettingsMatch $current $Expected)) { throw 'IIS hosting settings changed after capture.' }
        if ($Desired.PreloadEnabled -and !$current.ModuleEnabled) { throw 'Application Initialization must be enabled.' }
        $manager.ApplicationPools[$SiteName].StartMode = $Desired.StartMode
        $manager.ApplicationPools[$SiteName].ProcessModel.IdleTimeout = [TimeSpan]::Parse(
            $Desired.IdleTimeout, [Globalization.CultureInfo]::InvariantCulture)
        $manager.Sites[$SiteName].Applications['/'].SetAttributeValue('preloadEnabled', [bool]$Desired.PreloadEnabled)
        $manager.CommitChanges()
    }
    finally { $manager.Dispose() }
    $actual = Get-IncrementalIisHostingSettings
    if ($actual.PoolState -cne 'Stopped' -or !(Test-IisHostingSettingsMatch $actual $Desired)) {
        throw 'The committed IIS hosting settings or stopped-pool state could not be verified.'
    }
}

function Restore-IncrementalIisHostingSettings {
    param([Parameter(Mandatory)][object]$Original, [Parameter(Mandatory)][object]$Desired)
    $current = Get-IncrementalIisHostingSettings
    if ($current.PoolState -cne 'Stopped') { throw 'Hosting rollback requires the IIS pool to be stopped.' }
    if (Test-IisHostingSettingsMatch $current $Original) { return }
    if (!(Test-IisHostingSettingsMatch $current $Desired)) { throw 'IIS hosting settings changed outside this release; hold retained.' }
    Set-IncrementalIisHostingSettings -Expected $current -Desired $Original
}

function Wait-IncrementalIisPreloadStartup {
    param([Parameter(Mandatory)][DateTime]$AfterUtc, [Parameter(Mandatory)][int]$TimeoutSeconds)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $appcmd = Join-Path $env:SystemRoot 'System32/inetsrv/appcmd.exe'
    $quotedRoot = "'" + $CanonicalDeployRoot.TrimEnd('\') + "\'"
    do {
        $workers = @(foreach ($id in @(Get-HybridIisWorkerIds -AppCmdPath $appcmd -PoolName $SiteName)) {
            Get-CimInstance Win32_Process -Filter "ProcessId = $id" -ErrorAction Stop
        })
        $events = @()
        try {
            $events = @(Get-WinEvent -FilterHashtable @{ LogName='Application'; ProviderName='IIS AspNetCore Module V2'
                Id=1032; StartTime=$AfterUtc } -ErrorAction Stop)
        }
        catch { if ($_.FullyQualifiedErrorId -notlike 'NoMatchingEventsFound*') { throw } }
        foreach ($event in $events) {
            $worker = @($workers | Where-Object { $_.ProcessId -eq $event.ProcessId })
            if ($worker.Count -ne 1) { continue }
            $created = $worker[0].CreationDate.ToUniversalTime()
            $eventTime = $event.TimeCreated.ToUniversalTime()
            if ($created -lt $AfterUtc -or $eventTime -lt $AfterUtc -or $eventTime -lt $created -or
                ([string]$event.Properties[0].Value).IndexOf($quotedRoot, [StringComparison]::OrdinalIgnoreCase) -lt 0) { continue }
            return [pscustomobject]@{ WorkerId=$worker[0].ProcessId; WorkerCreatedUtc=$created.ToString('O')
                EventRecordId=$event.RecordId; EventTimeUtc=$eventTime.ToString('O') }
        }
        if ($timer.Elapsed.TotalSeconds -ge $TimeoutSeconds) { break }
        Start-Sleep -Milliseconds 250
    } while ($true)
    throw 'Unattended managed-host startup evidence was not observed before HTTP probes.'
}

function Test-IncrementalRollbackHoldRelease {
    param(
        [Parameter(Mandatory)][hashtable]$Validation,
        [bool]$ApplyMigrations,
        [bool]$ApplyCorpusChunkFullTextMigration,
        [bool]$CorpusRollbackVerified,
        [bool]$ApplyCodeDisclosureProofMigration = $false,
        [bool]$CodeDisclosureRecoveryVerified = $false,
        [bool]$ApplyResumableSourceDeletionCleanupMigration = $false,
        [bool]$InteractiveHostMutationStarted,
        [bool]$InteractiveHostRollbackVerified,
        [bool]$RecoverStoppedPool = $false,
        [bool]$HostingRollbackVerified = $true
    )
    return [bool](-not $RecoverStoppedPool -and -not $ApplyResumableSourceDeletionCleanupMigration -and $Validation.HoldCreated -and $Validation.PayloadRollbackVerified -and
        (-not $ApplyMigrations -or $Validation.RollbackVerified) -and
        (-not $ApplyCorpusChunkFullTextMigration -or $CorpusRollbackVerified) -and
        (-not $ApplyCodeDisclosureProofMigration -or $CodeDisclosureRecoveryVerified) -and
        (-not $InteractiveHostMutationStarted -or $InteractiveHostRollbackVerified) -and $HostingRollbackVerified)
}

function Get-HybridPreservedInputFingerprint {
    $connection = [System.Data.SqlClient.SqlConnection]::new((Get-DeploymentSqlConnectionString))
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        try {
            $command.CommandText = @'
SELECT CONVERT(varchar(64), HASHBYTES('SHA2_256', CONVERT(varbinary(max), CONCAT(
    (SELECT * FROM SourceRootConfigurations ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES),
    (SELECT * FROM SourceIdentities ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES),
    (SELECT * FROM SourceRevisions ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES),
    (SELECT * FROM SourceActivities ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES),
    (SELECT * FROM SourceProcessorBranches ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES),
    (SELECT * FROM SourceProcessorBranchMembers ORDER BY BranchId, ChildSourceRevisionId FOR JSON PATH, INCLUDE_NULL_VALUES),
    (SELECT * FROM DocumentPublications ORDER BY OwnerSourceRevisionId FOR JSON PATH, INCLUDE_NULL_VALUES),
    (SELECT Id, SourceIdentityId, SourceRevisionId, Revision, ContentHash, RootLineageRecordId,
            ParentRevisionRecordId, IsDeleted, RegisteredAtUtc FROM PipelineRecords ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES),
    (SELECT * FROM Artifacts WHERE Stage <= 3 ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES)
))), 2);
'@
            return [string]$command.ExecuteScalar()
        }
        finally { $command.Dispose() }
    }
    finally { $connection.Dispose() }
}

function Activate-HybridCompatiblePayload {
    param([string]$CandidateRoot, [string]$PreviousRoot, [string]$ReleaseRoot, [string]$ConfigurationCandidate,
        [string]$ConfigurationPath, [System.Collections.IDictionary]$State)
    $alreadyCompatible = (Test-Path -LiteralPath $CanonicalDeployRoot -PathType Container) -and
        (Get-HybridPayloadFingerprint -Path $CanonicalDeployRoot) -ceq $State.CandidateHash
    if (-not $alreadyCompatible) {
        if (Test-Path -LiteralPath $CanonicalDeployRoot) {
            $destination = if (-not (Test-Path -LiteralPath $PreviousRoot)) { $PreviousRoot } else {
                Join-Path $ReleaseRoot ('interrupted-activation-' + [Guid]::NewGuid().ToString('N'))
            }
            Assert-CanonicalPath -RequestedPath $CanonicalDeployRoot -ExpectedPath 'I:\FluxKnowledge\App' -Message 'hybrid-activation-path-unsafe'
            Move-Item -LiteralPath $CanonicalDeployRoot -Destination $destination
        }
        Invoke-CandidatePayloadActivation -CandidateRoot $CandidateRoot -ApplicationRoot $CanonicalDeployRoot
    }
    if ((Get-HybridPayloadFingerprint -Path $CanonicalDeployRoot) -cne $State.CandidateHash) { throw 'hybrid-activated-payload-hash-mismatch' }
    Write-HybridRebuildJson -Path $ConfigurationPath -Value (Get-Content -LiteralPath $ConfigurationCandidate -Raw | ConvertFrom-Json -AsHashtable)
    if ((Get-FileHash -LiteralPath $ConfigurationPath -Algorithm SHA256).Hash -cne $State.ActivatedConfigHash) { throw 'hybrid-configuration-activation-mismatch' }
}

function Invoke-HybridPassageIisUpdate {
    param([string]$SourceRoot, [string]$Commit, [string]$ResumeRelease, [string]$ReplaceRelease = '')
    $contract = Get-HybridPassageMigrationContract
    $configurationPath = Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json'
    Assert-NotReparsePoint -Path $CanonicalLiveRoot -Message 'hybrid-live-root-unsafe'
    Assert-NotReparsePoint -Path $configurationPath -Message 'hybrid-configuration-unsafe'
    if (-not (Test-Path -LiteralPath $IncrementalRecoveryRoot)) { New-Item -ItemType Directory -Path $IncrementalRecoveryRoot | Out-Null }
    Assert-NotReparsePoint -Path $IncrementalRecoveryRoot -Message 'hybrid-recovery-root-unsafe'
    $releaseId = if ($ResumeRelease) { $ResumeRelease } else { '{0}-{1}-hybrid' -f [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ'), $Commit.Substring(0,12) }
    $releaseRoot = Join-Path $IncrementalRecoveryRoot $releaseId
    $statePath = Join-Path $releaseRoot 'hybrid-state.json'
    $candidateRoot = Join-Path $releaseRoot 'candidate'
    $operatorRoot = Join-Path $releaseRoot 'operator'
    $previousRoot = Join-Path $releaseRoot 'previous'
    $configurationCandidate = Join-Path $releaseRoot 'candidate-config.json'
    $upPath = Join-Path $releaseRoot 'hybrid-idempotent-up.sql'
    $manifestPath = Join-Path $releaseRoot 'corpus-rebuild-manifest.json'
    $connectionString = Get-DeploymentSqlConnectionString
    $database = [System.Data.SqlClient.SqlConnectionStringBuilder]::new($connectionString)
    if ($ResumeRelease) {
        Assert-NotReparsePoint -Path $releaseRoot -Message 'hybrid-release-root-unsafe'
        foreach ($file in @($statePath,$configurationCandidate,$upPath)) {
            Assert-NotReparsePoint -Path $file -Message 'hybrid-resume-file-unsafe'
        }
        $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json -AsHashtable
        Assert-ReviewedLegacyIndexBinding $state
        foreach ($required in @('Version','ReleaseId','Commit','OperationId','DatabaseServer','DatabaseName','OriginalHistory',
            'SchemaAttempted','ResetCommitted','HoldReleased','HoldReleaseAttempted','CandidateHash','OperatorHash',
            'OriginalConfigHash','ActivatedConfigHash','PreservedInputFingerprint','InteractiveHostWasEnabled')) {
            if (-not $state.ContainsKey($required)) { throw 'hybrid-resume-state-incomplete' }
        }
        foreach ($flag in @('SchemaAttempted','ResetCommitted','HoldReleased','HoldReleaseAttempted','InteractiveHostWasEnabled')) {
            if ($state[$flag] -isnot [bool]) { throw 'hybrid-resume-state-ambiguous' }
        }
        $operationId = [Guid]::Empty
        if ($state.Version -ne 1 -or $state.ReleaseId -cne $releaseId -or $state.Commit -cne $Commit -or
            $state.DatabaseServer -cne $database.DataSource -or $state.DatabaseName -cne $database.InitialCatalog -or
            -not [Guid]::TryParseExact($state.OperationId, 'D', [ref]$operationId) -or $operationId -eq [Guid]::Empty) { throw 'hybrid-resume-identity-mismatch' }
        foreach ($payload in @(@{ Path=$candidateRoot; Hash=$state.CandidateHash }, @{ Path=$operatorRoot; Hash=$state.OperatorHash })) {
            if ((Get-HybridPayloadFingerprint -Path $payload.Path) -cne $payload.Hash) { throw 'hybrid-resume-payload-changed' }
        }
        if ((Get-FileHash -LiteralPath $configurationCandidate -Algorithm SHA256).Hash -cne $state.ActivatedConfigHash) { throw 'hybrid-resume-configuration-candidate-changed' }
        if ((Get-FileHash -LiteralPath $upPath -Algorithm SHA256).Hash -cne $contract.UpSha256) { throw 'hybrid-resume-schema-script-changed' }
    }
    else {
        $history = @(Get-AppliedMigrationIds)
        $replacement = $null
        if ($ReplaceRelease) {
            $replacement = Get-HybridReplacementBinding -RecoveryRoot $IncrementalRecoveryRoot -ReleaseId $ReplaceRelease -ConnectionString $connectionString
            Assert-HybridDeploymentHoldOwner -Path $ValidationHoldPath -ReleaseId $replacement.ReleaseId -OperationId $replacement.OperationId
            if ((Get-HybridPayloadFingerprint -Path $CanonicalDeployRoot) -cne $replacement.CandidateHash -or
                (Get-FileHash -LiteralPath $configurationPath).Hash -cne $replacement.ActivatedConfigHash -or
                (Get-HybridPreservedInputFingerprint) -cne $replacement.PreservedInputFingerprint) { throw 'hybrid-replacement-live-binding-changed' }
            Assert-HybridMigrationHistory -OriginalHistory $replacement.OriginalHistory -CurrentHistory $history
        }
        else { Assert-HybridMigrationHistory -OriginalHistory $history -CurrentHistory $history }
        if (Test-Path -LiteralPath $releaseRoot) { throw 'hybrid-release-already-exists' }
        New-Item -ItemType Directory -Path $releaseRoot | Out-Null
        $configuration = Get-Content -LiteralPath $configurationPath -Raw | ConvertFrom-Json -AsHashtable
        foreach ($provider in @(@{ Name='Model'; Flat='ModelRuntimeEnabled' }, @{ Name='Gpu'; Flat='GpuEnabled' }, @{ Name='Ocr'; Flat='OcrEnabled' })) {
            $runtime = $configuration.Runtime
            $flat = $false; $nested = $false
            if ($runtime.ContainsKey($provider.Flat)) { if (-not [bool]::TryParse([string]$runtime[$provider.Flat], [ref]$flat)) { throw 'hybrid-shared-ocr-runtime-invalid' } }
            if ($runtime.ContainsKey($provider.Name) -and $runtime[$provider.Name].ContainsKey('Enabled')) {
                if (-not [bool]::TryParse([string]$runtime[$provider.Name].Enabled, [ref]$nested)) { throw 'hybrid-shared-ocr-runtime-invalid' }
            }
            if (-not ($flat -or $nested)) { throw 'hybrid-shared-ocr-runtime-required' }
        }
        Copy-Item -LiteralPath $configurationPath -Destination (Join-Path $releaseRoot 'original-config.json')
        if (-not $configuration.ContainsKey('Search')) { $configuration.Search = @{} }
        $configuration.Search.HybridPassagesEnabled = $true
        Write-HybridRebuildJson -Path $configurationCandidate -Value $configuration
        & dotnet publish (Join-Path $SourceRoot 'src/FluxKnowledge.Web/FluxKnowledge.Web.csproj') -c Release --no-restore --nologo -o $candidateRoot | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'hybrid-web-publish-failed' }
        & dotnet publish (Join-Path $SourceRoot 'src/FluxKnowledge.Cli/FluxKnowledge.Cli.csproj') -c Release --no-restore --nologo -o $operatorRoot | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'hybrid-operator-publish-failed' }
        Test-ApplicationPayload -Path $candidateRoot
        & dotnet ef migrations script $contract.Baseline $contract.Target --idempotent --configuration Release `
            --project (Join-Path $SourceRoot 'src/FluxKnowledge.Infrastructure.SqlServer') `
            --startup-project (Join-Path $SourceRoot 'src/FluxKnowledge.Infrastructure.SqlServer') --no-build --output $upPath | Out-Host
        if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath $upPath -Algorithm SHA256).Hash -cne $contract.UpSha256) { throw 'hybrid-schema-script-hash-mismatch' }
        $state = @{
            Version=1; ReleaseId=$releaseId; Commit=$Commit; OperationId=[Guid]::NewGuid().ToString('D')
            ReviewedLegacyIndexPayloads=@($ReviewedLegacyIndexPayloads)
            DatabaseServer=$database.DataSource; DatabaseName=$database.InitialCatalog
            OriginalHistory=$(if ($replacement) { $replacement.OriginalHistory } else { $history }); InitialHistory=$history
            SchemaAttempted=$false; ResetCommitted=$false; HoldReleased=$false; HoldReleaseAttempted=$false
            CandidateHash=(Get-HybridPayloadFingerprint -Path $candidateRoot); OperatorHash=(Get-HybridPayloadFingerprint -Path $operatorRoot)
            OriginalConfigHash=(Get-FileHash -LiteralPath $configurationPath -Algorithm SHA256).Hash
            ActivatedConfigHash=(Get-FileHash -LiteralPath $configurationCandidate -Algorithm SHA256).Hash
            PreservedInputFingerprint=$null; InteractiveHostWasEnabled=[bool](Get-ScheduledTask -TaskName $InteractiveHostTaskName).Settings.Enabled
        }
        if ($replacement) {
            $state.Replacement = $replacement; $state.PreservedInputFingerprint = $replacement.PreservedInputFingerprint
            $state.InteractiveHostWasEnabled = $replacement.InteractiveHostWasEnabled
        }
        Write-HybridRebuildJson -Path $statePath -Value $state
    }
    $configurationHash = (Get-FileHash -LiteralPath $configurationPath -Algorithm SHA256).Hash
    if ($configurationHash -cne $state.OriginalConfigHash -and $configurationHash -cne $state.ActivatedConfigHash) { throw 'hybrid-live-configuration-changed' }
    $currentHistory = @(Get-AppliedMigrationIds)
    Assert-HybridMigrationHistory -OriginalHistory $state.OriginalHistory -CurrentHistory $currentHistory
    $initialHistory = if ($state.ContainsKey('InitialHistory')) { @($state.InitialHistory) } else { @($state.OriginalHistory) }
    if ($ResumeRelease -and -not $state.SchemaAttempted -and $currentHistory.Count -ne $initialHistory.Count) {
        throw 'hybrid-resume-schema-boundary-ambiguous'
    }
    # This check opens verified file leases only. It performs no native inference or acquisition.
    $models = Invoke-HybridRebuildOperator -OperatorRoot $operatorRoot -ConnectionString $connectionString -ReviewedLegacyPayloads $ReviewedLegacyIndexPayloads -Arguments @('verify-models')
    if (-not $models.Verified -or -not $models.Offline) { throw 'hybrid-offline-model-verification-failed' }
    $holdOwner = @{ ReleaseId=$releaseId; OperationId=$state.OperationId }
    if ($state.ContainsKey('Replacement')) {
        Assert-HybridReplacementPacket -RecoveryRoot $IncrementalRecoveryRoot -Binding $state.Replacement
        # SQL is authoritative if the process lost its commit response or journal write.
        $receipt = Get-HybridReplacementSqlReceipt -ConnectionString $connectionString -OperationId $state.OperationId
        if ($receipt.Committed) {
            $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -AsHashtable
            Assert-HybridReplacementReceipt -Receipt $receipt -Manifest $manifest -Binding $state.Replacement
            $state.ResetCommitted = $true; $state.ResetManifestHash = $receipt.ManifestHash
            Write-HybridRebuildJson -Path $statePath -Value $state
            if (-not $state.HoldReleased -and -not ($state.HoldReleaseAttempted -and -not (Test-Path -LiteralPath $ValidationHoldPath))) {
                Move-HybridReplacementHold -Path $ValidationHoldPath -Binding $state.Replacement -ReleaseId $releaseId -OperationId $state.OperationId
            }
        }
        else {
            if ($state.ResetCommitted) { throw 'hybrid-replacement-reset-receipt-missing' }
            $holdOwner.ReleaseId = $state.Replacement.ReleaseId; $holdOwner.OperationId = $state.Replacement.OperationId
        }
    }
    if ($state.HoldReleased -or ($state.HoldReleaseAttempted -and -not (Test-Path -LiteralPath $ValidationHoldPath))) {
        if (Test-Path -LiteralPath $ValidationHoldPath) { throw 'hybrid-release-outcome-ambiguous' }
        $receipt = Invoke-HybridRebuildOperator -OperatorRoot $operatorRoot -ConnectionString $connectionString -ReviewedLegacyPayloads $ReviewedLegacyIndexPayloads -Arguments @('status','--operation',$state.OperationId)
        if (-not $receipt.Committed -or -not $receipt.Completed -or $currentHistory[-1] -cne $contract.Target -or
            ($state.ContainsKey('ResetManifestHash') -and $state.ResetManifestHash -cne $receipt.ManifestHash) -or
            $configurationHash -cne $state.ActivatedConfigHash -or
            (Get-HybridPayloadFingerprint -Path $CanonicalDeployRoot) -cne $state.CandidateHash) { throw 'hybrid-release-outcome-ambiguous' }
        Invoke-RequiredLoopbackProbes -Origin $loopbackOrigin.Origin -TimeoutSeconds $ReadinessTimeoutSeconds
        $state.HoldReleased = $true
        Write-HybridRebuildJson -Path $statePath -Value $state
    }
    elseif (-not $state.HoldReleased) {
        $attempt = @{ OwnsHold=$false; StoppedApplication=$false; DisabledInteractiveHost=$false }
        try {
            if (-not (Test-Path -LiteralPath $ValidationHoldPath)) { [void](New-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $releaseId) }
            Invoke-HybridPassageRebuildFlow -State $state -SaveState { Write-HybridRebuildJson -Path $statePath -Value $state } -Quiesce {
                Set-HybridDeploymentHold -Path $ValidationHoldPath -ReleaseId $holdOwner.ReleaseId -OperationId $holdOwner.OperationId -Permit $false
                $attempt.OwnsHold = $true
                Disable-ScheduledTask -TaskName $InteractiveHostTaskName | Out-Null
                $attempt.DisabledInteractiveHost = $true
                Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
                if ($ResumeRelease -and $state.SchemaAttempted -and (Get-WebAppPoolState -Name $SiteName).Value -eq 'Stopped' -and
                    @(Get-AppliedMigrationIds)[-1] -ceq $contract.Target) {
                    $receipt = Invoke-HybridRebuildOperator -OperatorRoot $operatorRoot -ConnectionString $connectionString -ReviewedLegacyPayloads $ReviewedLegacyIndexPayloads -Arguments @('status','--operation',$state.OperationId)
                    if ($receipt.Committed) {
                        if ($state.ContainsKey('ResetManifestHash') -and $state.ResetManifestHash -cne $receipt.ManifestHash) { throw 'hybrid-reset-receipt-mismatch' }
                        # Only the verified compatible payload starts here. Its existing recovery loop
                        # may prove dead owners and settle reservations; deny-all admission stays in place.
                        Activate-HybridCompatiblePayload -CandidateRoot $candidateRoot -PreviousRoot $previousRoot -ReleaseRoot $releaseRoot `
                            -ConfigurationCandidate $configurationCandidate -ConfigurationPath $configurationPath -State $state
                        Start-IndexCompatibleWebAppPool -Name $SiteName
                        Wait-IisAppPoolState -Name $SiteName -ExpectedState 'Started' -TimeoutSeconds $ReadinessTimeoutSeconds
                        $live = Invoke-FixedLoopbackProbe -Uri "$($loopbackOrigin.Origin)/health/live" -TimeoutSeconds $ReadinessTimeoutSeconds
                        $live.Dispose()
                    }
                }
                Stop-HybridIisAfterGpuDrain -OnStopRequested { $attempt.StoppedApplication = $true }
                if ($null -eq $state.PreservedInputFingerprint) { $state.PreservedInputFingerprint = Get-HybridPreservedInputFingerprint }
                elseif ((Get-HybridPreservedInputFingerprint) -cne $state.PreservedInputFingerprint) { throw 'hybrid-preserved-inputs-changed' }
            } -ApplySchema {
                Assert-HybridMigrationHistory -OriginalHistory $state.OriginalHistory -CurrentHistory @(Get-AppliedMigrationIds)
                Invoke-GeneratedSqlScript -Path $upPath
                $current = @(Get-AppliedMigrationIds)
                Assert-HybridMigrationHistory -OriginalHistory $state.OriginalHistory -CurrentHistory $current
                if ($current[-1] -cne $contract.Target) { throw 'hybrid-schema-target-not-recorded' }
            } -ResetAndPrepare {
                $receipt = Invoke-HybridRebuildOperator -OperatorRoot $operatorRoot -ConnectionString $connectionString -ReviewedLegacyPayloads $ReviewedLegacyIndexPayloads -Arguments @('status','--operation',$state.OperationId)
                if (-not $receipt.Committed) {
                    if (-not (Test-Path -LiteralPath $manifestPath)) {
                        $planArgs = @('plan','--operation',$state.OperationId)
                        if ($state.ContainsKey('Replacement')) { $planArgs += @('--replace',$state.Replacement.OperationId,'--epoch',$state.Replacement.TargetEpoch,'--manifest-hash',$state.Replacement.ManifestHash) }
                        $plan = Invoke-HybridRebuildOperator -OperatorRoot $operatorRoot -ConnectionString $connectionString -ReviewedLegacyPayloads $ReviewedLegacyIndexPayloads -Arguments $planArgs
                        Write-HybridRebuildJson -Path $manifestPath -Value $plan
                    }
                    Assert-NotReparsePoint -Path $manifestPath -Message 'hybrid-manifest-file-unsafe'
                    try { $receipt = Invoke-HybridRebuildOperator -OperatorRoot $operatorRoot -ConnectionString $connectionString -ReviewedLegacyPayloads $ReviewedLegacyIndexPayloads -Arguments @('commit','--manifest',$manifestPath) }
                    catch {
                        $receipt = Invoke-HybridRebuildOperator -OperatorRoot $operatorRoot -ConnectionString $connectionString -ReviewedLegacyPayloads $ReviewedLegacyIndexPayloads -Arguments @('status','--operation',$state.OperationId)
                        if (-not $receipt.Committed) { throw }
                    }
                    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -AsHashtable
                    if ($receipt.ManifestHash -cne $manifest.ManifestHash -or [string]$receipt.TargetEpoch -cne [string]$manifest.TargetEpoch) { throw 'hybrid-reset-receipt-mismatch' }
                    if ($state.ContainsKey('Replacement')) {
                        $receipt = Get-HybridReplacementSqlReceipt -ConnectionString $connectionString -OperationId $state.OperationId
                        Assert-HybridReplacementReceipt -Receipt $receipt -Manifest $manifest -Binding $state.Replacement
                    }
                    $state.ResetManifestHash = $receipt.ManifestHash
                }
                elseif ($state.ContainsKey('ResetManifestHash') -and $state.ResetManifestHash -cne $receipt.ManifestHash) { throw 'hybrid-reset-receipt-mismatch' }
                else { $state.ResetManifestHash = $receipt.ManifestHash }
                $state.ResetCommitted = $true
                Write-HybridRebuildJson -Path $statePath -Value $state
                if ($state.ContainsKey('Replacement')) {
                    Move-HybridReplacementHold -Path $ValidationHoldPath -Binding $state.Replacement -ReleaseId $releaseId -OperationId $state.OperationId
                    $holdOwner.ReleaseId = $releaseId; $holdOwner.OperationId = $state.OperationId
                }
                [void](Invoke-HybridRebuildOperator -OperatorRoot $operatorRoot -ConnectionString $connectionString -ReviewedLegacyPayloads $ReviewedLegacyIndexPayloads -Arguments @('prepare','--operation',$state.OperationId))
            } -ActivateAndStart {
                Activate-HybridCompatiblePayload -CandidateRoot $candidateRoot -PreviousRoot $previousRoot -ReleaseRoot $releaseRoot `
                    -ConfigurationCandidate $configurationCandidate -ConfigurationPath $configurationPath -State $state
                Invoke-DeploymentIndexAdmission -Roles @('Web') -Action { Set-HybridDeploymentHold -Path $ValidationHoldPath -ReleaseId $releaseId -OperationId $state.OperationId -Permit $true }
                Start-IndexCompatibleWebAppPool -Name $SiteName
                Wait-IisAppPoolState -Name $SiteName -ExpectedState 'Started' -TimeoutSeconds $ReadinessTimeoutSeconds
                $live = Invoke-FixedLoopbackProbe -Uri "$($loopbackOrigin.Origin)/health/live" -TimeoutSeconds $ReadinessTimeoutSeconds
                $live.Dispose()
            } -RunAndFinish {
                $timer = [Diagnostics.Stopwatch]::StartNew()
                while ($true) {
                    $status = Invoke-HybridRebuildOperator -OperatorRoot $operatorRoot -ConnectionString $connectionString -ReviewedLegacyPayloads $ReviewedLegacyIndexPayloads -Arguments @('status','--operation',$state.OperationId)
                    if ($status.Completed) { break }
                    if ($status.FailedEmbeddingJobs -gt 0 -or $status.FailedPublishJobs -gt 0) { throw 'hybrid-rebuild-job-failed-hold-retained' }
                    if ($status.PendingItems -eq 0 -and $status.RunningItems -eq 0) {
                        try { [void](Invoke-HybridRebuildOperator -OperatorRoot $operatorRoot -ConnectionString $connectionString -ReviewedLegacyPayloads $ReviewedLegacyIndexPayloads -Arguments @('finish','--operation',$state.OperationId)); break }
                        catch { if ($_.Exception.Message -cne 'corpus-rebuild-full-text-not-ready') { throw } }
                    }
                    if ($timer.Elapsed.TotalSeconds -ge $RebuildTimeoutSeconds) { throw 'hybrid-rebuild-wait-timeout-hold-retained' }
                    Start-Sleep -Milliseconds 1000
                }
            } -Validate {
                if ((Get-HybridPreservedInputFingerprint) -cne $state.PreservedInputFingerprint) { throw 'hybrid-preserved-inputs-changed' }
                Invoke-RequiredLoopbackProbes -Origin $loopbackOrigin.Origin -TimeoutSeconds $ReadinessTimeoutSeconds
            } -ReleaseHold {
                $state.HoldReleaseAttempted = $true
                Write-HybridRebuildJson -Path $statePath -Value $state
                Assert-HybridDeploymentHoldOwner -Path $ValidationHoldPath -ReleaseId $releaseId -OperationId $state.OperationId
                Invoke-DeploymentIndexAdmission -Action { Remove-Item -LiteralPath $ValidationHoldPath -Force }
            }
        }
        catch {
            if ($state.SchemaAttempted -or $state.ContainsKey('Replacement')) {
                if ($attempt.OwnsHold -and (Test-Path -LiteralPath $ValidationHoldPath)) { Set-HybridDeploymentHold -Path $ValidationHoldPath -ReleaseId $holdOwner.ReleaseId -OperationId $holdOwner.OperationId -Permit $false }
                throw "Hybrid deployment requires forward recovery. Current payload/schema/configuration and the hold are retained; never restore old binaries or downgrade automatically. Resume release $releaseId. Failure: $($_.Exception.Message)"
            }
            # No schema command, reset, configuration or payload change has occurred.
            if ($attempt.OwnsHold) {
                if ($attempt.StoppedApplication -and (Get-WebAppPoolState -Name $SiteName).Value -ne 'Started') { Start-IndexCompatibleWebAppPool -Name $SiteName }
                Remove-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $releaseId
                if ($attempt.DisabledInteractiveHost -and $state.InteractiveHostWasEnabled) { Enable-IndexCompatibleOutlookTask -TaskName $InteractiveHostTaskName | Out-Null }
            }
            throw
        }
    }
    Invoke-RequiredLoopbackProbes -Origin $loopbackOrigin.Origin -TimeoutSeconds $ReadinessTimeoutSeconds
    if ($state.InteractiveHostWasEnabled) { Enable-IndexCompatibleOutlookTask -TaskName $InteractiveHostTaskName | Out-Null }
    [ordered]@{ ok=$true; mode='hybrid-rebuild-applied'; commit=$Commit; release_root=$releaseRoot; operation_id=$state.OperationId;
        reset_manifest_hash=$state.ResetManifestHash; schema_target=$contract.Target; deployment_validation_hold='released-after-rebuild-and-preserved-input-validation';
        runtime='offline-BGE-shared-scheduler-load-run-unload'; rollback='forward-only; original payload/configuration retained for inspection' } | ConvertTo-Json
}

function Invoke-HybridPassageIisPatch {
    param([string]$SourceRoot, [string]$Commit, [string]$PredecessorRelease, [string]$ResumeRelease,
        [string]$ExpectedCandidateHash='', [string]$ExpectedOperatorHash='')
    $connectionString=Get-DeploymentSqlConnectionString
    $configurationPath=Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json'
    $releaseId=if ($ResumeRelease) { $ResumeRelease } else { '{0}-{1}-hybridpatch' -f [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ'),$Commit.Substring(0,12) }
    $releaseRoot=Join-Path $IncrementalRecoveryRoot $releaseId
    $bindingPath=Join-Path $releaseRoot 'patch-binding.json'
    $progressPath=Join-Path $releaseRoot 'patch-progress.json'
    $candidateRoot=Join-Path $releaseRoot 'candidate'
    $operatorRoot=Join-Path $releaseRoot 'operator'
    $previousRoot=Join-Path $releaseRoot 'previous'
    $candidateConfig=Join-Path $releaseRoot 'candidate-config.json'
    $contract=Get-HybridPassageMigrationContract
    Assert-NotReparsePoint -Path $CanonicalLiveRoot -Message 'hybrid-patch-live-root-unsafe'
    Assert-NotReparsePoint -Path $IncrementalRecoveryRoot -Message 'hybrid-patch-recovery-root-unsafe'
    Assert-NotReparsePoint -Path $configurationPath -Message 'hybrid-patch-configuration-unsafe'
    if ($ResumeRelease) {
        if ($ResumeRelease -notmatch '^\d{8}T\d{6}Z-[0-9a-f]{12}-hybridpatch$') { throw 'hybrid-patch-resume-release-invalid' }
        foreach ($path in @($releaseRoot,$bindingPath,$progressPath,$operatorRoot,$candidateConfig)) {
            Assert-NotReparsePoint -Path $path -Message 'hybrid-patch-resume-path-unsafe'
        }
        foreach ($path in @($candidateRoot,$previousRoot,$CanonicalDeployRoot)) {
            if (Test-Path -LiteralPath $path) { Assert-NotReparsePoint -Path $path -Message 'hybrid-patch-payload-root-unsafe' }
        }
        $binding=Get-Content -LiteralPath $bindingPath -Raw | ConvertFrom-Json -AsHashtable
        Assert-ReviewedLegacyIndexBinding $binding
        $progress=Get-Content -LiteralPath $progressPath -Raw | ConvertFrom-Json -AsHashtable
        foreach ($field in @('Version','ReleaseId','Commit','OperationId','TargetEpoch','ManifestHash','Predecessor',
            'CandidateHash','OperatorHash','ConfigurationHash','PreservedInputFingerprint')) {
            if (-not $binding.ContainsKey($field)) { throw 'hybrid-patch-binding-incomplete' }
        }
        foreach ($field in @('ActivationIntent','HoldReleaseAttempted','HoldReleased')) {
            if (-not $progress.ContainsKey($field) -or $progress[$field] -isnot [bool]) { throw 'hybrid-patch-progress-ambiguous' }
        }
        if ($binding.Version -ne 1 -or $binding.ReleaseId -cne $releaseId -or $binding.Commit -cne $Commit -or
            $binding.Commit -cnotmatch ('^' + [Regex]::Escape(($releaseId -split '-')[1]) + '[0-9a-f]{28}$')) {
            throw 'hybrid-patch-resume-identity-mismatch'
        }
        $predecessor=$binding.Predecessor
        Assert-HybridPatchPacket -RecoveryRoot $IncrementalRecoveryRoot -Binding $predecessor -ConnectionString $connectionString
        if ($binding.OperationId -cne $predecessor.OperationId -or $binding.TargetEpoch -cne $predecessor.TargetEpoch -or
            $binding.ManifestHash -cne $predecessor.ManifestHash -or
            $binding.PreservedInputFingerprint -cne $predecessor.PreservedInputFingerprint -or
            $binding.ConfigurationHash -cne $predecessor.ActivatedConfigHash) { throw 'hybrid-patch-resume-binding-mismatch' }
        if ((Get-HybridPayloadFingerprint -Path $operatorRoot) -cne $binding.OperatorHash -or
            (Get-FileHash -LiteralPath $candidateConfig).Hash -cne $binding.ConfigurationHash) { throw 'hybrid-patch-resume-payload-changed' }
        if (Test-Path -LiteralPath $candidateRoot) {
            if ((Get-HybridPayloadFingerprint -Path $candidateRoot) -cne $binding.CandidateHash) { throw 'hybrid-patch-candidate-changed' }
        }
    }
    else {
        if (Test-Path -LiteralPath $releaseRoot) { throw 'hybrid-patch-release-already-exists' }
        $predecessor=Get-HybridPatchBinding -RecoveryRoot $IncrementalRecoveryRoot -ReleaseId $PredecessorRelease -ConnectionString $connectionString
        Assert-HybridMigrationHistory -OriginalHistory $predecessor.OriginalHistory -CurrentHistory @(Get-AppliedMigrationIds)
        if (@(Get-AppliedMigrationIds)[-1] -cne $contract.Target) { throw 'hybrid-patch-schema-mismatch' }
        Assert-HybridDeploymentHoldOwner -Path $ValidationHoldPath -ReleaseId $predecessor.ReleaseId -OperationId $predecessor.OperationId
        if ((Get-HybridPayloadFingerprint -Path $CanonicalDeployRoot) -cne $predecessor.CandidateHash -or
            (Get-FileHash -LiteralPath $configurationPath).Hash -cne $predecessor.ActivatedConfigHash -or
            (Get-HybridPreservedInputFingerprint) -cne $predecessor.PreservedInputFingerprint) { throw 'hybrid-patch-live-binding-changed' }
        New-Item -ItemType Directory -Path $releaseRoot | Out-Null
        Copy-Item -LiteralPath $configurationPath -Destination $candidateConfig
        & dotnet publish (Join-Path $SourceRoot 'src/FluxKnowledge.Web/FluxKnowledge.Web.csproj') -c Release --no-restore --nologo -o $candidateRoot | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'hybrid-patch-web-publish-failed' }
        & dotnet publish (Join-Path $SourceRoot 'src/FluxKnowledge.Cli/FluxKnowledge.Cli.csproj') -c Release --no-restore --nologo -o $operatorRoot | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'hybrid-patch-operator-publish-failed' }
        Test-ApplicationPayload -Path $candidateRoot
        Assert-NotReparsePoint -Path $candidateRoot -Message 'hybrid-patch-candidate-root-unsafe'
        $candidateHash=Get-HybridPayloadFingerprint -Path $candidateRoot
        $operatorHash=Get-HybridPayloadFingerprint -Path $operatorRoot
        if ($candidateHash -cne $ExpectedCandidateHash -or $operatorHash -cne $ExpectedOperatorHash) {
            throw 'hybrid-patch-reviewed-payload-hash-mismatch'
        }
        $binding=@{
            Version=1; ReleaseId=$releaseId; Commit=$Commit; OperationId=$predecessor.OperationId
            ReviewedLegacyIndexPayloads=@($ReviewedLegacyIndexPayloads)
            TargetEpoch=$predecessor.TargetEpoch; ManifestHash=$predecessor.ManifestHash; Predecessor=$predecessor
            CandidateHash=$candidateHash; OperatorHash=$operatorHash
            ConfigurationHash=(Get-FileHash -LiteralPath $candidateConfig).Hash
            PreservedInputFingerprint=$predecessor.PreservedInputFingerprint
        }
        Write-HybridRebuildJson -Path $bindingPath -Value $binding
        $progress=@{ ActivationIntent=$false; HoldReleaseAttempted=$false; HoldReleased=$false }
        Write-HybridRebuildJson -Path $progressPath -Value $progress
    }
    $predecessor=$binding.Predecessor
    Assert-HybridMigrationHistory -OriginalHistory $predecessor.OriginalHistory -CurrentHistory @(Get-AppliedMigrationIds)
    if (@(Get-AppliedMigrationIds)[-1] -cne $contract.Target -or
        (Get-FileHash -LiteralPath $configurationPath).Hash -cne $binding.ConfigurationHash) { throw 'hybrid-patch-runtime-binding-changed' }
    $holdPresent=Test-Path -LiteralPath $ValidationHoldPath
    if (-not $holdPresent -and -not $progress.HoldReleaseAttempted) { throw 'hybrid-patch-hold-missing' }
    $oldOwner=@{ ReleaseId=$predecessor.ReleaseId; OperationId=$binding.OperationId }
    $newOwner=@{ ReleaseId=$releaseId; OperationId=$binding.OperationId }
    if ($holdPresent) {
        $value=Get-Content -LiteralPath $ValidationHoldPath -Raw | ConvertFrom-Json -AsHashtable
        if ($value -is [string] -and $value -ceq $predecessor.ReleaseId) {
            Set-HybridDeploymentHold -Path $ValidationHoldPath -ReleaseId $oldOwner.ReleaseId -OperationId $oldOwner.OperationId -Permit $false
        }
        else { Set-HybridDeploymentHold -Path $ValidationHoldPath -ReleaseId $newOwner.ReleaseId -OperationId $newOwner.OperationId -Permit $false }
        if ((Get-HybridPreservedInputFingerprint) -cne $binding.PreservedInputFingerprint) { throw 'hybrid-patch-preserved-inputs-changed' }
    }
    $models=Invoke-HybridRebuildOperator -OperatorRoot $operatorRoot -ConnectionString $connectionString -ReviewedLegacyPayloads $ReviewedLegacyIndexPayloads -Arguments @('verify-models')
    if (-not $models.Verified -or -not $models.Offline) { throw 'hybrid-patch-offline-model-verification-failed' }
    $status=Invoke-HybridRebuildOperator -OperatorRoot $operatorRoot -ConnectionString $connectionString -ReviewedLegacyPayloads $ReviewedLegacyIndexPayloads -Arguments @('status','--operation',$binding.OperationId)
    if (-not $status.Committed -or $status.ManifestHash -cne $binding.ManifestHash -or
        [string]$status.TargetEpoch -cne [string]$binding.TargetEpoch) { throw 'hybrid-patch-operation-receipt-mismatch' }
    if ($status.FailedEmbeddingJobs -gt 0 -or $status.FailedPublishJobs -gt 0) { throw 'hybrid-patch-existing-job-failure' }
    if (-not $holdPresent) {
        if (-not $progress.HoldReleaseAttempted -or -not $status.Completed -or
            (Get-HybridPayloadFingerprint -Path $CanonicalDeployRoot) -cne $binding.CandidateHash) { throw 'hybrid-patch-hold-missing' }
        Invoke-RequiredLoopbackProbes -Origin $loopbackOrigin.Origin -TimeoutSeconds $ReadinessTimeoutSeconds
        $progress.HoldReleased=$true; Write-HybridRebuildJson -Path $progressPath -Value $progress
    }
    else {
        try {
            Disable-ScheduledTask -TaskName $InteractiveHostTaskName | Out-Null
            Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
            if ((Get-WebAppPoolState -Name $SiteName).Value -eq 'Stopped' -and (Test-Path -LiteralPath $CanonicalDeployRoot)) {
                Assert-NotReparsePoint -Path $CanonicalDeployRoot -Message 'hybrid-patch-recovery-payload-root-unsafe'
                $compatibleHash='partial-candidate'
                if (@(Get-ChildItem -LiteralPath $CanonicalDeployRoot -File -Recurse -Force).Count -gt 0) {
                    $compatibleHash=Get-HybridPayloadFingerprint -Path $CanonicalDeployRoot
                }
                if ($compatibleHash -eq $predecessor.CandidateHash -or $compatibleHash -eq $binding.CandidateHash) {
                    # The committed worker may have died while holding a native batch.
                    # Start only this verified payload under deny-all so its existing
                    # owner-recovery loop can release capacity, then drain it normally.
                    Start-IndexCompatibleWebAppPool -Name $SiteName
                    Wait-IisAppPoolState -Name $SiteName -ExpectedState 'Started' -TimeoutSeconds $ReadinessTimeoutSeconds
                    $recoveryLive=Invoke-FixedLoopbackProbe -Uri "$($loopbackOrigin.Origin)/health/live" -TimeoutSeconds $ReadinessTimeoutSeconds
                    $recoveryLive.Dispose()
                }
            }
            Stop-HybridIisAfterGpuDrain
            if ((Get-HybridPreservedInputFingerprint) -cne $binding.PreservedInputFingerprint) { throw 'hybrid-patch-preserved-inputs-changed' }
            if (-not $progress.ActivationIntent) {
                $progress.ActivationIntent=$true
                Write-HybridRebuildJson -Path $progressPath -Value $progress
            }
            if (Test-Path -LiteralPath $previousRoot) {
                Assert-NotReparsePoint -Path $previousRoot -Message 'hybrid-patch-previous-root-unsafe'
                if ((Get-HybridPayloadFingerprint -Path $previousRoot) -cne $predecessor.CandidateHash) { throw 'hybrid-patch-previous-payload-changed' }
            }
            if (Test-Path -LiteralPath $candidateRoot) { Assert-NotReparsePoint -Path $candidateRoot -Message 'hybrid-patch-candidate-root-unsafe' }
            if (Test-Path -LiteralPath $CanonicalDeployRoot) { Assert-NotReparsePoint -Path $CanonicalDeployRoot -Message 'hybrid-patch-live-root-unsafe' }
            $liveHash=if (Test-Path -LiteralPath $CanonicalDeployRoot) {
                if (@(Get-ChildItem -LiteralPath $CanonicalDeployRoot -Recurse -File -Force).Count -eq 0) { 'partial-candidate' }
                else { Get-HybridPayloadFingerprint -Path $CanonicalDeployRoot }
            } else { $null }
            if ($liveHash -cne $binding.CandidateHash) {
                $partial=$liveHash -and $liveHash -cne $predecessor.CandidateHash
                if ($partial -and (-not $progress.ActivationIntent -or -not (Test-Path -LiteralPath $previousRoot) -or
                    -not (Test-Path -LiteralPath $candidateRoot))) {
                    throw 'hybrid-patch-unrecognised-live-payload'
                }
                if ($liveHash -ceq $predecessor.CandidateHash -and (Test-Path -LiteralPath $previousRoot)) { throw 'hybrid-patch-duplicate-old-payload' }
                if (-not $liveHash -and -not (Test-Path -LiteralPath $previousRoot)) { throw 'hybrid-patch-live-payload-missing' }
                if (-not (Test-Path -LiteralPath $candidateRoot) -or
                    (Get-HybridPayloadFingerprint -Path $candidateRoot) -cne $binding.CandidateHash) { throw 'hybrid-patch-candidate-missing-or-changed' }
                if ($liveHash -ceq $predecessor.CandidateHash) { Move-Item -LiteralPath $CanonicalDeployRoot -Destination $previousRoot }
                if ($partial) {
                    Assert-CanonicalPath -RequestedPath $CanonicalDeployRoot -ExpectedPath 'I:\FluxKnowledge\App' -Message 'hybrid-patch-live-path-unsafe'
                    Assert-NotReparsePoint -Path $CanonicalLiveRoot -Message 'hybrid-patch-live-root-unsafe'
                    Assert-NotReparsePoint -Path $CanonicalDeployRoot -Message 'hybrid-patch-live-root-unsafe'
                    foreach ($item in @(Get-ChildItem -LiteralPath $CanonicalDeployRoot -Recurse -Force)) {
                        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'hybrid-patch-partial-payload-reparse-point' }
                    }
                    # Replay must copy every candidate byte, even if an interrupted
                    # file has the expected size and timestamp.
                    $copyOutput=@(& robocopy $candidateRoot $CanonicalDeployRoot /MIR /IS /IT /IM /COPY:DAT /DCOPY:DAT /XJ /R:0 /W:0 /NFL /NDL /NP 2>&1)
                    if ($LASTEXITCODE -gt 7) { throw 'hybrid-patch-partial-copy-failed' }
                    Test-ApplicationPayload -Path $CanonicalDeployRoot
                    Assert-ApplicationPayloadReadAccess -Path $CanonicalDeployRoot
                }
                else { Invoke-CandidatePayloadActivation -CandidateRoot $candidateRoot -ApplicationRoot $CanonicalDeployRoot }
            }
            if ((Get-HybridPayloadFingerprint -Path $CanonicalDeployRoot) -cne $binding.CandidateHash -or
                (Get-HybridPayloadFingerprint -Path $previousRoot) -cne $predecessor.CandidateHash) { throw 'hybrid-patch-activation-unproven' }
            Move-HybridReplacementHold -Path $ValidationHoldPath -Binding $predecessor -ReleaseId $releaseId -OperationId $binding.OperationId
            Invoke-DeploymentIndexAdmission -Roles @('Web') -Action { Set-HybridDeploymentHold -Path $ValidationHoldPath -ReleaseId $newOwner.ReleaseId -OperationId $newOwner.OperationId -Permit $true }
            Start-IndexCompatibleWebAppPool -Name $SiteName
            Wait-IisAppPoolState -Name $SiteName -ExpectedState 'Started' -TimeoutSeconds $ReadinessTimeoutSeconds
            $live=Invoke-FixedLoopbackProbe -Uri "$($loopbackOrigin.Origin)/health/live" -TimeoutSeconds $ReadinessTimeoutSeconds
            $live.Dispose()
            $timer=[Diagnostics.Stopwatch]::StartNew()
            while ($true) {
                $status=Invoke-HybridRebuildOperator -OperatorRoot $operatorRoot -ConnectionString $connectionString -ReviewedLegacyPayloads $ReviewedLegacyIndexPayloads -Arguments @('status','--operation',$binding.OperationId)
                if ($status.Completed) { break }
                if ($status.FailedEmbeddingJobs -gt 0 -or $status.FailedPublishJobs -gt 0) { throw 'hybrid-patch-rebuild-job-failed-hold-retained' }
                if ($status.PendingItems -eq 0 -and $status.RunningItems -eq 0) {
                    try { [void](Invoke-HybridRebuildOperator -OperatorRoot $operatorRoot -ConnectionString $connectionString -ReviewedLegacyPayloads $ReviewedLegacyIndexPayloads -Arguments @('finish','--operation',$binding.OperationId)); break }
                    catch { if ($_.Exception.Message -cne 'corpus-rebuild-full-text-not-ready') { throw } }
                }
                if ($timer.Elapsed.TotalSeconds -ge $RebuildTimeoutSeconds) { throw 'hybrid-patch-wait-timeout-hold-retained' }
                Start-Sleep -Milliseconds 1000
            }
            Assert-HybridPatchPacket -RecoveryRoot $IncrementalRecoveryRoot -Binding $predecessor -ConnectionString $connectionString
            if ((Get-HybridPreservedInputFingerprint) -cne $binding.PreservedInputFingerprint) { throw 'hybrid-patch-preserved-inputs-changed' }
            Invoke-RequiredLoopbackProbes -Origin $loopbackOrigin.Origin -TimeoutSeconds $ReadinessTimeoutSeconds
            $progress.HoldReleaseAttempted=$true; Write-HybridRebuildJson -Path $progressPath -Value $progress
            Assert-HybridDeploymentHoldOwner -Path $ValidationHoldPath -ReleaseId $newOwner.ReleaseId -OperationId $newOwner.OperationId
            Invoke-DeploymentIndexAdmission -Action { Remove-Item -LiteralPath $ValidationHoldPath -Force }
            $progress.HoldReleased=$true; Write-HybridRebuildJson -Path $progressPath -Value $progress
        }
        catch {
            if (Test-Path -LiteralPath $ValidationHoldPath) {
                $value=Get-Content -LiteralPath $ValidationHoldPath -Raw | ConvertFrom-Json -AsHashtable
                if ($value -is [string] -and $value -ceq $predecessor.ReleaseId) {
                    Set-HybridDeploymentHold -Path $ValidationHoldPath -ReleaseId $oldOwner.ReleaseId -OperationId $oldOwner.OperationId -Permit $false
                }
                else { Set-HybridDeploymentHold -Path $ValidationHoldPath -ReleaseId $newOwner.ReleaseId -OperationId $newOwner.OperationId -Permit $false }
            }
            throw "Hybrid forward patch requires exact-release recovery $releaseId; no schema/reset/checkpoint change or old-payload restore. Failure: $($_.Exception.Message)"
        }
    }
    if ($predecessor.InteractiveHostWasEnabled) { Enable-IndexCompatibleOutlookTask -TaskName $InteractiveHostTaskName | Out-Null }
    [ordered]@{ ok=$true; mode='hybrid-forward-patch-applied'; commit=$Commit; release_root=$releaseRoot;
        operation_id=$binding.OperationId; target_epoch=$binding.TargetEpoch; manifest_hash=$binding.ManifestHash;
        deployment_validation_hold='released-after-same-operation-rebuild-and-input-validation' } | ConvertTo-Json
}

function Assert-StoppedPoolRecoveryBaseline {
    if ((Get-WebAppPoolState -Name $SiteName).Value -ne 'Stopped') {
        throw 'The FluxKnowledge pool must be stopped for explicit stopped-pool recovery.'
    }
    $appcmd = Join-Path $env:SystemRoot 'System32/inetsrv/appcmd.exe'
    if (@(Get-HybridIisWorkerIds -AppCmdPath $appcmd -PoolName $SiteName).Count -ne 0) {
        throw 'Stopped-pool recovery requires proof that no FluxKnowledge worker remains.'
    }
}

function Get-RepositoryRecoveryTaskObservation {
    $task=@(Get-ScheduledTask -TaskName $InteractiveHostTaskName -TaskPath '\' -ErrorAction Stop)
    if ($task.Count -ne 1) { throw 'repository-recovery-task-identity-ambiguous' }
    $xml=Export-ScheduledTask -TaskName $InteractiveHostTaskName -TaskPath '\' -ErrorAction Stop
    $document=[xml]$xml
    $namespaces=[Xml.XmlNamespaceManager]::new($document.NameTable)
    $namespaces.AddNamespace('t', $document.DocumentElement.NamespaceURI)
    $enabled=$document.SelectSingleNode('/t:Task/t:Settings/t:Enabled', $namespaces)
    if ($null -ne $enabled) { [void]$enabled.ParentNode.RemoveChild($enabled) }
    $launcher='E:\Codex Workspaces\Scripts\Outlook\run-outlook-hidden.vbs'
    $actions=@($document.SelectNodes('/t:Task/t:Actions/t:Exec', $namespaces))
    if ($actions.Count -ne 1 -or $actions[0].Command -notmatch '(?i)(^|\\)wscript\.exe$' -or
        $actions[0].Arguments -cne ('//B //NoLogo "'+$launcher+'"')) { throw 'repository-recovery-hidden-launcher-action-changed' }
    Assert-NotReparsePoint -Path $launcher -Message 'repository-recovery-launcher-path-unsafe'
    return [ordered]@{ Enabled=[bool]$task[0].Settings.Enabled; Xml=[string]$xml;
        IdentityHash=(Get-RepositoryRecoveryValueHash $document.OuterXml); LauncherPath=$launcher;
        LauncherSha256=(Get-FileHash -LiteralPath $launcher -Algorithm SHA256).Hash; State=[string]$task[0].State }
}

function Get-RepositoryRecoveryCompanionConnectionString {
    $path=Join-Path (Split-Path -Parent $InteractiveHostRoot) 'appsettings.Production.json'
    Assert-NotReparsePoint -Path $path -Message 'repository-recovery-companion-configuration-path-unsafe'
    $configuration=Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    $text=[string]$configuration.ConnectionStrings.FluxKnowledge
    if ([string]::IsNullOrWhiteSpace($text)) { throw 'repository-recovery-companion-configuration-incomplete' }
    return ConvertTo-DeploymentValidationConnectionString $text
}

function Assert-RepositoryRecoveryTaskIdentity($Binding, [bool]$RequireOriginalPolicy) {
    $actual=Get-RepositoryRecoveryTaskObservation
    if ($actual.IdentityHash -cne $Binding.OriginalTask.IdentityHash -or $actual.LauncherSha256 -cne $Binding.LauncherSha256 -or
        ($RequireOriginalPolicy -and $actual.Enabled -ne $Binding.OriginalTask.Enabled)) { throw 'repository-recovery-task-or-launcher-drift' }
    return $actual
}

function Assert-RepositoryRecoveryPayloadHash([string]$Path, [string]$Expected) {
    Assert-NotReparsePoint -Path $Path -Message 'repository-recovery-payload-path-unsafe'
    if ((Get-HybridPayloadFingerprint -Path $Path) -cne $Expected) { throw "repository-recovery-payload-drift: $Path" }
}

function Assert-RepositoryRecoveryCandidateCommit([string]$Path, [string]$Commit) {
    $assemblies=@(Get-ChildItem -LiteralPath $Path -Filter 'FluxKnowledge*.dll' -File)
    if ($assemblies.Count -eq 0) { throw 'repository-recovery-candidate-assemblies-missing' }
    foreach ($assembly in $assemblies) {
        if ([Diagnostics.FileVersionInfo]::GetVersionInfo($assembly.FullName).ProductVersion -cnotmatch ('\+'+$Commit+'$')) {
            throw "repository-recovery-candidate-commit-mismatch: $($assembly.Name)"
        }
    }
}

function Assert-RepositoryRecoveryNewWorker($Row, [DateTime]$CandidateStartedUtc) {
    if ($Row.ProcessId -le 0 -or !$Row.ProcessStartedAtUtc) { throw 'repository-recovery-new-worker-process-identity-drift' }
    $expectedStart=([DateTimeOffset]$Row.ProcessStartedAtUtc).UtcDateTime
    $process=Get-Process -Id $Row.ProcessId -ErrorAction Stop
    if ($process.StartTime.ToUniversalTime() -ne $expectedStart -or
        $process.StartTime.ToUniversalTime() -lt $CandidateStartedUtc) { throw 'repository-recovery-new-worker-process-identity-drift' }
    $iisIds=@(Get-HybridIisWorkerIds -AppCmdPath (Join-Path $env:SystemRoot 'System32/inetsrv/appcmd.exe') -PoolName $SiteName)
    $visited=[Collections.Generic.HashSet[int]]::new(); $id=[int]$Row.ProcessId
    $chain=[Collections.Generic.List[object]]::new(); $childCreated=$null
    while ($true) {
        if (!$visited.Add($id)) { throw 'repository-recovery-new-worker-owner-unverified' }
        $child=@(Get-CimInstance Win32_Process -Filter "ProcessId = $id" -ErrorAction Stop)
        if ($child.Count -ne 1 -or $child[0].ProcessId -ne $id -or !$child[0].CreationDate) {
            throw 'repository-recovery-new-worker-owner-unverified'
        }
        $created=$child[0].CreationDate.ToUniversalTime()
        if ($created -lt $CandidateStartedUtc -or ($null -ne $childCreated -and $created -gt $childCreated)) {
            throw 'repository-recovery-new-worker-owner-unverified'
        }
        $chain.Add(@{ProcessId=$id;Created=$created;ParentProcessId=$child[0].ParentProcessId})
        if ($id -in $iisIds) { break }
        if ($child[0].ParentProcessId -eq 0) { throw 'repository-recovery-new-worker-owner-unverified' }
        $childCreated=$created
        $id=[int]$child[0].ParentProcessId
    }
    # WMI CreationDate has microsecond precision. Keep the exact native start
    # check as well, and rebind every observed hop before exempting its evidence.
    if ($chain[0].Created -ne $expectedStart.AddTicks(-($expectedStart.Ticks % 10))) {
        throw 'repository-recovery-new-worker-process-identity-drift'
    }
    foreach ($identity in $chain) {
        $observed=@(Get-CimInstance Win32_Process -Filter "ProcessId = $($identity.ProcessId)" -ErrorAction Stop)
        if ($observed.Count -ne 1 -or $observed[0].ProcessId -ne $identity.ProcessId -or
            !$observed[0].CreationDate -or $observed[0].CreationDate.ToUniversalTime() -ne $identity.Created -or
            $observed[0].ParentProcessId -ne $identity.ParentProcessId) { throw 'repository-recovery-new-worker-owner-unverified' }
        if ($identity.ProcessId -eq $Row.ProcessId -and (!$observed[0].ExecutablePath -or
            (Get-FileHash -LiteralPath $observed[0].ExecutablePath -Algorithm SHA256).Hash -ine $Row.ExecutableFingerprint)) {
            throw 'repository-recovery-new-worker-executable-drift'
        }
    }
    if ($id -notin @(Get-HybridIisWorkerIds -AppCmdPath (Join-Path $env:SystemRoot 'System32/inetsrv/appcmd.exe') -PoolName $SiteName)) {
        throw 'repository-recovery-new-worker-owner-unverified'
    }
    if ((Get-Process -Id $Row.ProcessId -ErrorAction Stop).StartTime.ToUniversalTime() -ne $expectedStart) {
        throw 'repository-recovery-new-worker-process-identity-drift'
    }
}

function Invoke-RepositoryRecoveryIisUpdate {
    param([Parameter(Mandatory)][string]$SourceRoot, [Parameter(Mandatory)][string]$Commit, [string]$ExistingRelease='',
        [switch]$ResumePrepared, [switch]$InspectPrepared, [switch]$ResumeActivation, [switch]$InspectActivation,
        [string]$CancelledQueryTaskId='', [string]$ExpectedCancelledQueryTaskSha256='')
    if ($ResumePrepared -and $ResumeActivation) { throw 'repository-recovery-ambiguous-continuation' }
    if (($ResumePrepared -or $ResumeActivation) -and !$ExistingRelease) { throw 'repository-recovery-continuation-requires-exact-release' }
    if ($CancelledQueryTaskId -or $ExpectedCancelledQueryTaskSha256) {
        $queryId=[Guid]::Empty
        if (!$ResumeActivation -or ![Guid]::TryParseExact($CancelledQueryTaskId,'D',[ref]$queryId) -or
            $queryId -eq [Guid]::Empty -or $ExpectedCancelledQueryTaskSha256 -cnotmatch '^[0-9A-F]{64}$') {
            throw 'repository-recovery-cancelled-query-requires-exact-activation-identity-and-hash'
        }
    }
    if ($ExistingRelease) {
        $releaseRoot=Join-Path $IncrementalRecoveryRoot $ExistingRelease
        foreach ($root in @($CanonicalLiveRoot,$CanonicalRecoveryRoot,$IncrementalRecoveryRoot,$releaseRoot)) {
            Assert-NotReparsePoint -Path $root -Message 'repository-recovery-release-root-unsafe'
        }
        $receiptPath=Join-Path $releaseRoot 'repository-recovery-receipt.json'
        $saved=Read-RepositoryRecoveryReleaseReceipt $receiptPath; $binding=$saved.Binding
        Assert-ReviewedLegacyIndexBinding $binding
        $continuationOperator=if ($saved.ContainsKey('PreparedContinuation') -and $null -ne $saved.PreparedContinuation) { $saved.PreparedContinuation.operator_commit } else { '' }
        $activationOperator=if ($saved.ContainsKey('ActivationContinuation') -and $null -ne $saved.ActivationContinuation) { $saved.ActivationContinuation.operator_commit } else { '' }
        if ($binding.ReleaseId -cne $ExistingRelease -or
            (!$ResumePrepared -and !$ResumeActivation -and $binding.Commit -cne $Commit -and $continuationOperator -cne $Commit -and $activationOperator -cne $Commit)) { throw 'repository-recovery-release-commit-drift' }
        if ($ResumePrepared) { Assert-RepositoryRecoveryPreparedReceipt $saved }
        if ($ResumeActivation) { Assert-RepositoryRecoveryActivationReceipt $saved }
    } else {
        if (Test-Path -LiteralPath $ValidationHoldPath) { throw 'repository-recovery-existing-hold; reconcile its exact release before a new deployment.' }
        $original=Get-RepositoryRecoveryDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)
        Assert-RepositoryRecoveryMigrationBaseline $original -RequireOriginal
        $releaseId=[DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ')+'-'+$Commit.Substring(0,12)+'-repositoryrecovery'
        if (!(Test-Path -LiteralPath $IncrementalRecoveryRoot)) { [void](New-Item -ItemType Directory -Path $IncrementalRecoveryRoot) }
        Assert-NotReparsePoint -Path $IncrementalRecoveryRoot -Message 'repository-recovery-release-parent-unsafe'
        $releaseRoot=Join-Path $IncrementalRecoveryRoot $releaseId
        if (Test-Path -LiteralPath $releaseRoot) { throw 'repository-recovery-release-already-exists' }
        [void](New-Item -ItemType Directory -Path $releaseRoot)
        $receiptPath=Join-Path $releaseRoot 'repository-recovery-receipt.json'
    }
    $paths=[ordered]@{ ReleaseRoot=$releaseRoot; ApplicationRoot=$CanonicalDeployRoot; CandidateRoot=(Join-Path $releaseRoot 'candidate');
        PreviousRoot=(Join-Path $releaseRoot 'previous'); FailedRoot=(Join-Path $releaseRoot 'failed'); CompanionRoot=$InteractiveHostRoot;
        CompanionCandidateRoot=(Join-Path $releaseRoot 'candidate-interactive-host'); CompanionPreviousRoot=(Join-Path $releaseRoot 'previous-interactive-host');
        HoldPath=$ValidationHoldPath }
    $configurationPath=Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json'
    $companionConfigurationPath=Join-Path (Split-Path -Parent $InteractiveHostRoot) 'appsettings.Production.json'
    if (!$ExistingRelease) {
        & dotnet publish (Join-Path $SourceRoot 'src/FluxKnowledge.Web/FluxKnowledge.Web.csproj') -c Release --no-restore --nologo -o $paths.CandidateRoot
        if ($LASTEXITCODE -ne 0) { throw 'repository-recovery-web-publish-failed' }
        Test-ApplicationPayload $paths.CandidateRoot
        Publish-InteractiveHostCandidate -SourceRoot $SourceRoot -CandidateRoot $paths.CompanionCandidateRoot
        Assert-RepositoryRecoveryCandidateCommit $paths.CandidateRoot $Commit
        Assert-RepositoryRecoveryCandidateCommit $paths.CompanionCandidateRoot $Commit
        $contract=Get-RepositoryRecoveryMigrationContract
        $sqlPath=Join-Path $releaseRoot 'repository-recovery-up.sql'
        & dotnet ef migrations script $contract.Baseline $contract.Target --configuration Release --no-build `
            --project (Join-Path $SourceRoot 'src/FluxKnowledge.Infrastructure.SqlServer/FluxKnowledge.Infrastructure.SqlServer.csproj') `
            --startup-project (Join-Path $SourceRoot 'src/FluxKnowledge.Web/FluxKnowledge.Web.csproj') --output $sqlPath
        if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath $sqlPath -Algorithm SHA256).Hash -cne $contract.UpSha256) { throw 'repository-recovery-generated-script-drift' }
        $task=Get-RepositoryRecoveryTaskObservation
        Assert-RepositoryRecoveryDatabaseMatch (Get-RepositoryRecoveryDatabaseState -ConnectionString (Get-RepositoryRecoveryCompanionConnectionString)) $original
        $binding=[ordered]@{ ReleaseId=$releaseId; OperationId=[Guid]::NewGuid().ToString('D'); Commit=$Commit; Paths=$paths;
            ReviewedLegacyIndexPayloads=@($ReviewedLegacyIndexPayloads);
            OriginalDatabase=$original; TargetDatabase=(Get-RepositoryRecoveryTargetState $original); MigrationSha256=$contract.UpSha256;
            OriginalTask=$task; OriginalIis=(Get-IncrementalIisHostingSettings); ConfigurationSha256=(Get-FileHash -LiteralPath $configurationPath).Hash;
            CompanionConfigurationSha256=(Get-FileHash -LiteralPath $companionConfigurationPath).Hash;
            LauncherSha256=$task.LauncherSha256; Retained=$null;
            Payloads=[ordered]@{ OriginalWeb=(Get-HybridPayloadFingerprint $paths.ApplicationRoot); CandidateWeb=(Get-HybridPayloadFingerprint $paths.CandidateRoot);
                OriginalCompanion=(Get-HybridPayloadFingerprint $paths.CompanionRoot); CandidateCompanion=(Get-HybridPayloadFingerprint $paths.CompanionCandidateRoot) } }
    }
    if ((Get-RepositoryRecoveryValueHash $binding.Paths) -cne (Get-RepositoryRecoveryValueHash $paths)) { throw 'repository-recovery-release-path-binding-drift' }
    $acknowledgedQuery=$null
    if ($CancelledQueryTaskId) {
        $acknowledgedQuery=Get-RepositoryRecoveryCancelledQueryTaskProof -ConnectionString (Get-DeploymentSqlConnectionString) -Projection $binding.Retained.Projection -TaskId ([Guid]$CancelledQueryTaskId) -ExpectedSha256 $ExpectedCancelledQueryTaskSha256
    } elseif ($ExistingRelease -and $saved.ContainsKey('ActivationContinuation') -and $null -ne $saved.ActivationContinuation -and $saved.ActivationContinuation.ContainsKey('cancelled_query_task')) {
        $acknowledgedQuery=$saved.ActivationContinuation.cancelled_query_task
    }
    $runtime=@{ StartedUtc=[DateTime]::MaxValue }
    $assertHold={ Assert-HybridDeploymentHoldOwner -Path $ValidationHoldPath -ReleaseId $binding.ReleaseId -OperationId ([Guid]$binding.OperationId)
        if ((Get-Content -LiteralPath $ValidationHoldPath -Raw) -cne ($binding.ReleaseId | ConvertTo-Json -Compress)) {
            throw 'repository-recovery-hold-must-deny-all-admissions'
        } }.GetNewClosure()
    $assertConfiguration={
        Assert-NotReparsePoint -Path $configurationPath -Message 'repository-recovery-configuration-path-unsafe'
        Assert-NotReparsePoint -Path $companionConfigurationPath -Message 'repository-recovery-companion-configuration-path-unsafe'
        if ((Get-FileHash -LiteralPath $configurationPath).Hash -cne $binding.ConfigurationSha256 -or
            (Get-FileHash -LiteralPath $companionConfigurationPath).Hash -cne $binding.CompanionConfigurationSha256) { throw 'repository-recovery-configuration-or-hosting-drift' }
        [void](Assert-RepositoryRecoveryTaskIdentity $binding $false)
    }.GetNewClosure()
    $assertEnvironment={ & $assertConfiguration
        if (!(Test-IisHostingSettingsMatch (Get-IncrementalIisHostingSettings) $binding.OriginalIis)) {
            throw 'repository-recovery-configuration-or-hosting-drift'
        }
    }.GetNewClosure()
    $capture={ Get-RepositoryRecoveryRetainedState -ConnectionString (Get-DeploymentSqlConnectionString) }.GetNewClosure()
    $checkRetained={
        $verifyWorker={ param($row) Assert-RepositoryRecoveryNewWorker $row $runtime.StartedUtc }.GetNewClosure()
        Assert-RepositoryRecoveryRetainedState -Baseline $binding.Retained -Current (Get-RepositoryRecoveryRetainedState `
            -ConnectionString (Get-DeploymentSqlConnectionString) -Projection $binding.Retained.Projection -VerifyNewWorker $verifyWorker -AcknowledgedCancelledQueryTask $acknowledgedQuery)
        if ((Get-RepositoryRecoveryDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)).Columns.Count -eq 2) {
            Assert-RepositoryRecoveryEvidenceEmpty -ConnectionString (Get-DeploymentSqlConnectionString)
        }
    }.GetNewClosure()
    $assertKnownOriginalPoolOwners={
        $appcmd=Join-Path $env:SystemRoot 'System32/inetsrv/appcmd.exe'
        $ids=@(Get-HybridIisWorkerIds -AppCmdPath $appcmd -PoolName $SiteName)
        foreach ($id in $ids) {
            $owner=@(Get-CimInstance Win32_Process -Filter "ProcessId = $id" -ErrorAction Stop)
            if ($owner.Count -ne 1 -or $owner[0].Name -cne 'w3wp.exe' -or !$owner[0].CreationDate) { throw 'repository-recovery-cancelled-query-owner-unverified' }
            $started=(Get-Process -Id $id -ErrorAction Stop).StartTime.ToUniversalTime()
            if ($owner[0].CreationDate.ToUniversalTime() -ne $started.AddTicks(-($started.Ticks % 10))) { throw 'repository-recovery-cancelled-query-owner-unverified' }
            $again=@(Get-CimInstance Win32_Process -Filter "ProcessId = $id" -ErrorAction Stop)
            if ($again.Count -ne 1 -or $again[0].CreationDate -ne $owner[0].CreationDate) { throw 'repository-recovery-cancelled-query-owner-unverified' }
        }
        if ((Get-RepositoryRecoveryValueHash @($ids | Sort-Object)) -cne
            (Get-RepositoryRecoveryValueHash @(Get-HybridIisWorkerIds -AppCmdPath $appcmd -PoolName $SiteName | Sort-Object))) {
            throw 'repository-recovery-cancelled-query-owner-unverified'
        }
    }.GetNewClosure()
    $ports=@{
        CreateHold={ & $assertEnvironment; [void](Assert-RepositoryRecoveryTaskIdentity $binding $true)
            [void](New-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $binding.ReleaseId) }.GetNewClosure()
        AssertHold=$assertHold
        DisableTask={ [void](Assert-RepositoryRecoveryTaskIdentity $binding $false)
            Disable-ScheduledTask -TaskName $InteractiveHostTaskName -TaskPath '\' -ErrorAction Stop | Out-Null }.GetNewClosure()
        AssertTaskDisabled={ $current=Assert-RepositoryRecoveryTaskIdentity $binding $false
            if ($current.Enabled) { throw 'repository-recovery-task-not-disabled' }
            Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds }.GetNewClosure()
        Stop={ & $assertHold; Stop-HybridIisAfterGpuDrain }.GetNewClosure()
        CaptureRetained=$capture
        ReadDatabase={ Get-RepositoryRecoveryDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString) }.GetNewClosure()
        ApplyMigration={ Invoke-RepositoryRecoveryMigrationAttempt -ConnectionString (Get-DeploymentSqlConnectionString) `
            -OriginalState $binding.OriginalDatabase -SqlPath (Join-Path $releaseRoot 'repository-recovery-up.sql') }.GetNewClosure()
        BackupCompanion={ if (!(Test-Path -LiteralPath $paths.CompanionPreviousRoot)) {
                Copy-InteractiveHostPayload -Source $paths.CompanionRoot -Destination $paths.CompanionPreviousRoot
            }
            Assert-RepositoryRecoveryPayloadHash $paths.CompanionPreviousRoot $binding.Payloads.OriginalCompanion }.GetNewClosure()
        Activate={ & $assertConfiguration
            Assert-RepositoryRecoveryPayloadHash $paths.PreviousRoot $binding.Payloads.OriginalWeb
            Assert-RepositoryRecoveryPayloadHash $paths.CandidateRoot $binding.Payloads.CandidateWeb
            Assert-RepositoryRecoveryPayloadHash $paths.CompanionCandidateRoot $binding.Payloads.CandidateCompanion
            Copy-InteractiveHostPayload -Source $paths.CompanionCandidateRoot -Destination $paths.CompanionRoot
            Invoke-CandidatePayloadActivation -CandidateRoot $paths.CandidateRoot -ApplicationRoot $paths.ApplicationRoot }.GetNewClosure()
        Start={ & $assertEnvironment
            Assert-RepositoryRecoveryPayloadHash $paths.ApplicationRoot $binding.Payloads.CandidateWeb
            Assert-RepositoryRecoveryPayloadHash $paths.CompanionRoot $binding.Payloads.CandidateCompanion
            $runtime.StartedUtc=[DateTime]::UtcNow; Start-IndexCompatibleWebAppPool -Name $SiteName
            Wait-IisAppPoolState -Name $SiteName -ExpectedState Started -TimeoutSeconds $ReadinessTimeoutSeconds }.GetNewClosure()
        Validate={ & $assertEnvironment
            Invoke-RequiredLoopbackProbes -Origin $loopbackOrigin.Origin -TimeoutSeconds $ReadinessTimeoutSeconds
            [void](Wait-IncrementalIisPreloadStartup -AfterUtc $runtime.StartedUtc -TimeoutSeconds $ReadinessTimeoutSeconds)
            Assert-RepositoryRecoveryPayloadHash $paths.ApplicationRoot $binding.Payloads.CandidateWeb
            Assert-RepositoryRecoveryPayloadHash $paths.CompanionRoot $binding.Payloads.CandidateCompanion
            Assert-RepositoryRecoveryPayloadHash $paths.PreviousRoot $binding.Payloads.OriginalWeb
            Assert-RepositoryRecoveryPayloadHash $paths.CompanionPreviousRoot $binding.Payloads.OriginalCompanion
            Assert-RepositoryRecoveryDatabaseMatch (Get-RepositoryRecoveryDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)) $binding.TargetDatabase
            & $checkRetained }.GetNewClosure()
        ValidateWebRollback={ if ((Get-WebAppPoolState -Name $SiteName).Value -cne 'Stopped') { throw 'repository-recovery-predecessor-not-stopped' }
            Assert-RepositoryRecoveryPayloadHash $paths.ApplicationRoot $binding.Payloads.OriginalWeb }.GetNewClosure()
        RestoreCompanion={ Assert-RepositoryRecoveryPayloadHash $paths.CompanionPreviousRoot $binding.Payloads.OriginalCompanion
            Assert-NotReparsePoint -Path $paths.CompanionRoot -Message 'repository-recovery-companion-restore-path-unsafe'
            Restore-InteractiveHostPayload -PreviousRoot $paths.CompanionPreviousRoot -LiveRoot $paths.CompanionRoot }.GetNewClosure()
        AssertOriginals={ & $assertEnvironment
            Assert-RepositoryRecoveryPayloadHash $paths.ApplicationRoot $binding.Payloads.OriginalWeb
            Assert-RepositoryRecoveryPayloadHash $paths.CompanionRoot $binding.Payloads.OriginalCompanion }.GetNewClosure()
        ReleaseHold={ Remove-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $binding.ReleaseId }.GetNewClosure()
        PostReleaseProbes={ Invoke-RequiredLoopbackProbes -Origin $loopbackOrigin.Origin -TimeoutSeconds $ReadinessTimeoutSeconds }.GetNewClosure()
        RestoreTaskPolicy={ [void](Assert-RepositoryRecoveryTaskIdentity $binding $false)
            if ($binding.OriginalTask.Enabled) { Enable-IndexCompatibleOutlookTask -TaskName $InteractiveHostTaskName -TaskPath '\' -ErrorAction Stop | Out-Null } }.GetNewClosure()
        AssertCompleted={ & $assertEnvironment; [void](Assert-RepositoryRecoveryTaskIdentity $binding $true)
            if (Test-Path -LiteralPath $ValidationHoldPath) { throw 'repository-recovery-completion-hold-present' }
            Assert-RepositoryRecoveryPayloadHash $paths.ApplicationRoot $binding.Payloads.CandidateWeb
            Assert-RepositoryRecoveryPayloadHash $paths.CompanionRoot $binding.Payloads.CandidateCompanion }.GetNewClosure()
        AssertMigrationLocations={ param([bool]$BeforeDrain=$false)
            & $assertEnvironment
            $poolState=(Get-IncrementalIisHostingSettings).PoolState
            $allowRunning=$BeforeDrain -and $ResumeActivation -and $null -ne $acknowledgedQuery -and $poolState -ceq 'Started'
            if (($poolState -cne 'Stopped' -and !$allowRunning) -or (Test-Path -LiteralPath $paths.PreviousRoot) -or (Test-Path -LiteralPath $paths.FailedRoot)) {
                throw 'repository-recovery-payload-location-or-pool-drift'
            }
            if ($allowRunning) { & $assertKnownOriginalPoolOwners }
            if ($null -ne $acknowledgedQuery -and !$allowRunning -and @(Get-HybridIisWorkerIds -AppCmdPath (Join-Path $env:SystemRoot 'System32/inetsrv/appcmd.exe') -PoolName $SiteName).Count -ne 0) {
                throw 'repository-recovery-payload-location-or-pool-drift'
            }
            Assert-RepositoryRecoveryPayloadHash $paths.ApplicationRoot $binding.Payloads.OriginalWeb
            Assert-RepositoryRecoveryPayloadHash $paths.CompanionRoot $binding.Payloads.OriginalCompanion
            Assert-RepositoryRecoveryPayloadHash $paths.CandidateRoot $binding.Payloads.CandidateWeb
            Assert-RepositoryRecoveryPayloadHash $paths.CompanionCandidateRoot $binding.Payloads.CandidateCompanion
            if (Test-Path -LiteralPath $paths.CompanionPreviousRoot) {
                Assert-RepositoryRecoveryPayloadHash $paths.CompanionPreviousRoot $binding.Payloads.OriginalCompanion
            }
            if ($null -ne $binding.Retained) { & $checkRetained }
            if ($allowRunning) { & $assertKnownOriginalPoolOwners } }.GetNewClosure()
    }
    $ports.Swap={ param($activate,$start,$validate,$rollback)
        # GetWebConfiguration needs App/web.config; never call it in the
        # deliberate gap between renaming the original and placing the candidate.
        & $assertEnvironment
        Invoke-IncrementalApplicationPayloadSwap -ApplicationRoot $paths.ApplicationRoot -CandidateRoot $paths.CandidateRoot `
            -PreviousRoot $paths.PreviousRoot -FailedRoot $paths.FailedRoot -RestartPreviousApplication:$false `
            -StopApplication $ports.Stop -ActivateCandidate $activate -StartApplication $start -ValidateApplication $validate -ValidateRollbackApplication $rollback
    }.GetNewClosure()
    $ports.AssertPreparedLocations={
        & $ports.AssertMigrationLocations
        if (Test-Path -LiteralPath $paths.CompanionPreviousRoot) { throw 'repository-recovery-prepared-backup-location-drift' }
        Assert-RepositoryRecoveryCandidateCommit $paths.CandidateRoot $binding.Commit
        Assert-RepositoryRecoveryCandidateCommit $paths.CompanionCandidateRoot $binding.Commit
        $sqlPath=Join-Path $releaseRoot 'repository-recovery-up.sql'
        Assert-NotReparsePoint -Path $sqlPath -Message 'repository-recovery-prepared-sql-path-unsafe'
        if ((Get-FileHash -LiteralPath $sqlPath).Hash -cne $binding.MigrationSha256) { throw 'repository-recovery-prepared-sql-drift' }
    }.GetNewClosure()
    $ports.AssertActivationLocations={ param([bool]$BeforeDrain=$false)
        & $ports.AssertMigrationLocations $BeforeDrain
        if (!(Test-Path -LiteralPath $paths.CompanionPreviousRoot -PathType Container)) { throw 'repository-recovery-activation-backup-missing' }
        Assert-RepositoryRecoveryPayloadHash $paths.CompanionPreviousRoot $binding.Payloads.OriginalCompanion
        Assert-RepositoryRecoveryCandidateCommit $paths.CandidateRoot $binding.Commit
        Assert-RepositoryRecoveryCandidateCommit $paths.CompanionCandidateRoot $binding.Commit
        Assert-RepositoryRecoveryDatabaseMatch (Get-RepositoryRecoveryDatabaseState -ConnectionString (Get-RepositoryRecoveryCompanionConnectionString)) $binding.TargetDatabase
    }.GetNewClosure()
    if ($InspectActivation) {
        if (!$ResumeActivation) { throw 'repository-recovery-activation-inspection-requires-resume' }
        & $ports.AssertHold; & $ports.AssertTaskDisabled; & $ports.AssertActivationLocations $true
        Assert-RepositoryRecoveryDatabaseMatch (& $ports.ReadDatabase) $binding.TargetDatabase
        return [ordered]@{ release_id=$binding.ReleaseId; candidate_commit=$binding.Commit; operator_commit=$Commit;
            receipt_phase=$saved.Phase; failure_at_phase=$saved.FailureAtPhase; receipt_revision=$saved.Revision;
            receipt_sha256=(Get-FileHash -LiteralPath $receiptPath).Hash; hold='preserve existing deny-all owner';
            cancelled_query_task=$acknowledgedQuery; observed_pool_state=(Get-IncrementalIisHostingSettings).PoolState;
            next_step='verified GPU/IIS drain, stopped-owner and retained recheck, durable activation operator intent, corrected payload/validation/release suffix; no migration or baseline replay' }
    }
    if ($InspectPrepared) {
        if (!$ResumePrepared) { throw 'repository-recovery-prepared-inspection-requires-resume' }
        & $ports.AssertHold; & $ports.AssertTaskDisabled; & $ports.AssertPreparedLocations
        Assert-RepositoryRecoveryDatabaseMatch (& $ports.ReadDatabase) $binding.OriginalDatabase
        return [ordered]@{ release_id=$binding.ReleaseId; candidate_commit=$binding.Commit; operator_commit=$Commit;
            receipt_phase=$saved.Phase; receipt_revision=$saved.Revision; receipt_sha256=(Get-FileHash -LiteralPath $receiptPath).Hash;
            hold='preserve existing deny-all owner'; next_step='fresh verified GPU/IIS drain, durable operator intent, ordered retained capture, normal release flow' }
    }
    $result=if ($ResumeActivation) {
        Invoke-RepositoryRecoveryRelease -ReceiptPath $receiptPath -Binding $binding -Ports $ports -ResumeActivation -OperatorCommit $Commit -AcknowledgedCancelledQueryTask $acknowledgedQuery
    } elseif ($ResumePrepared) {
        Invoke-RepositoryRecoveryRelease -ReceiptPath $receiptPath -Binding $binding -Ports $ports -ResumePrepared -OperatorCommit $Commit
    } elseif ($ExistingRelease) { Invoke-RepositoryRecoveryReceiptReconciliation -ReceiptPath $receiptPath -Ports $ports } else {
        Invoke-RepositoryRecoveryRelease -ReceiptPath $receiptPath -Binding $binding -Ports $ports
    }
    $result | ConvertTo-Json -Depth 8
}

function Assert-IncrementalIisPreflight {
    $ocrResume=$null
    if ($ApplyOcrLifecycleRecovery -and $ResumeOcrLifecycleRecovery) {
        $ocrResume=Assert-OcrRecoveryResumePreflight $OcrRecoveryPlanPath $ExpectedOcrRecoveryPlanSha256
    }
    $ocrPartial=$null -ne $ocrResume -and [bool]$ocrResume.AllowPartialPayloads
    $site = Get-Website -Name $SiteName -ErrorAction Stop
    Assert-CanonicalPath `
        -RequestedPath $site.physicalPath `
        -ExpectedPath $CanonicalDeployRoot `
        -Message "The fixed FluxKnowledge IIS site is not bound to the canonical I:\FluxKnowledge\App root."
    if ($site.applicationPool -cne "FluxKnowledge") {
        throw "The fixed FluxKnowledge IIS site is not assigned to its canonical application pool."
    }
    if ($site.State -ne "Started") {
        throw "The fixed FluxKnowledge IIS site must be started before an incremental update."
    }
    if ($ApplyResumableSourceDeletionCleanupMigration -and $SourceDeletionAcceptanceMaintenanceReceipt) {
        [void](Assert-SourceDeletionAcceptanceMaintenance -ReceiptPath $SourceDeletionAcceptanceMaintenanceReceipt `
            -ExpectedSha256 $ExpectedSourceDeletionAcceptanceMaintenanceReceiptSha256)
    }
    elseif ($RecoverStoppedPool -or $ContinueHeldMediaTranscriptionRelease) {
        Assert-StoppedPoolRecoveryBaseline
    }
    elseif ($null -ne $ocrResume -and !$ocrResume.Completed) { }
    elseif (!$ApplySegmentedIndexProjection -and (Get-WebAppPoolState -Name $SiteName).Value -ne "Started" -and [string]::IsNullOrWhiteSpace($ResumeHybridRebuildRelease) -and
        [string]::IsNullOrWhiteSpace($ResumeHybridPatchRelease)) {
        throw "The fixed FluxKnowledge IIS application pool must be started before an incremental update."
    }
    $binding = @(Get-WebBinding -Name $SiteName -Protocol "http" | Where-Object { $_.bindingInformation -ceq "127.0.0.1:5137:" })
    if ($binding.Count -ne 1) {
        throw "The fixed FluxKnowledge IIS site must have exactly one http/127.0.0.1:5137 binding."
    }
    if (-not (Test-Path -LiteralPath $CanonicalDeployRoot -PathType Container) -and [string]::IsNullOrWhiteSpace($ResumeHybridRebuildRelease) -and
        [string]::IsNullOrWhiteSpace($ResumeHybridPatchRelease) -and !$ocrPartial) {
        throw "The canonical application payload root is missing."
    }
    if (-not (Test-Path -LiteralPath $CanonicalRecoveryRoot -PathType Container)) {
        throw "The canonical recovery root is missing."
    }
    if (Test-Path -LiteralPath $CanonicalDeployRoot) {
        Assert-NotReparsePoint -Path $CanonicalDeployRoot -Message "The canonical application payload root cannot be a reparse point."
    }
    Assert-NotReparsePoint `
        -Path $CanonicalRecoveryRoot `
        -Message "The canonical recovery root cannot be a reparse point."
    if ([string]::IsNullOrWhiteSpace($ResumeHybridRebuildRelease) -and [string]::IsNullOrWhiteSpace($ResumeHybridPatchRelease) -and !$ocrPartial) {
        Test-ApplicationPayload -Path $CanonicalDeployRoot
    }
}

Assert-CanonicalPath `
    -RequestedPath $DeployRoot `
    -ExpectedPath $CanonicalDeployRoot `
    -Message "Incremental IIS deployment requires the canonical I:\FluxKnowledge\App root."
if ($SiteName -cne "FluxKnowledge") {
    throw "Incremental IIS deployment is restricted to the fixed FluxKnowledge IIS site."
}
if ($PlanOnly -and $Apply) {
    throw "-PlanOnly cannot be combined with -Apply."
}
if(($OfflineProjectionMaintenance -or $ResumeOfflineProjectionMaintenance) -and !$ApplySegmentedIndexProjection){throw 'index-update-explicit-projection-mode-required'}
if($ResumeOfflineProjectionMaintenance -and !$Apply){throw 'index-update-offline-resume-requires-apply'}
$sourceAccessRequested = ![string]::IsNullOrEmpty($SourceAccessPipeName) -or $DisableSourceAccessRecovery
$sourceJournalMode = $ApplyIncrementalSourceScanning -or $DisableIncrementalSourceScanning
if($RefreshSourceAccessHelper -or $ExpectedSourceAccessHelperBeforeSha256 -or $ExpectedSourceAccessHelperRefreshPlanSha256){
    $allowed=@('SourceRoot','SiteName','SiteUrl','DeployRoot','ReadinessTimeoutSeconds','PlanOnly','Apply',
        'RefreshSourceAccessHelper','ExpectedSourceAccessHelperBeforeSha256','ExpectedSourceAccessHelperRefreshPlanSha256','ExpectedSourceJournalDatabaseIdentity',
        'ReviewedSourceJournalPayloads','ReviewedLegacyIndexPayloads','InspectIndexAdmissionPayloads')
    if(!$RefreshSourceAccessHelper -or $PlanOnly -eq $Apply -or
        $ExpectedSourceAccessHelperBeforeSha256 -cnotmatch '^[a-fA-F0-9]{64}$' -or !$ExpectedSourceJournalDatabaseIdentity -or
        $ReviewedSourceJournalPayloads.Count -ne 3 -or ($Apply -and $ExpectedSourceAccessHelperRefreshPlanSha256 -cnotmatch '^[A-Fa-f0-9]{64}$') -or
        @($PSBoundParameters.Keys|Where-Object {$_ -cnotin $allowed}).Count){
        throw 'source-access-helper-refresh-requires-exclusive-hash-bound-mode'
    }
}
Assert-VectorPublicationMetadataUpdateOptions $PSBoundParameters
Assert-SourceDeletionPendingQueueUpdateOptions $PSBoundParameters
Assert-PassageWindowEligibilityUpdateOptions $PSBoundParameters
$ancestorOperatorRefreshRequired = $ApplyAncestorReconciliationMigration -and (Test-AncestorReconciliationRequiresOperatorRefresh)
if ($Apply -and $ancestorOperatorRefreshRequired) {
    throw 'ancestor-reconciliation-installed-allowlist-operator-requires-supported-refresh'
}
$ApplyTypedSchemaMigration = $ApplyPassageWindowEligibilityMigration -or $ApplyOutlookWatchedSourceMigration -or $ApplyCodexWorkspaceNotesMigration -or $ApplyMediaTranscriptionGpuMigration -or $ApplyGpuModelResidencyMigration -or $ApplyAncestorReconciliationMigration -or $ApplyOutlookRecursiveCaptureMigration
Assert-StoppedRecoveryReadinessBudgetOptions $PSBoundParameters
if ($sourceJournalMode) {
    $allowed=@('SourceRoot','SiteName','SiteUrl','DeployRoot','ReadinessTimeoutSeconds','RecoverStoppedPool','PlanOnly','Apply',
        'ApplyIncrementalSourceScanning','DisableIncrementalSourceScanning','SourceJournalOptionsPath','ExpectedSourceJournalOptionsSha256','SourceJournalAllowlistOnly',
        'ReviewedSourceJournalPayloads','ExpectedSourceJournalDatabaseIdentity','ReviewedLegacyIndexPayloads','InspectIndexAdmissionPayloads',
        'SourceJournalPolicyOperatorRoot','ExpectedSourceJournalPolicyOperatorSha256')
    if ($PSVersionTable.PSVersion.Major -lt 7 -or ($ApplyIncrementalSourceScanning -and $DisableIncrementalSourceScanning) -or
        @($PSBoundParameters.Keys|Where-Object {$_ -cnotin $allowed}).Count) {throw 'journal-release-incompatible-deployment-mode'}
    if (!$ExpectedSourceJournalDatabaseIdentity -or ($Apply -and $ReviewedSourceJournalPayloads.Count -ne 3)) {
        throw 'journal-release-reviewed-database-and-payload-set-required'
    }
    if ($SourceJournalAllowlistOnly -and !$ApplyIncrementalSourceScanning) {throw 'journal-allowlist-requires-activation'}
    if($DisableIncrementalSourceScanning -and (!$SourceJournalPolicyOperatorRoot -or $ExpectedSourceJournalPolicyOperatorSha256 -cnotmatch '^[A-Fa-f0-9]{64}$')){
        throw 'metadata-policy-reviewed-operator-required-for-feature-off'
    }
    if($ApplyIncrementalSourceScanning -and ($SourceJournalPolicyOperatorRoot -or $ExpectedSourceJournalPolicyOperatorSha256)){
        throw 'metadata-policy-external-operator-requires-feature-off'
    }
} elseif ($SourceJournalOptionsPath -or $ExpectedSourceJournalOptionsSha256 -or $SourceJournalAllowlistOnly -or $SourceJournalPolicyOperatorRoot -or $ExpectedSourceJournalPolicyOperatorSha256) {throw 'journal-release-explicit-mode-required'}
if ($StoppedRecoveryBindingPath -or $ExpectedStoppedRecoveryBindingSha256) {
    $allowed=@('SourceRoot','SiteName','SiteUrl','DeployRoot','ReadinessTimeoutSeconds','RecoverStoppedPool',
        'StoppedRecoveryBindingPath','ExpectedStoppedRecoveryBindingSha256','StoppedRecoveryReadinessBudgetSeconds','ReviewedSourceJournalPayloads',
        'ExpectedSourceJournalDatabaseIdentity','InspectIndexAdmissionPayloads','PlanOnly','Apply')
    if($ApplyVectorPublicationMetadataMigration){$allowed+=@('ApplyVectorPublicationMetadataMigration','ReviewedLegacyIndexPayloads')}
    if (!$RecoverStoppedPool -or !$StoppedRecoveryBindingPath -or $ExpectedStoppedRecoveryBindingSha256 -cnotmatch '^[A-Fa-f0-9]{64}$' -or
        @($PSBoundParameters.Keys | Where-Object {$_ -cnotin $allowed}).Count) {
        throw 'Stopped release adoption requires explicit stopped-pool recovery and one exact binding; migrations, configuration changes and readiness deferral are forbidden.'
    }
}
if($EnableDashboardSnapshots -and ($PSVersionTable.PSVersion.Major -lt 7 -or !$RecoverStoppedPool -or
    !$OfflineCodeMaintenanceReceipt -or $ExpectedOfflineCodeMaintenanceReceiptSha256 -cnotmatch '^[A-Fa-f0-9]{64}$' -or
    $sourceAccessRequested -or $EnterSourceDeletionAcceptanceMaintenance -or $ApplyMigrations -or
    $ApplyResumableSourceDeletionCleanupMigration -or $ApplyCorpusChunkFullTextMigration -or $ApplyCodeDisclosureProofMigration -or
    $ApplyRepositoryRecoveryAuthorityMigration -or $ApplyHybridPassageRebuild -or $ApplySegmentedIndexProjection -or
    $EnableUnattendedDiscovery -or $DeferReadinessForScopedRemediation -or $ReconcileRepositoryRecoveryRelease -or
    $ResumeRepositoryRecoveryPreparedRelease -or $ResumeRepositoryRecoveryActivationRelease -or
    $ResumeHybridRebuildRelease -or $ReplaceHybridRebuildRelease -or $PatchHybridRebuildRelease -or $ResumeHybridPatchRelease)) {
    throw 'Dashboard snapshot activation requires only a bound version 3 stopped-maintenance receipt in pwsh 7 or later.'
}
if ($sourceAccessRequested -and $PSVersionTable.PSVersion.Major -lt 7) { throw 'Source-access configuration requires pwsh 7 or later.' }
if ($sourceAccessRequested -and ($EnterSourceDeletionAcceptanceMaintenance -or $ApplyMigrations -or
    $ApplyResumableSourceDeletionCleanupMigration -or $ApplyCorpusChunkFullTextMigration -or
    $ApplyCodeDisclosureProofMigration -or $ApplyRepositoryRecoveryAuthorityMigration -or $ApplyHybridPassageRebuild -or
    $ApplySegmentedIndexProjection -or $EnableUnattendedDiscovery -or
    ($RecoverStoppedPool -and (!$OfflineCodeMaintenanceReceipt -or $ExpectedOfflineCodeMaintenanceReceiptSha256 -cnotmatch '^[A-Fa-f0-9]{64}$')) -or
    $DeferReadinessForScopedRemediation -or
    $ReconcileRepositoryRecoveryRelease -or $ResumeRepositoryRecoveryPreparedRelease -or $ResumeRepositoryRecoveryActivationRelease -or
    $ResumeHybridRebuildRelease -or $ReplaceHybridRebuildRelease -or $PatchHybridRebuildRelease -or $ResumeHybridPatchRelease)) {
    throw 'Source-access configuration requires an ordinary incremental update or a bound version 2 stopped-maintenance receipt, without other operational modes.'
}
if ($EnterSourceDeletionAcceptanceMaintenance -and ($ApplyResumableSourceDeletionCleanupMigration -or $ApplyMigrations -or
    $ApplyCorpusChunkFullTextMigration -or $ApplyCodeDisclosureProofMigration -or $ApplyRepositoryRecoveryAuthorityMigration -or
    $ApplyHybridPassageRebuild -or $EnableUnattendedDiscovery -or $RecoverStoppedPool -or $DeferReadinessForScopedRemediation -or
    $ResumeHybridRebuildRelease -or $ReplaceHybridRebuildRelease -or $PatchHybridRebuildRelease -or $ResumeHybridPatchRelease -or
    $ReconcileRepositoryRecoveryRelease -or $ResumeRepositoryRecoveryPreparedRelease -or $ResumeRepositoryRecoveryActivationRelease -or
    $AcknowledgeCancelledQueryTaskId -or $ExpectedCancelledQueryTaskSha256 -or $RebuildTimeoutSeconds -gt 1800)) {
    throw 'Source deletion acceptance maintenance is a separate stop-only action; it cannot combine with deployment or recovery modes.'
}
if ($EnterSourceDeletionAcceptanceMaintenance -and (!$SourceDeletionAcceptanceMaintenanceReceipt -or
    $ExpectedSourceDeletionAcceptanceMaintenanceReceiptSha256 -or
    ($Apply -and $ExpectedMaintenanceImplementationSha256 -cnotmatch '^[A-Fa-f0-9]{64}$'))) {
    throw 'Maintenance entry requires a new receipt path and, for Apply, the reviewed implementation SHA-256.'
}
if (!$EnterSourceDeletionAcceptanceMaintenance -and ($SourceDeletionAcceptanceMaintenanceReceipt -or $ExpectedSourceDeletionAcceptanceMaintenanceReceiptSha256) -and
    (!$ApplyResumableSourceDeletionCleanupMigration -or !$SourceDeletionAcceptanceMaintenanceReceipt -or
    $ExpectedSourceDeletionAcceptanceMaintenanceReceiptSha256 -cnotmatch '^[A-Fa-f0-9]{64}$')) {
    throw 'A stopped maintenance receipt and its SHA-256 apply only to the source deletion cleanup migration.'
}
if ($ExpectedMaintenanceImplementationSha256 -and !$EnterSourceDeletionAcceptanceMaintenance) { throw 'Maintenance implementation SHA-256 applies only to maintenance entry.' }
if ($ApplyResumableSourceDeletionCleanupMigration -and ($ApplyMigrations -or $ApplyCorpusChunkFullTextMigration -or
    $ApplyCodeDisclosureProofMigration -or $ApplyRepositoryRecoveryAuthorityMigration -or $ApplyHybridPassageRebuild -or
    $EnableUnattendedDiscovery -or $RecoverStoppedPool -or $DeferReadinessForScopedRemediation -or
    $ResumeHybridRebuildRelease -or $ReplaceHybridRebuildRelease -or $PatchHybridRebuildRelease -or $ResumeHybridPatchRelease -or
    $ReconcileRepositoryRecoveryRelease -or $ResumeRepositoryRecoveryPreparedRelease -or $ResumeRepositoryRecoveryActivationRelease)) {
    throw 'Resumable source deletion migration cannot combine with another migration, rebuild, hosting, recovery or remediation mode.'
}
if ($ApplyRepositoryRecoveryAuthorityMigration -and ($ApplyMigrations -or $ApplyCorpusChunkFullTextMigration -or
    $ApplyCodeDisclosureProofMigration -or $ApplyHybridPassageRebuild -or $EnableUnattendedDiscovery -or
    $RecoverStoppedPool -or $DeferReadinessForScopedRemediation -or $ResumeHybridRebuildRelease -or
    $ReplaceHybridRebuildRelease -or $PatchHybridRebuildRelease -or $ResumeHybridPatchRelease)) {
    throw 'Repository recovery migration cannot combine with another migration, rebuild, hosting, recovery or remediation mode.'
}
if ($ReconcileRepositoryRecoveryRelease -and (!$ApplyRepositoryRecoveryAuthorityMigration -or
    $ReconcileRepositoryRecoveryRelease -cnotmatch '^\d{8}T\d{6}Z-[0-9a-f]{12}-repositoryrecovery$')) {
    throw 'Repository recovery reconciliation requires its migration flag and exact saved release name.'
}
if ($ResumeRepositoryRecoveryPreparedRelease -and (!$ApplyRepositoryRecoveryAuthorityMigration -or $ReconcileRepositoryRecoveryRelease -or $ResumeRepositoryRecoveryActivationRelease -or
    $ResumeRepositoryRecoveryPreparedRelease -cnotmatch '^\d{8}T\d{6}Z-[0-9a-f]{12}-repositoryrecovery$')) {
    throw 'Repository recovery Prepared resume requires its migration flag and one exact saved release, without reconciliation.'
}
if ($ResumeRepositoryRecoveryActivationRelease -and (!$ApplyRepositoryRecoveryAuthorityMigration -or $ReconcileRepositoryRecoveryRelease -or $ResumeRepositoryRecoveryPreparedRelease -or
    $ResumeRepositoryRecoveryActivationRelease -cnotmatch '^\d{8}T\d{6}Z-[0-9a-f]{12}-repositoryrecovery$')) {
    throw 'Repository recovery activation resume requires its migration flag and one exact failed activation release, without another continuation mode.'
}
if ($AcknowledgeCancelledQueryTaskId -or $ExpectedCancelledQueryTaskSha256) {
    $queryId=[Guid]::Empty
    if (!$ResumeRepositoryRecoveryActivationRelease -or ![Guid]::TryParseExact($AcknowledgeCancelledQueryTaskId,'D',[ref]$queryId) -or
        $queryId -eq [Guid]::Empty -or $ExpectedCancelledQueryTaskSha256 -cnotmatch '^[0-9A-F]{64}$') {
        throw 'Cancelled query acknowledgement requires one exact activation release, task ID and canonical row SHA-256.'
    }
}
if ($EnableUnattendedDiscovery -and ($ApplyMigrations -or $ApplyCorpusChunkFullTextMigration -or
    $ApplyCodeDisclosureProofMigration -or $ApplyHybridPassageRebuild -or $RecoverStoppedPool -or
    $DeferReadinessForScopedRemediation -or $ResumeHybridRebuildRelease -or $ReplaceHybridRebuildRelease -or
    $PatchHybridRebuildRelease -or $ResumeHybridPatchRelease)) {
    throw 'Unattended discovery hosting changes require an ordinary incremental update without migration, rebuild or recovery.'
}
if ($ApplyCodeDisclosureProofMigration -and ($ApplyMigrations -or $ApplyCorpusChunkFullTextMigration -or
    $ApplyHybridPassageRebuild -or $RecoverStoppedPool -or $DeferReadinessForScopedRemediation -or
    $ResumeHybridRebuildRelease -or $ReplaceHybridRebuildRelease -or $PatchHybridRebuildRelease -or $ResumeHybridPatchRelease)) {
    throw 'Code disclosure migration cannot combine with another migration, rebuild, recovery or readiness deferral.'
}
if ($RecoverStoppedPool -and ($ApplyMigrations -or $ApplyCorpusChunkFullTextMigration -or $ApplyHybridPassageRebuild -or
    $ResumeHybridRebuildRelease -or $ReplaceHybridRebuildRelease -or $PatchHybridRebuildRelease -or $ResumeHybridPatchRelease -or
    $DeferReadinessForScopedRemediation)) {
    throw 'Stopped-pool recovery cannot combine with migration, rebuild, hybrid recovery or readiness deferral.'
}
if ($OfflineCodeMaintenanceReceipt -or $ExpectedOfflineCodeMaintenanceReceiptSha256) {
    if (!$RecoverStoppedPool -or !$OfflineCodeMaintenanceReceipt -or $ExpectedOfflineCodeMaintenanceReceiptSha256 -cnotmatch '^[A-Fa-f0-9]{64}$' -or
        $ApplyResumableSourceDeletionCleanupMigration -or $ApplyRepositoryRecoveryAuthorityMigration -or $ApplyCodeDisclosureProofMigration -or
        $ApplySegmentedIndexProjection -or $EnableUnattendedDiscovery -or $DisableSourceAccessRecovery) {
        throw 'Offline maintenance requires stopped-pool recovery and an exact reviewed receipt; only version 2 admits bound source-access activation.'
    }
}
if ($DeferReadinessForScopedRemediation -and $ApplyMigrations) {
    throw "-DeferReadinessForScopedRemediation cannot be combined with -ApplyMigrations."
}
if ($ApplyCorpusChunkFullTextMigration -and ($ApplyMigrations -or $DeferReadinessForScopedRemediation)) {
    throw '-ApplyCorpusChunkFullTextMigration cannot be combined with another migration or readiness deferral.'
}
if (($ApplyHybridPassageRebuild -or $ResumeHybridRebuildRelease) -and ($ApplyMigrations -or $ApplyCorpusChunkFullTextMigration -or $DeferReadinessForScopedRemediation)) {
    throw 'Hybrid passage rebuild cannot be combined with another migration or readiness deferral.'
}
if ($ResumeHybridRebuildRelease -and -not $ApplyHybridPassageRebuild) { throw 'Hybrid resume requires -ApplyHybridPassageRebuild.' }
if ($ReplaceHybridRebuildRelease -and (-not $ApplyHybridPassageRebuild -or $ResumeHybridRebuildRelease)) { throw 'Hybrid replacement requires -ApplyHybridPassageRebuild and cannot combine with resume.' }
if ($ReplaceHybridRebuildRelease -and $ReplaceHybridRebuildRelease -notmatch '^\d{8}T\d{6}Z-[0-9a-f]{12}-hybrid$') { throw 'Hybrid replacement requires an exact recovery release name.' }
if ($ResumeHybridRebuildRelease -and $ResumeHybridRebuildRelease -notmatch '^\d{8}T\d{6}Z-[0-9a-f]{12}-hybrid$') { throw 'Hybrid resume requires an exact recovery release name.' }
if (($PatchHybridRebuildRelease -or $ResumeHybridPatchRelease) -and
    (-not $ApplyHybridPassageRebuild -or $ReplaceHybridRebuildRelease -or $ResumeHybridRebuildRelease -or
     ($PatchHybridRebuildRelease -and $ResumeHybridPatchRelease))) { throw 'Hybrid patch requires -ApplyHybridPassageRebuild and one exact patch or patch-resume release.' }
if ($PatchHybridRebuildRelease -and $PatchHybridRebuildRelease -notmatch '^\d{8}T\d{6}Z-[0-9a-f]{12}-hybrid$') { throw 'Hybrid patch predecessor release invalid.' }
if ($ResumeHybridPatchRelease -and $ResumeHybridPatchRelease -notmatch '^\d{8}T\d{6}Z-[0-9a-f]{12}-hybridpatch$') { throw 'Hybrid patch resume release invalid.' }
if ($PatchHybridRebuildRelease -and ($ExpectedPatchCandidateHash -cnotmatch '^[0-9A-F]{64}$' -or $ExpectedPatchOperatorHash -cnotmatch '^[0-9A-F]{64}$')) {
    throw 'Hybrid patch requires exact reviewed candidate and operator SHA-256 fingerprints.'
}
if (-not $PatchHybridRebuildRelease -and ($ExpectedPatchCandidateHash -or $ExpectedPatchOperatorHash)) { throw 'Reviewed patch hashes only apply to initial patch.' }
if (($PatchHybridRebuildRelease -or $ResumeHybridPatchRelease) -and $RebuildTimeoutSeconds -gt 1800) { throw 'Hybrid patch drain timeout maximum is 1800 seconds.' }
$applyAnyMigration = $ApplyTypedSchemaMigration -or $ApplyVectorPublicationMetadataMigration -or $ApplyIncrementalSourceScanning -or $ApplyMigrations -or $ApplyResumableSourceDeletionCleanupMigration -or $ApplyCorpusChunkFullTextMigration -or $ApplyCodeDisclosureProofMigration -or $ApplyRepositoryRecoveryAuthorityMigration -or ($ApplyHybridPassageRebuild -and -not ($PatchHybridRebuildRelease -or $ResumeHybridPatchRelease))

if ($EnterSourceDeletionAcceptanceMaintenance) {
    $maintenanceImplementationHash=Get-SourceDeletionMaintenanceImplementationHash
    if ($Apply -and $maintenanceImplementationHash -ine $ExpectedMaintenanceImplementationSha256) { throw 'Maintenance implementation differs from the reviewed SHA-256.' }
}
. (Join-Path $PSScriptRoot "loopback-deployment-safety.ps1")
Import-Module (Join-Path $PSScriptRoot "incremental-iis-payload-swap.psm1") -Force -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'index-format-admission.psm1') -Force -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'recovery-reference-writer.psm1') -Force -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'incremental-source-access-config.psm1') -Force -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'incremental-dashboard-snapshots.psm1') -Force -ErrorAction Stop
$dashboardSnapshotChange=$null
if($EnableDashboardSnapshots) {
    $dashboardSnapshotChange=New-DashboardSnapshotConfigurationChange -Path (Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json')
}
$sourceAccessChange = $null
if ($sourceAccessRequested) {
    $sourceAccessChange = New-SourceAccessConfigurationChange -Path (Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json') `
        -PipeName $SourceAccessPipeName -Disable:$DisableSourceAccessRecovery
}
Import-Module (Join-Path $PSScriptRoot 'incremental-corpus-fulltext-migration.psm1') -Force -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'incremental-code-disclosure-migration.psm1') -Force -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'incremental-vector-publication-metadata-migration.psm1') -Force -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'incremental-source-deletion-pending-queue-index.psm1') -Force -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'incremental-passage-window-eligibility-migration.psm1') -Force -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'incremental-source-deletion-cleanup-migration.psm1') -Force -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'incremental-source-journal-migration.psm1') -Force -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'incremental-source-journal-release.psm1') -Force -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'incremental-source-journal-helper.psm1') -Force -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'incremental-source-journal-helper-task.psm1') -Force -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'incremental-projection-operator.psm1') -Force -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'incremental-hybrid-passage-rebuild.psm1') -Force -ErrorAction Stop
. (Join-Path $PSScriptRoot 'incremental-source-journal-iis.ps1')
if ($ApplySourceLifecycleRelease) {
    Import-Module (Join-Path $PSScriptRoot 'incremental-repository-recovery-migration.psm1') -Force -ErrorAction Stop
    . (Join-Path $PSScriptRoot 'incremental-source-lifecycle-iis.ps1')
    Invoke-IncrementalSourceLifecycleRelease -CandidateRoot $SourceLifecycleCandidateRoot `
        -DatabaseIdentity $ExpectedSourceLifecycleDatabaseIdentity -PlanSha256 $ExpectedSourceLifecyclePlanSha256 `
        -ResumeId $ResumeSourceLifecycleRelease -RecoveryToolCommit $ExpectedSourceLifecycleRecoveryToolCommit -Execute:$Apply
    return
}
if ($Apply -and (Test-Path -LiteralPath $ValidationHoldPath -PathType Leaf)) {
    Assert-NotReparsePoint -Path $ValidationHoldPath -Message 'Incremental validation hold cannot be a reparse point.'
    $heldJson=[IO.File]::ReadAllText($ValidationHoldPath)
    if ($heldJson -cmatch '^"(\d{8}T\d{6}Z-[a-f0-9]{12})"$' -and
        (Test-Path -LiteralPath (Join-Path $IncrementalRecoveryRoot "$($Matches[1])/source-lifecycle-release.json"))) {
        throw 'source-lifecycle-held-release-requires-typed-recovery'
    }
}
if($RefreshSourceAccessHelper){
    $path=Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json'
    $bytes=Get-SourceAccessConfigurationBytes $path
    $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
    $sourceJournalChange=[pscustomobject]@{Path=$path;Before=$bytes;After=$bytes;BeforeHash=$hash;AfterHash=$hash;Attempted=$false}
    $sourceJournalRelease.RepairMode=Get-DeploymentSourceJournalRepairMode -AllowlistOnly
    if(!$sourceJournalRelease.RepairMode.AppEnabled -or !$sourceJournalRelease.RepairMode.HelperEnabled){
        throw 'source-access-helper-refresh-requires-existing-enabled-repair'
    }
    $refreshDatabase=Get-SourceJournalDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)
    Assert-SourceJournalSchema $refreshDatabase
    if($refreshDatabase.Identity -cne $ExpectedSourceJournalDatabaseIdentity -or
        (Get-HybridPayloadFingerprint (Join-Path $SourceJournalHelperRoot 'payload')) -ine $ExpectedSourceAccessHelperBeforeSha256){
        throw 'source-access-helper-refresh-predecessor-unreviewed'
    }
    foreach($role in @('Web','Cli','OutlookHost')){[void](Get-DeploymentSourceJournalReviewedHash $role)}
    $refreshHelperTask=Get-SourceJournalHelperTaskObservation -InstallRoot $SourceJournalHelperRoot -TaskName 'FluxKnowledge.SourceAccess'
    if(!$refreshHelperTask.Enabled -or !$refreshHelperTask.Running){throw 'source-access-helper-refresh-requires-running-predecessor'}
    $refreshReview=Get-SourceAccessHelperRefreshEvidence
    if($ExpectedSourceAccessHelperRefreshPlanSha256 -and $refreshReview.Sha256 -ine $ExpectedSourceAccessHelperRefreshPlanSha256){
        throw 'source-access-helper-refresh-plan-drift'
    }
}
if ($sourceJournalMode) {
    $sourceJournalChange=New-SourceJournalConfigurationChange -Path (Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json') `
        -OptionsPath $SourceJournalOptionsPath -ExpectedOptionsSha256 $ExpectedSourceJournalOptionsSha256 -Disable:$DisableIncrementalSourceScanning -AllowlistOnly:$SourceJournalAllowlistOnly
    if ($ApplyIncrementalSourceScanning) {$sourceJournalRelease.RepairMode=Get-DeploymentSourceJournalRepairMode -AllowlistOnly:$SourceJournalAllowlistOnly}
    if ($DisableIncrementalSourceScanning) {[void](Get-DeploymentSourceJournalPolicyOperatorRoot)}
}
if ($Apply -and $applyAnyMigration -and !$ApplyIncrementalSourceScanning -and !$ApplyVectorPublicationMetadataMigration -and !$ApplyTypedSchemaMigration) { Assert-DeploymentSourceJournalLegacyMigrationAllowed }
Import-Module (Join-Path $PSScriptRoot 'incremental-segmented-index-schema.psm1') -Force -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'incremental-segmented-index-update.psm1') -Force -ErrorAction Stop
. (Join-Path $PSScriptRoot 'offline-code-maintenance.ps1')
. (Join-Path $PSScriptRoot 'incremental-stopped-release-recovery.ps1')
$stoppedRecoveryBinding=$null
$offlineCodeState = $null
Import-Module (Join-Path $PSScriptRoot 'incremental-repository-recovery-migration.psm1') -Force -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'incremental-repository-recovery-release.psm1') -Force -ErrorAction Stop
if ($SourceJournalWebBootstrapPacket -or $ExpectedSourceJournalWebBootstrapPacketSha256 -or $ResumeSourceJournalWebBootstrap) {
    . (Join-Path $PSScriptRoot 'incremental-source-journal-web-bootstrap.ps1')
    Invoke-IncrementalSourceJournalWebBootstrap -PacketPath $SourceJournalWebBootstrapPacket `
        -ExpectedPacketSha256 $ExpectedSourceJournalWebBootstrapPacketSha256 -Execute:$Apply -ResumeReleaseId $ResumeSourceJournalWebBootstrap
    return
}
$typedRecoveryModes = @('RecoverUnattemptedPassageWindowRelease','RecoverUnattemptedOutlookRelease','RecoverUnattemptedCodexWorkspaceNotesRelease','RecoverUnattemptedMediaTranscriptionRelease','RecoverUnattemptedGpuModelResidencyRelease' |
    Where-Object { $PSBoundParameters[$_] })
if($typedRecoveryModes.Count){
    if ($typedRecoveryModes.Count -ne 1) { throw 'typed-pre-ddl-recovery-modes-are-mutually-exclusive' }
    $recoveryMode = $typedRecoveryModes[0]
    $allowed=@('SourceRoot','PlanOnly','Apply','ReadinessTimeoutSeconds',$recoveryMode,
        'ExpectedUnattemptedPassageWindowBindingSha256','ExpectedSourceJournalDatabaseIdentity')
    if(@($PSBoundParameters.Keys|Where-Object {$_ -cnotin $allowed}).Count -or (!$PlanOnly -and !$Apply)){
        throw 'window-pre-ddl-abort-incompatible-mode'
    }
    . (Join-Path $PSScriptRoot 'incremental-passage-window-pre-ddl-abort.ps1')
    Import-Module WebAdministration -ErrorAction Stop
    Invoke-DeploymentPassageWindowPreDdlAbort -PriorReleaseId $PSBoundParameters[$recoveryMode] `
        -ExpectedBindingSha256 $ExpectedUnattemptedPassageWindowBindingSha256 -Apply:$Apply -Outlook:([bool]$RecoverUnattemptedOutlookRelease) -CodexWorkspace:([bool]$RecoverUnattemptedCodexWorkspaceNotesRelease) -MediaTranscription:([bool]$RecoverUnattemptedMediaTranscriptionRelease) -GpuResidency:([bool]$RecoverUnattemptedGpuModelResidencyRelease)
    return
}
$loopbackOrigin = Get-FixedLoopbackOrigin -SiteUrl $SiteUrl
if ($loopbackOrigin.Origin -cne "http://127.0.0.1:5137") {
    throw "Incremental IIS deployment requires the fixed http://127.0.0.1:5137 origin."
}

if ($ApplyOcrLifecycleRecovery) {
    $allowed=@('SourceRoot','SiteName','SiteUrl','DeployRoot','ReadinessTimeoutSeconds','PlanOnly','Apply','ApplyOcrLifecycleRecovery',
        'OcrRecoveryOperationRoot','OcrDesktopClassificationsPath','OcrRecoveryPlanPath','ExpectedOcrRecoveryPlanSha256','OcrRecoveryBatchId','ResumeOcrLifecycleRecovery','OcrCleanupOnly',
        'OcrStoredExecution','OcrPredecessorBindingPath','ExpectedOcrPredecessorBindingSha256')
    if (@($PSBoundParameters.Keys | Where-Object { $_ -cnotin $allowed }).Count -or (!$PlanOnly -and !$Apply) -or ($PlanOnly -and $Apply)) {
        throw 'document-ocr-maintenance-incompatible-mode'
    }
    Import-Module WebAdministration -ErrorAction Stop
    . (Join-Path $PSScriptRoot 'incremental-ocr-lifecycle-recovery.ps1')
    if ($PlanOnly) {
        Assert-IncrementalIisPreflight
        if (!$OcrRecoveryOperationRoot -or !$OcrDesktopClassificationsPath -or $OcrRecoveryBatchId -eq [Guid]::Empty -or $OcrRecoveryPlanPath -or $ExpectedOcrRecoveryPlanSha256 -or $ResumeOcrLifecycleRecovery) {
            throw 'document-ocr-maintenance-plan-inputs-invalid'
        }
        $root=if ($SourceRoot) {(Resolve-Path -LiteralPath $SourceRoot).Path}else{Split-Path -Parent (Split-Path -Parent $PSScriptRoot)}
        New-OcrLifecycleRecoveryPlan $root $OcrRecoveryOperationRoot $OcrRecoveryBatchId $OcrDesktopClassificationsPath -CleanupOnly:$OcrCleanupOnly `
            -StoredExecution:$OcrStoredExecution -PredecessorBindingPath $OcrPredecessorBindingPath -ExpectedPredecessorBindingSha256 $ExpectedOcrPredecessorBindingSha256 | ConvertTo-Json -Depth 8
    } else {
        if (!$OcrRecoveryPlanPath -or !$ExpectedOcrRecoveryPlanSha256 -or $OcrRecoveryOperationRoot -or $OcrDesktopClassificationsPath -or $OcrRecoveryBatchId -ne [Guid]::Empty -or
            $OcrCleanupOnly -or $OcrStoredExecution -or $OcrPredecessorBindingPath -or $ExpectedOcrPredecessorBindingSha256) {
            throw 'document-ocr-maintenance-apply-requires-reviewed-plan'
        }
        Invoke-OcrLifecycleRecoveryUpdate $OcrRecoveryPlanPath $ExpectedOcrRecoveryPlanSha256 -Resume:$ResumeOcrLifecycleRecovery | ConvertTo-Json -Depth 8
    }
    exit 0
}
if ($OcrRecoveryOperationRoot -or $OcrDesktopClassificationsPath -or $OcrRecoveryPlanPath -or $ExpectedOcrRecoveryPlanSha256 -or $OcrRecoveryBatchId -ne [Guid]::Empty -or
    $ResumeOcrLifecycleRecovery -or $OcrCleanupOnly -or $OcrStoredExecution -or $OcrPredecessorBindingPath -or $ExpectedOcrPredecessorBindingSha256) {
    throw 'document-ocr-maintenance-explicit-mode-required'
}

if($ApplySegmentedIndexProjection) {
    $allowed=@('SourceRoot','SiteName','SiteUrl','DeployRoot','ReadinessTimeoutSeconds','RebuildTimeoutSeconds','PlanOnly','Apply',
        'OfflineProjectionMaintenance','ResumeOfflineProjectionMaintenance',
        'ApplySegmentedIndexProjection','ProjectionPayloadRoot','ProjectionOperationRoot','SegmentedIndexPlanPath',
        'ExpectedSegmentedIndexPlanSha256','ProjectionStoppedOwnersReceipt','ExpectedProjectionStoppedOwnersReceiptSha256')
    if(@($PSBoundParameters.Keys | Where-Object {$_ -cnotin $allowed}).Count){throw 'index-update-incompatible-deployment-mode'}
    if(!$PlanOnly -and !$Apply){throw 'index-update-plan-or-explicit-apply-required'}
    Import-Module WebAdministration -ErrorAction Stop
    Import-Module (Join-Path $PSScriptRoot 'incremental-segmented-index-update.psm1') -Force -ErrorAction Stop
    Import-Module (Join-Path $PSScriptRoot 'incremental-projection-operator.psm1') -Force -ErrorAction Stop
    . (Join-Path $PSScriptRoot 'incremental-segmented-index-iis.ps1')
    Assert-IncrementalIisPreflight
    if($PlanOnly) {
        if($SegmentedIndexPlanPath -or $ExpectedSegmentedIndexPlanSha256 -or $ProjectionStoppedOwnersReceipt -or $ExpectedProjectionStoppedOwnersReceiptSha256){throw 'index-update-plan-inputs-invalid'}
        $root=if($SourceRoot){$SourceRoot}else{Split-Path -Parent (Split-Path -Parent $PSScriptRoot)}
        New-SegmentedIndexIisPlan -Root $root -PayloadRoot $ProjectionPayloadRoot -OperationRoot $ProjectionOperationRoot `
            -OfflineMaintenance:$OfflineProjectionMaintenance | ConvertTo-Json -Depth 15
    } else {
        if($ProjectionPayloadRoot -or $ProjectionOperationRoot){throw 'index-update-apply-requires-reviewed-plan'}
        Invoke-SegmentedIndexIisUpdate -PlanPath $SegmentedIndexPlanPath -ExpectedPlanSha256 $ExpectedSegmentedIndexPlanSha256 `
            -StopReceiptPath $ProjectionStoppedOwnersReceipt -ExpectedStopReceiptSha256 $ExpectedProjectionStoppedOwnersReceiptSha256 `
            -OfflineMaintenance:$OfflineProjectionMaintenance -ResumeOfflineMaintenance:$ResumeOfflineProjectionMaintenance | ConvertTo-Json -Depth 8
    }
    exit 0
}
if($OfflineProjectionMaintenance -or $ResumeOfflineProjectionMaintenance -or $ProjectionPayloadRoot -or $ProjectionOperationRoot -or $SegmentedIndexPlanPath -or $ExpectedSegmentedIndexPlanSha256 -or
    $ProjectionStoppedOwnersReceipt -or $ExpectedProjectionStoppedOwnersReceiptSha256){throw 'index-update-explicit-projection-mode-required'}

if ($EnterSourceDeletionAcceptanceMaintenance) {
    if (!$PlanOnly -and !$Apply) { throw 'Maintenance entry requires PlanOnly or explicit Apply after review.' }
    $implementationHash=Get-SourceDeletionMaintenanceImplementationHash
    if ($implementationHash -cne $maintenanceImplementationHash) { throw 'Maintenance implementation changed while loading dependencies.' }
    Import-Module WebAdministration -ErrorAction Stop
    $maintenanceMutex=[Threading.Mutex]::new($false,'Global\FluxKnowledge.IncrementalIisUpdate.v1')
    $maintenanceLease=$false
    try {
        try { $maintenanceLease=$maintenanceMutex.WaitOne([TimeSpan]::FromMinutes(1)) }
        catch [Threading.AbandonedMutexException] { $maintenanceLease=$true }
        if (!$maintenanceLease) { throw 'Another incremental IIS operation is already in progress.' }
        Assert-IncrementalIisPreflight
        if (Test-Path -LiteralPath $ValidationHoldPath) { throw 'Maintenance refuses an existing deployment hold.' }
        $original=Get-SourceDeletionAcceptanceBinding
        if ($PlanOnly) {
            [ordered]@{ mode='acceptance-maintenance-plan'; site=$SiteName; origin=$loopbackOrigin.Origin; application_root=$CanonicalDeployRoot;
                implementation_sha256=$implementationHash; receipt=$SourceDeletionAcceptanceMaintenanceReceipt;
                task_enabled=$original.Task.Enabled; task_identity_sha256=$original.Task.IdentityHash;
                database_identity=$original.Database.Identity; runnable_deletions=$original.Database.RunnableCount;
                actions=@('flush original policy and binding receipt','disable and await companion exit','GPU admission/drain and exact IIS worker/child exit',
                    'verify native owner clear and unchanged bindings','flush stopped receipt; leave pool stopped and task disabled');
                excluded=@('schema, payload or configuration changes','model acquisition','automatic restart or forced process termination');
                failure_recovery='remain stopped or partially quiesced; specific reviewed recovery approval required' } | ConvertTo-Json -Depth 4
        } else {
            # This action installs no application bytes. Pin all reviewed updater inputs
            # so a blocked code-closeout does not force deployment from a dirty tree.
            if ((Get-SourceDeletionMaintenanceImplementationHash) -cne $implementationHash) { throw 'Maintenance implementation changed during preparation.' }
            Enter-SourceDeletionAcceptanceMaintenance -ReceiptPath $SourceDeletionAcceptanceMaintenanceReceipt -Original $original `
                -ImplementationSha256 $implementationHash | ConvertTo-Json -Depth 4
        }
    } finally {
        if ($maintenanceLease) { $maintenanceMutex.ReleaseMutex() }
        $maintenanceMutex.Dispose()
    }
    exit 0
}

if ($StoppedRecoveryBindingPath) {
    Import-Module WebAdministration -ErrorAction Stop
    $stoppedRecoveryBinding=Read-IncrementalStoppedRecoveryBinding -Path $StoppedRecoveryBindingPath -ExpectedSha256 $ExpectedStoppedRecoveryBindingSha256
    Assert-StoppedRecoveryReadinessBudgetOptions $PSBoundParameters $stoppedRecoveryBinding
    Assert-IncrementalStoppedRecoveryMode -Binding $stoppedRecoveryBinding -VectorMetadataMigration ([bool]$ApplyVectorPublicationMetadataMigration)
    Assert-IncrementalStoppedRecoveryBinding $stoppedRecoveryBinding
    if($ApplyVectorPublicationMetadataMigration){
        if(!$SourceRoot){$SourceRoot=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)}
        $resumeCommit=(& git -C $SourceRoot rev-parse HEAD 2>&1|Out-String).Trim()
        if($LASTEXITCODE -ne 0 -or $resumeCommit -cne $stoppedRecoveryBinding.PriorCommit){throw 'vector-metadata-resume-source-commit-changed'}
    }
}
$mediaConfigurationChange = $null
$mediaPredecessor = $null
if ($ContinueHeldMediaTranscriptionRelease) {
    . (Join-Path $PSScriptRoot 'incremental-passage-window-pre-ddl-abort.ps1')
    Import-Module WebAdministration -ErrorAction Stop
}
if ($ApplyMediaTranscriptionGpuMigration) {
    . (Join-Path $PSScriptRoot 'incremental-media-transcription-config.ps1')
    $mediaConfigurationChange = New-MediaTranscriptionConfigurationChange -Path (Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json') `
        -OptionsPath $MediaTranscriptionOptionsPath -ExpectedOptionsSha256 $ExpectedMediaTranscriptionOptionsSha256
    if ($Apply -or $ExpectedMediaConfigurationBeforeSha256) {
        Assert-MediaTranscriptionConfigurationBinding $mediaConfigurationChange $ExpectedMediaConfigurationBeforeSha256 $ExpectedMediaConfigurationAfterSha256
    }
}
if ($ContinueHeldMediaTranscriptionRelease) {
    Assert-IncrementalIisPreflight
    $mediaPredecessor=Invoke-DeploymentPassageWindowPreDdlAbort -PriorReleaseId $ContinueHeldMediaTranscriptionRelease `
        -ExpectedBindingSha256 $ExpectedUnattemptedPassageWindowBindingSha256 -MediaTranscription -VerifyOnly
    Assert-MediaTranscriptionConfigurationBinding $mediaConfigurationChange `
        $mediaPredecessor.ConfigurationSha256 $mediaPredecessor.MediaConfigurationAfterSha256
    if($mediaConfigurationChange.OptionsHash -cne $mediaPredecessor.MediaOptionsSha256){
        throw 'media-continuation-options-changed'
    }
}
if ($PlanOnly) {
    $migrationPlan = $null
    $sourceJournalPlan = $null
    $pendingQueuePlan = $null
    if($ApplyTypedSchemaMigration){
        if(!$SourceRoot){$SourceRoot=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)}
        $SourceRoot=(Resolve-Path -LiteralPath $SourceRoot).Path
        $migrationPlan=Get-PassageWindowEligibilityUpdatePlan `
            -DatabaseState (Get-PassageWindowEligibilityDatabaseState -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration -ConnectionString (Get-DeploymentSqlConnectionString)) `
            -ExpectedDatabaseIdentity $ExpectedSourceJournalDatabaseIdentity -Sql (Get-PassageWindowEligibilityUpdateSql $SourceRoot)
        $migrationPlan.helper='update the existing readonly broker payload before DDL; preserve exact policy bytes, grants and original task state'
        if($mediaPredecessor){$migrationPlan.held_predecessor=$mediaPredecessor.ReleaseId}
        if($ancestorOperatorRefreshRequired){$migrationPlan.apply_blocker='installed allowlist operator requires a supported package and payload-binding refresh'}
    }
    if($EnsureSourceDeletionPendingQueueIndex){
        if(!$SourceRoot){$SourceRoot=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)}
        $SourceRoot=(Resolve-Path -LiteralPath $SourceRoot).Path
        $pendingQueuePlan=Get-SourceDeletionPendingQueueUpdatePlan `
            -DatabaseState (Get-SourceDeletionPendingQueueDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)) `
            -ExpectedDatabaseIdentity $ExpectedSourceJournalDatabaseIdentity -Sql (Get-SourceDeletionPendingQueueUpdateSql $SourceRoot)
    }
    if($ApplyVectorPublicationMetadataMigration){
        if(!$SourceRoot){$SourceRoot=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)}
        $SourceRoot=(Resolve-Path -LiteralPath $SourceRoot).Path
        $migrationPlan=Get-VectorPublicationMetadataUpdatePlan `
            -DatabaseState (Get-VectorPublicationMetadataDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)) `
            -ExpectedDatabaseIdentity $ExpectedSourceJournalDatabaseIdentity -Sql (Get-VectorPublicationMetadataUpdateSql $SourceRoot)
    }
    if ($sourceJournalMode) {
        $journalDatabase=Get-SourceJournalDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)
        Assert-SourceJournalSchema -DatabaseState $journalDatabase -AllowBaseline:(!$DisableIncrementalSourceScanning)
        if ($journalDatabase.Identity -cne $ExpectedSourceJournalDatabaseIdentity) {throw 'journal-release-database-incarnation-changed'}
        $sourceJournalPlan=@{Mode=$(if($DisableIncrementalSourceScanning){'feature-off-with-stopped-retirement'}elseif($SourceJournalAllowlistOnly){'allowlist-only'}else{'events-and-weekly-metadata'});
            DetectionPolicy='events-weekly-metadata-v1';MetadataReconciliationSeconds=604800;
            PolicyOperator=$(if($DisableIncrementalSourceScanning){@{Root=$SourceJournalPolicyOperatorRoot;Sha256=$ExpectedSourceJournalPolicyOperatorSha256}}else{'reviewed newly installed helper payload'});
            Transition='stopped native-slot-fenced retirement of verification-only debt; exact prior state/manifests archived; specific pending changes preserved; root pause state preserved';
            DatabaseIdentity=$journalDatabase.Identity;SqlSha256=(Get-SourceJournalMigrationContract).UpSha256;
            ConfigurationBeforeSha256=$sourceJournalChange.BeforeHash;ConfigurationAfterSha256=$sourceJournalChange.AfterHash;
            OptionsSha256=$sourceJournalChange.OptionsSha256;HelperRoot=$SourceJournalHelperRoot;
            RepairMode=$sourceJournalRelease.RepairMode;
            HelperTask=$(if($ApplyIncrementalSourceScanning){Get-SourceJournalHelperTaskObservation -InstallRoot $SourceJournalHelperRoot -TaskName 'FluxKnowledge.SourceAccess'}else{'not required for feature-off'});
            Ordering=$(if($DisableIncrementalSourceScanning){'stop and hold; reviewed installed set; feature-off configuration; native-slot-fenced verification retirement; compatible candidate start and release'}else{'stop and hold; complete reviewed Web/Outlook/helper set; configuration; durable intent; exact schema admission without replay; stopped audited metadata-policy transition; held IIS-identity transport; release'});
            Recovery='no Down or predecessor restoration after any feature/intent/config evidence or unavailable rollback boundary; retain matching set and hold';
            Transport=$(if($DisableIncrementalSourceScanning){'independent of helper availability; no transport or repair-mode admission'}else{'pre-migration native state only, transport explicitly deferred; query/read and bound repair mode under held IIS before activation release'});
            Models='no acquisition or model-store changes'}
        if ($SourceJournalAllowlistOnly) {
            $sourceJournalPlan.ExpectedApprovedVolumes=(ConvertFrom-UniqueConfigurationJson $sourceJournalChange.Before).SourceJournal.ApprovedVolumes
            $sourceJournalPlan.ApprovedVolumes=(ConvertFrom-UniqueConfigurationJson $sourceJournalChange.After).SourceJournal.ApprovedVolumes
        }
    }
    $hostingPlan = $null
    $planSourceRoot=if ($SourceRoot) { (Resolve-Path -LiteralPath $SourceRoot).Path } else { Split-Path -Parent (Split-Path -Parent $PSScriptRoot) }
    $sourceDeletionCleanupPlanDatabase=Get-SourceDeletionCleanupCandidateDatabase -Root $planSourceRoot -MigrationMode ([bool]$ApplyResumableSourceDeletionCleanupMigration) `
        -ReadState { Get-SourceDeletionCleanupDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString) }
    if ($ApplyResumableSourceDeletionCleanupMigration) {
        $contract=Get-SourceDeletionCleanupMigrationContract
        $database=$sourceDeletionCleanupPlanDatabase
        Assert-SourceDeletionCleanupCompanionDatabase -Expected $database
        $migrationPlan=[ordered]@{ baseline=$contract.Baseline; target=$contract.Target; database_identity=$database.Identity;
            current_history=$database.History; generated_up_sha256=$contract.UpSha256; schema_sha256=$contract.SchemaSha256;
            runnable_deletions=$database.RunnableCount; legacy_operations_sha256=$database.LegacySha256;
            activation='durable attempt receipt; exact history/schema and unchanged operations; zero queued/leased deletions before SQL and candidate start';
            rollback='no Down or SQL replay; verified prior payloads stopped, task disabled, hold retained; separately reviewed forward recovery';
            retry='no deletion retry during deployment; separately authorised public retry after successful release' }
        if ($SourceDeletionAcceptanceMaintenanceReceipt) {
            Import-Module WebAdministration -ErrorAction Stop
            $maintenance=Assert-SourceDeletionAcceptanceMaintenance -ReceiptPath $SourceDeletionAcceptanceMaintenanceReceipt `
                -ExpectedSha256 $ExpectedSourceDeletionAcceptanceMaintenanceReceiptSha256
            $migrationPlan.maintenance_receipt_sha256=$ExpectedSourceDeletionAcceptanceMaintenanceReceiptSha256
            $migrationPlan.original_task_enabled=$maintenance.Original.Task.Enabled
        }
    }
    if ($ApplyRepositoryRecoveryAuthorityMigration) {
        $contract=Get-RepositoryRecoveryMigrationContract
        $database=Get-RepositoryRecoveryDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)
        Assert-RepositoryRecoveryDatabaseMatch (Get-RepositoryRecoveryDatabaseState -ConnectionString (Get-RepositoryRecoveryCompanionConnectionString)) $database
        Assert-RepositoryRecoveryMigrationBaseline $database -RequireOriginal:(-not ($ReconcileRepositoryRecoveryRelease -or $ResumeRepositoryRecoveryActivationRelease))
        $task=Get-RepositoryRecoveryTaskObservation
        $migrationPlan=[ordered]@{ baseline=$contract.Baseline; target=$contract.Target; generated_up_sha256=$contract.UpSha256;
            database_identity=$database.Identity; current_history=$database.History; columns=$database.Columns;
            target_columns=(Get-RepositoryRecoveryTargetState $(if ($ReconcileRepositoryRecoveryRelease -or $ResumeRepositoryRecoveryActivationRelease) {
                $savedRelease=if ($ReconcileRepositoryRecoveryRelease) { $ReconcileRepositoryRecoveryRelease } else { $ResumeRepositoryRecoveryActivationRelease }
                (Read-RepositoryRecoveryReleaseReceipt (Join-Path (Join-Path $IncrementalRecoveryRoot $savedRelease) 'repository-recovery-receipt.json')).Binding.OriginalDatabase
            } else { $database })).Columns;
            required_permissions='DATABASE ALTER and migration-history INSERT';
            activation='verified release hold, task exit and exact GPU/IIS drain before either live payload changes';
            retained_validation='versioned explicit projections, saved vector bytes, prior replay/ownership evidence; two new fields remain null';
            rollback='preserve additive schema/evidence; restore verified payloads with incompatible predecessor stopped, task disabled and hold retained';
            task_enabled=$task.Enabled; task_identity_sha256=$task.IdentityHash; hidden_launcher_sha256=$task.LauncherSha256;
            original_web_sha256=(Get-HybridPayloadFingerprint $CanonicalDeployRoot);
            original_companion_sha256=(Get-HybridPayloadFingerprint $InteractiveHostRoot);
            reconciliation='migration-only inspection of an exact saved receipt; completed duplicate verifies and returns saved result; no payload/worker/hold replay';
            reconcile_release=$ReconcileRepositoryRecoveryRelease; resume_prepared_release=$ResumeRepositoryRecoveryPreparedRelease;
            resume_activation_release=$ResumeRepositoryRecoveryActivationRelease }
        if ($ReconcileRepositoryRecoveryRelease) {
            $saved=Read-RepositoryRecoveryReleaseReceipt (Join-Path (Join-Path $IncrementalRecoveryRoot $ReconcileRepositoryRecoveryRelease) 'repository-recovery-receipt.json')
            $migrationPlan.saved_phase=$saved.Phase
            if ((Get-RepositoryRecoveryValueHash $database.History) -ceq (Get-RepositoryRecoveryValueHash $saved.Binding.TargetDatabase.History)) {
                Assert-RepositoryRecoveryDatabaseMatch $database $saved.Binding.TargetDatabase
            } else { Assert-RepositoryRecoveryDatabaseMatch $database $saved.Binding.OriginalDatabase }
        } elseif ($ResumeRepositoryRecoveryActivationRelease) {
            if ([string]::IsNullOrWhiteSpace($SourceRoot)) { $SourceRoot=Split-Path -Parent (Split-Path -Parent $PSScriptRoot) }
            $SourceRoot=(Resolve-Path -LiteralPath $SourceRoot).Path
            $operatorCommit=(& git -C $SourceRoot rev-parse HEAD 2>&1 | Out-String).Trim()
            if ($LASTEXITCODE -ne 0 -or $operatorCommit -cnotmatch '^[0-9a-f]{40}$') { throw 'Activation resume requires an exact operator commit.' }
            $migrationPlan.activation_continuation=Invoke-RepositoryRecoveryIisUpdate -SourceRoot $SourceRoot -Commit $operatorCommit `
                -ExistingRelease $ResumeRepositoryRecoveryActivationRelease -ResumeActivation -InspectActivation -CancelledQueryTaskId $AcknowledgeCancelledQueryTaskId -ExpectedCancelledQueryTaskSha256 $ExpectedCancelledQueryTaskSha256
        } elseif ($ResumeRepositoryRecoveryPreparedRelease) {
            if ([string]::IsNullOrWhiteSpace($SourceRoot)) { $SourceRoot=Split-Path -Parent (Split-Path -Parent $PSScriptRoot) }
            $SourceRoot=(Resolve-Path -LiteralPath $SourceRoot).Path
            $operatorCommit=(& git -C $SourceRoot rev-parse HEAD 2>&1 | Out-String).Trim()
            if ($LASTEXITCODE -ne 0 -or $operatorCommit -cnotmatch '^[0-9a-f]{40}$') { throw 'Prepared resume requires an exact operator commit.' }
            $migrationPlan.prepared_continuation=Invoke-RepositoryRecoveryIisUpdate -SourceRoot $SourceRoot -Commit $operatorCommit `
                -ExistingRelease $ResumeRepositoryRecoveryPreparedRelease -ResumePrepared -InspectPrepared
        } elseif (Test-Path -LiteralPath $ValidationHoldPath) { throw 'repository-recovery-existing-hold; identify its exact release before applying.' }
    }
    if ($EnableUnattendedDiscovery) {
        $hostingBefore = Get-IncrementalIisHostingSettings
        if (!$hostingBefore.ModuleEnabled) { throw 'Application Initialization must be enabled before unattended discovery.' }
        $hostingPlan = [ordered]@{
            before = $hostingBefore
            after = @{ StartMode='AlwaysRunning'; IdleTimeout='00:00:00'; PreloadEnabled=$true }
            activation = 'held GPU drain and exact worker exit, then scoped atomic settings before application start'
            rollback = 'restore and verify exact captured settings before predecessor start; drift or uncertainty retains hold'
        }
    }
    if ($ApplyHybridPassageRebuild) {
        $contract = Get-HybridPassageMigrationContract
        $history = @(Get-AppliedMigrationIds)
        if ($PatchHybridRebuildRelease -or $ResumeHybridPatchRelease) {
            $patchRelease=if ($PatchHybridRebuildRelease) { $PatchHybridRebuildRelease } else {
                $patchRoot=Join-Path $IncrementalRecoveryRoot $ResumeHybridPatchRelease
                Assert-NotReparsePoint -Path $patchRoot -Message 'hybrid-patch-plan-root-unsafe'
                $patchBindingPath=Join-Path $patchRoot 'patch-binding.json'
                Assert-NotReparsePoint -Path $patchBindingPath -Message 'hybrid-patch-plan-binding-unsafe'
                (Get-Content -LiteralPath $patchBindingPath -Raw | ConvertFrom-Json -AsHashtable).Predecessor.ReleaseId
            }
            $patch=Get-HybridPatchBinding -RecoveryRoot $IncrementalRecoveryRoot -ReleaseId $patchRelease -ConnectionString (Get-DeploymentSqlConnectionString)
            Assert-HybridMigrationHistory -OriginalHistory $patch.OriginalHistory -CurrentHistory $history
            if ($history[-1] -cne $contract.Target) { throw 'hybrid-patch-plan-schema-mismatch' }
            if ($PatchHybridRebuildRelease) {
                Assert-HybridDeploymentHoldOwner -Path $ValidationHoldPath -ReleaseId $patch.ReleaseId -OperationId $patch.OperationId
            }
            $migrationPlan=[ordered]@{
                kind='same-operation-forward-patch'; migrations=$false; reset=$false; prepare=$false
                predecessor=$patch; resume_patch_release=$ResumeHybridPatchRelease; patch_predecessor_release=$PatchHybridRebuildRelease
                expected_candidate_hash=$ExpectedPatchCandidateHash; expected_operator_hash=$ExpectedPatchOperatorHash
                source_commit=$(if ($SourceRoot) { (& git -C $SourceRoot rev-parse HEAD 2>&1 | Out-String).Trim() } else { $null })
                current_history=$history; schema_target=$contract.Target
                gpu_drain='deny admissions; allow current OCR page; prove capacity release and exact IIS worker exit'
                activation='new verified native-tokenizer-runtime-lifetime payload; same model files and unchanged configuration'
                recovery='immutable predecessor and patch binding; forward-only exact patch release replay; same operation, epoch and checkpoints'
                completion='same-operation finish, preserved inputs, held loopback probes, then hold release'
            }
        }
        elseif ($ResumeHybridRebuildRelease) {
            $resumePath = Join-Path (Join-Path $IncrementalRecoveryRoot $ResumeHybridRebuildRelease) 'hybrid-state.json'
            $resume = Get-Content -LiteralPath $resumePath -Raw | ConvertFrom-Json -AsHashtable
            Assert-HybridMigrationHistory -OriginalHistory $resume.OriginalHistory -CurrentHistory $history
        }
        elseif ($ReplaceHybridRebuildRelease) {
            $replacement = Get-HybridReplacementBinding -RecoveryRoot $IncrementalRecoveryRoot -ReleaseId $ReplaceHybridRebuildRelease -ConnectionString (Get-DeploymentSqlConnectionString)
            Assert-HybridDeploymentHoldOwner -Path $ValidationHoldPath -ReleaseId $replacement.ReleaseId -OperationId $replacement.OperationId
            Assert-HybridMigrationHistory -OriginalHistory $replacement.OriginalHistory -CurrentHistory $history
        }
        else { Assert-HybridMigrationHistory -OriginalHistory $history -CurrentHistory $history }
        if (-not ($PatchHybridRebuildRelease -or $ResumeHybridPatchRelease)) { $migrationPlan = [ordered]@{
            baseline=$contract.Baseline; target=$contract.Target; current_history=$history; generated_up_sha256=$contract.UpSha256
            rebuild='replace disposable chunks, vectors and ANN generations; preserve canonical inputs and published document winners'
            gpu_drain='hold canonical admission; allow active OCR page/native cleanup to finish; prove IIS worker exit before reset'
            admission='only the exact captured rebuild worklist runs while the deployment hold remains'
            recovery='persist forward-only held recovery boundary before first schema command; resume same release, database and operation'
            activation='Search:HybridPassagesEnabled=true; pinned offline BGE-M3 and BGE-reranker-v2-m3; load/run/unload'
            completion='verify SQL/native membership and Full-Text population, preserved input/publication fingerprints and loopback readiness before hold release'
            resume_release=$ResumeHybridRebuildRelease
            replace_release=$ReplaceHybridRebuildRelease
            replacement=$(if ($ReplaceHybridRebuildRelease) { $replacement } else { $null })
        } }
    }
    if ($ApplyMigrations) {
        if ([string]::IsNullOrWhiteSpace($SourceRoot)) {
            $SourceRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
        }
        $SourceRoot = (Resolve-Path -LiteralPath $SourceRoot -ErrorAction Stop).Path
        $migrationPath = Join-Path $SourceRoot ("src\FluxKnowledge.Infrastructure.SqlServer\Persistence\Migrations\{0}.cs" -f $SourceDeletionMigrationTarget)
        if (-not (Test-Path -LiteralPath $migrationPath -PathType Leaf)) {
            throw "The reviewed source-deletion migration is missing from SourceRoot."
        }
        $history = Get-AppliedMigrationIds
        Assert-SourceDeletionMigrationBaseline -AppliedMigrationIds $history
        $migrationPlan = [ordered]@{
            baseline = $SourceDeletionMigrationBaseline
            target = $SourceDeletionMigrationTarget
            current_history = @($history)
            migration_file_sha256 = (Get-FileHash -LiteralPath $migrationPath -Algorithm SHA256).Hash
            generated_script_sha256 = $SourceDeletionMigrationScriptSha256
            required_permission = "DATABASE ALTER"
            rollback = "before validation-hold release only; only when no lifecycle or retired-generation state exists"
        }
    }
    if ($ApplyCorpusChunkFullTextMigration) {
        $contract = Get-CorpusFullTextMigrationContract
        $databaseState = Get-CorpusFullTextDatabaseState
        Assert-CorpusFullTextMigrationBaseline $databaseState
        $migrationPlan = [ordered]@{
            baseline=$contract.Baseline; target=$contract.Target; current_history=@($databaseState.History)
            generated_up_sha256=$contract.UpSha256; generated_down_sha256=$contract.DownSha256
            required_permission='DATABASE ALTER'; prerequisites='Full-Text installed, FluxKnowledge catalogue, unique bigint PK_TextChunks, no existing chunk Full-Text index'
            rollback='before hold release: exact original history, absent chunk Full-Text index, prior payload and probes verified; otherwise hold retained'
            population='asynchronous; verify full population after deployment before claiming Full-Text readiness'
        }
    }
    if ($ApplyCodeDisclosureProofMigration) {
        $contract = Get-CodeDisclosureMigrationContract
        if ([string]::IsNullOrWhiteSpace($SourceRoot)) { $SourceRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot) }
        $SourceRoot = (Resolve-Path -LiteralPath $SourceRoot).Path
        $migrationPath = Join-Path $SourceRoot ("src/FluxKnowledge.Infrastructure.SqlServer/Persistence/Migrations/{0}.cs" -f $contract.Target)
        if (!(Test-Path -LiteralPath $migrationPath -PathType Leaf)) { throw 'The reviewed code disclosure migration is missing from SourceRoot.' }
        $databaseState = Get-CodeDisclosureDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)
        Assert-CodeDisclosureMigrationBaseline $databaseState
        if ($databaseState.History[-1] -ceq $contract.Baseline -and !$databaseState.CanAlter) { throw 'Code disclosure migration requires DATABASE ALTER permission.' }
        $migrationPlan = [ordered]@{
            baseline=$contract.Baseline; target=$contract.Target; current_history=@($databaseState.History)
            generated_up_sha256=$contract.UpSha256; schema_sha256=$contract.SchemaSha256
            migration_file_sha256=(Get-FileHash -LiteralPath $migrationPath -Algorithm SHA256).Hash
            already_applied=($databaseState.History[-1] -ceq $contract.Target)
            required_permission='DATABASE ALTER for missing schema'
            backfill='automatic model-free derived proofs after validation-hold release; no Publish replay or ANN rebuild'
            rollback='retain additive schema; restore compatible prior payload only after exact old/new schema and prior probes; uncertainty retains hold'
        }
    }
    [ordered]@{
        mode = "plan-only"
        site_name = "FluxKnowledge"
        claude_adapter = 'Routine releases only: refresh the registered I:\FluxKnowledge\ClaudeCode\flux-hook.ps1 from the release commit after readiness, preserving edits and a previous copy.'
        site_url = "http://127.0.0.1:5137"
        application_root = $CanonicalDeployRoot
        interactive_host_root = $InteractiveHostRoot
        interactive_host_task = $InteractiveHostTaskName
        interactive_host_activation = "next ordinary scheduled run; never triggered by deployment"
        recovery_root = $CanonicalRecoveryRoot
        cpu_search_owner_file = Get-CpuSearchOwnerFilePlan
        source_verification_reader_file = Get-SourceVerificationReaderFilePlan
        migrations = [bool]$applyAnyMigration
        migration_plan = $migrationPlan
        source_journal_release = $sourceJournalPlan
        index_format_admission = Get-DeploymentIndexAdmissionPlan
        source_journal_admission = @{
            expected_database_identity=$ExpectedSourceJournalDatabaseIdentity
            reviewed_installed_payloads=@($ReviewedSourceJournalPayloads)
            installed_roots=@(Get-DeploymentSourceJournalPayloads)
            boundary='A protected routine update checks the bound database and retired CLI before opening a recovery writer, then checks the exact published set before stopping hosts. Activation, task reenable and hold release recheck the installed set.'
        }
        source_deletion_pending_queue = $pendingQueuePlan
        recovery_reference_audit = 'after successful routine release, the privileged updater seals the exact Recovery and Index roots after releasing its writer'
        clean_slate = $false
        preserved = @("Config", "Data", "Runtime", "Recovery", "CodexPlugin")
        source_access_helper_refresh = if($RefreshSourceAccessHelper){@{NoMigrations=$true;Task=$refreshHelperTask;
            PlanSha256=$refreshReview.Sha256;ReviewedBindings=$refreshReview.Evidence;RepairPolicyPreserved=$true;JournalPolicyPreserved=$true}}else{$null}
        recover_stopped_pool = [bool]$RecoverStoppedPool
        stopped_release_recovery = if ($stoppedRecoveryBinding) {
            @{ binding=$StoppedRecoveryBindingPath; sha256=$ExpectedStoppedRecoveryBindingSha256;
                readiness_polling_budget_seconds=$(if($StoppedRecoveryReadinessBudgetSeconds -gt 0){$StoppedRecoveryReadinessBudgetSeconds}else{$ReadinessTimeoutSeconds});
                individual_probe_timeout_seconds=$ReadinessTimeoutSeconds;
                prior_release=$stoppedRecoveryBinding.PriorReleaseId; hold='atomic transfer of exact owned deny-all hold after fresh stopped-owner proof';
                companion_enabled_after_validation=$stoppedRecoveryBinding.EnableCompanionAfterValidation;
                recovery='forward-only; retain compatible candidate set and owned hold on failure' }
        } else { $null }
        offline_code_maintenance = if ($OfflineCodeMaintenanceReceipt) {
            Assert-OfflineCodeMaintenance -RequireStopped -OriginalPayloads
            @{ receipt=$OfflineCodeMaintenanceReceipt; sha256=$ExpectedOfflineCodeMaintenanceReceiptSha256;
                index='preserve current format2 generation; no conversion'; gpu='preserve historical reservations';
                recovery='before start: stopped rollback; after start intent: retain matching pair and hold for fresh stop/forward recovery' }
        } else { $null }
        unattended_discovery_hosting = $hostingPlan
        media_transcription_configuration = if ($mediaConfigurationChange) {
            @{ options_sha256=$mediaConfigurationChange.OptionsHash; before_sha256=$mediaConfigurationChange.BeforeHash;
               after_sha256=$mediaConfigurationChange.AfterHash; approved=$mediaConfigurationChange.Options;
               activation='atomic replacement under hold after exact schema, stop and payload checks; retain verified predecessor configuration' }
        } else { $null }
        dashboard_snapshots = if($dashboardSnapshotChange){@{
            database_option='ALLOW_SNAPSHOT_ISOLATION ON only, require fully ON before start; RCSI/ADR unchanged';
            before_sha256=$dashboardSnapshotChange.BeforeHash;after_sha256=$dashboardSnapshotChange.AfterHash;
            rollback='restore exact original configuration/payload pair before start; leave option ON; retain hold after any ambiguous activation/start/release'
        }}else{$null}
        source_access_configuration = if ($sourceAccessChange) { @{
            enabled=$sourceAccessChange.Enabled; pipe=$sourceAccessChange.PipeName;
            before_sha256=$sourceAccessChange.BeforeHash; after_sha256=$sourceAccessChange.AfterHash;
            activation='after exact worker exit, under deployment hold; verify before hold release';
            rollback='restore exact prior config before predecessor start; unknown drift retains hold; no rollback after release attempt'
        } } else { $null }
        payload_acl = "inherit-from-live-root"
        rollback_boundary = 'all restoration paths require an available source-journal boundary with no feature, configuration, intent or interrupted helper evidence; otherwise retain the current compatible set and deployment hold'
        rollback = if ($ApplyTypedSchemaMigration) { 'retain the observed exact schema, candidate roles and owned hold; no Down or predecessor start after migration attempt' } elseif ($EnsureSourceDeletionPendingQueueIndex) { 'retain operational index, stopped hosts and owned hold on failure; reviewed forward recovery only' } elseif ($ApplyVectorPublicationMetadataMigration) { 'no Down or predecessor start; retain old/new schema and exact payload set under hold for typed stopped recovery' } elseif ($stoppedRecoveryBinding) { 'forward-only; retain compatible candidate set and owned hold on failure' } elseif ($OfflineCodeMaintenanceReceipt) { 'before start: stopped rollback; after start intent: matching pair retained for fresh stopped forward recovery; after hold release: reconcile current state' } elseif ($ApplyResumableSourceDeletionCleanupMigration -or $ApplyRepositoryRecoveryAuthorityMigration) { 'preserve-schema-and-evidence; verified-prior-payloads-stopped-task-disabled-hold-retained' } elseif ($RecoverStoppedPool) { 'restore-prior-payloads-with-pool-stopped-and-hold-retained' } elseif ($PatchHybridRebuildRelease -or $ResumeHybridPatchRelease) { 'forward-only after activation intent; predecessor payload/packet retained, hold denied on failure' } elseif ($ApplyHybridPassageRebuild) { 'before-schema: original payload; after-schema: held forward recovery with retained original payload/configuration' } else { "automatic-application-and-interactive-host-payload-restore" }
        gpu_drain = if ($OfflineCodeMaintenanceReceipt) { 'fresh reviewed stopped-owner proof; no GPU settlement claimed' } else { 'deny admissions; allow active OCR page and native cleanup to finish; prove exact IIS worker exit before each payload swap stop' }
        deployment_validation_hold = $true
        candidate_validation = if ($PatchHybridRebuildRelease -or $ResumeHybridPatchRelease) { 'same-operation-epoch-checkpoint-continuity-preserved-inputs-and-loopback-probes' } elseif ($ApplyHybridPassageRebuild) { 'held-exact-rebuild-finalisation-preserved-inputs-and-loopback-probes' } elseif ($DeferReadinessForScopedRemediation) {
            "held-live-and-index-health probes, exact-ready-503 and unchanged-retained-pipeline-state"
        }
        else {
            "held-loopback-probes-and-unchanged-retained-pipeline-state"
        }
        readiness_remediation = if ($DeferReadinessForScopedRemediation) {
            "requires exact readiness HTTP 503 under hold; after release accepts HTTP 200 ready or HTTP 503 pending"
        }
        else {
            $null
        }
    } | ConvertTo-Json -Depth 8
    exit 0
}
if (-not $Apply) {
    throw "Incremental IIS deployment requires -Apply after reviewing the plan."
}

if ([string]::IsNullOrWhiteSpace($SourceRoot)) {
    $SourceRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
}
$SourceRoot = (Resolve-Path -LiteralPath $SourceRoot -ErrorAction Stop).Path
$webProject = Join-Path $SourceRoot "src\FluxKnowledge.Web\FluxKnowledge.Web.csproj"
if (-not (Test-Path -LiteralPath $webProject -PathType Leaf)) {
    throw "The FluxKnowledge Web project is missing from SourceRoot."
}
$interactiveHostProject = Join-Path $SourceRoot "src\FluxKnowledge.OutlookHost\FluxKnowledge.OutlookHost.csproj"
if (-not (Test-Path -LiteralPath $interactiveHostProject -PathType Leaf)) {
    throw "The FluxKnowledge interactive-host project is missing from SourceRoot."
}

$sourceStatus = (& git -C $SourceRoot status --porcelain 2>&1 | Out-String).Trim()
if ($LASTEXITCODE -ne 0) {
    throw "SourceRoot must be a readable Git checkout."
}
if (-not [string]::IsNullOrWhiteSpace($sourceStatus)) {
    throw "SourceRoot has uncommitted changes; incremental IIS deployment requires an immutable committed payload."
}
$routineArguments=@('SourceRoot','SiteName','SiteUrl','DeployRoot','ReadinessTimeoutSeconds','Apply',
    'ReviewedSourceJournalPayloads','ExpectedSourceJournalDatabaseIdentity','ReviewedLegacyIndexPayloads')
$routineRelease=@($PSBoundParameters.Keys | Where-Object { $_ -cnotin $routineArguments }).Count -eq 0
$routineJournalProtected=$false
$migrationPlan = $null
$corpusMigrationState = $null
$codeDisclosureMigrationState = $null
$sourceDeletionCleanupState = $null
$sourceDeletionMaintenance = $null
$pendingQueueSql = $null
if($ApplyTypedSchemaMigration){
    $migrationPlan=@{Up=(Get-PassageWindowEligibilityUpdateSql $SourceRoot)}
    $null=Get-PassageWindowEligibilityUpdatePlan `
        -DatabaseState (Get-PassageWindowEligibilityDatabaseState -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration -ConnectionString (Get-DeploymentSqlConnectionString)) `
        -ExpectedDatabaseIdentity $ExpectedSourceJournalDatabaseIdentity -Sql $migrationPlan.Up
}
if($EnsureSourceDeletionPendingQueueIndex){
    $pendingQueueSql=Get-SourceDeletionPendingQueueUpdateSql $SourceRoot
    $null=Get-SourceDeletionPendingQueueUpdatePlan `
        -DatabaseState (Get-SourceDeletionPendingQueueDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)) `
        -ExpectedDatabaseIdentity $ExpectedSourceJournalDatabaseIdentity -Sql $pendingQueueSql
}
if($ApplyVectorPublicationMetadataMigration){
    $migrationPlan=@{Up=(Get-VectorPublicationMetadataUpdateSql $SourceRoot)}
    $vectorMetadataDatabase=Get-VectorPublicationMetadataDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)
    $null=Get-VectorPublicationMetadataUpdatePlan -DatabaseState $vectorMetadataDatabase `
        -ExpectedDatabaseIdentity $ExpectedSourceJournalDatabaseIdentity -Sql $migrationPlan.Up
}
$sourceDeletionCleanupDatabase=Get-SourceDeletionCleanupCandidateDatabase -Root $SourceRoot -MigrationMode ([bool]$ApplyResumableSourceDeletionCleanupMigration) `
    -ReadState { Get-SourceDeletionCleanupDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString) }
if ($ApplyResumableSourceDeletionCleanupMigration) { $migrationPlan=@{ Up=$null } }
if ($ApplyMigrations) {
    $migrationPath = Join-Path $SourceRoot ("src\FluxKnowledge.Infrastructure.SqlServer\Persistence\Migrations\{0}.cs" -f $SourceDeletionMigrationTarget)
    if (-not (Test-Path -LiteralPath $migrationPath -PathType Leaf)) {
        throw "The reviewed source-deletion migration is missing from SourceRoot."
    }
    $history = Get-AppliedMigrationIds
    Assert-SourceDeletionMigrationBaseline -AppliedMigrationIds $history
    $migrationPlan = [ordered]@{ Applied = $false; RollbackVerified = $true; Up = $null; Down = $null }
}
if ($ApplyCorpusChunkFullTextMigration) {
    $databaseState = Get-CorpusFullTextDatabaseState
    Assert-CorpusFullTextMigrationBaseline $databaseState
    $corpusMigrationState = New-CorpusFullTextMigrationState -OriginalHistory $databaseState.History
    $migrationPlan = @{ Up=$null; Down=$null }
}
if ($ApplyCodeDisclosureProofMigration) {
    $migrationPath = Join-Path $SourceRoot ("src/FluxKnowledge.Infrastructure.SqlServer/Persistence/Migrations/{0}.cs" -f (Get-CodeDisclosureMigrationContract).Target)
    if (!(Test-Path -LiteralPath $migrationPath -PathType Leaf)) { throw 'The reviewed code disclosure migration is missing from SourceRoot.' }
    $databaseState = Get-CodeDisclosureDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)
    Assert-CodeDisclosureMigrationBaseline $databaseState
    if ($databaseState.History[-1] -ceq (Get-CodeDisclosureMigrationContract).Baseline -and !$databaseState.CanAlter) { throw 'Code disclosure migration requires DATABASE ALTER permission.' }
    $codeDisclosureMigrationState = New-CodeDisclosureMigrationState -DatabaseState $databaseState
    $migrationPlan = @{ Up=$null }
}
$commit = (& git -C $SourceRoot rev-parse HEAD 2>&1 | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or $commit -notmatch "^[0-9a-f]{40}$") {
    throw "SourceRoot does not resolve to an immutable Git commit."
}

Import-Module WebAdministration -ErrorAction Stop
$mutex = [Threading.Mutex]::new($false, "Global\FluxKnowledge.IncrementalIisUpdate.v1")
$leaseAcquired = $false
$recoveryWriter = $null
$deploymentValidation = $null
$releaseId = $null
$interactiveHostMutationStarted = $false
$interactiveHostTaskWasEnabled = $false
$interactiveHostPreviousRoot = $null
$interactiveHostRollbackVerified = $true
$holdReleaseAttempted = $false
$holdReleased = $false
$issuedHelperRecovery=$false
$refreshPreparationStarted=$false
$hostingChange = @{ Original=$null; Desired=@{ StartMode='AlwaysRunning'; IdleTimeout='00:00:00'; PreloadEnabled=$true }
    Attempted=$false; RollbackVerified=$true; PreloadReceipt=$null }
try {
    try {
        $leaseAcquired = $mutex.WaitOne([TimeSpan]::FromMinutes(1))
    }
    catch [Threading.AbandonedMutexException] {
        $leaseAcquired = $true
    }
    if (-not $leaseAcquired) {
        throw "Another incremental IIS deployment is already in progress."
    }
    if ($routineRelease) {
        $routineJournalBoundary=Get-DeploymentSourceJournalBoundary
        $routineJournalProtected=$routineJournalBoundary.Protected
        if ($routineJournalProtected -or $ExpectedSourceJournalDatabaseIdentity) {
            if (!$routineJournalProtected -or $routineJournalBoundary.HelperRecoveryRequired -or
                $routineJournalBoundary.Database.Identity -cne $ExpectedSourceJournalDatabaseIdentity) {
                throw 'journal-routine-release-database-or-helper-binding-changed'
            }
            Assert-SourceJournalSchema $routineJournalBoundary.Database
            foreach ($role in @('Web','Cli','OutlookHost')) { [void](Get-DeploymentSourceJournalReviewedHash $role) }
            if ($ReviewedSourceJournalPayloads.Count -ne 3 -or
                (Get-HybridPayloadFingerprint (Join-Path $SourceJournalHelperRoot 'payload')) -ine
                (Get-DeploymentSourceJournalReviewedHash 'Cli')) {
                throw 'journal-routine-release-cli-binding-changed'
            }
        }
    }
    if ($ApplyAncestorReconciliationMigration -and (Test-AncestorReconciliationRequiresOperatorRefresh)) {
        throw 'ancestor-reconciliation-installed-allowlist-operator-requires-supported-refresh'
    }
    if($RefreshSourceAccessHelper){
        Assert-SourceAccessConfigurationChange $sourceJournalChange -Original
        $sourceJournalRelease.RepairMode=Get-DeploymentSourceJournalRepairMode -AllowlistOnly
        $refreshHelperTask=Get-SourceJournalHelperTaskObservation -InstallRoot $SourceJournalHelperRoot -TaskName 'FluxKnowledge.SourceAccess'
        $refreshDatabase=Get-SourceJournalDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)
        Assert-SourceJournalSchema $refreshDatabase
        if(!$refreshHelperTask.Enabled -or !$refreshHelperTask.Running -or $refreshDatabase.Identity -cne $ExpectedSourceJournalDatabaseIdentity -or
            (Get-SourceAccessHelperRefreshEvidence).Sha256 -ine $ExpectedSourceAccessHelperRefreshPlanSha256){
            throw 'source-access-helper-refresh-plan-drift'
        }
    }
    if ($stoppedRecoveryBinding) {
        Assert-IncrementalStoppedRecoveryBinding $stoppedRecoveryBinding
        if($stoppedRecoveryBinding.SourceAccessHelperRefresh -and $commit -cne $stoppedRecoveryBinding.PriorCommit){
            throw 'helper-refresh-recovery-source-commit-changed'
        }
    }
    if($ApplyVectorPublicationMetadataMigration -and $stoppedRecoveryBinding -and $commit -cne $stoppedRecoveryBinding.PriorCommit){throw 'vector-metadata-resume-source-commit-changed'}
    if(!$RecoverStoppedPool -and !$applyAnyMigration){
        Assert-HybridGpuDrainPreflight -ConnectionString (Get-DeploymentSqlConnectionString)
    }
    if ($ApplyCodexWorkspaceNotesMigration -or $ApplyMediaTranscriptionGpuMigration -or $ApplyGpuModelResidencyMigration -or $ApplyAncestorReconciliationMigration) { Assert-DeploymentSourceJournalCliWritersStopped }
    # Register before every Recovery write, including continuation/failure packets.
    # This scope launches external children; parent exit is insufficient on failure.
    if ($ApplyMediaTranscriptionGpuMigration) {
        Assert-SourceAccessConfigurationChange $mediaConfigurationChange -Original
    }
    $writerBinding=@{}
    if ($routineJournalProtected) { $writerBinding.ExpectedDatabaseIdentity=$ExpectedSourceJournalDatabaseIdentity }
    $recoveryWriter = Start-RecoveryReferenceWrite -ConnectionString (Get-DeploymentSqlConnectionString) -RecoveryRoot $CanonicalRecoveryRoot @writerBinding

    if ($ApplyRepositoryRecoveryAuthorityMigration -and $ReconcileRepositoryRecoveryRelease) {
        Invoke-RepositoryRecoveryIisUpdate -SourceRoot $SourceRoot -Commit $commit -ExistingRelease $ReconcileRepositoryRecoveryRelease
        Complete-RecoveryReferenceWrite -Lease $recoveryWriter
        return
    }
    if ($ApplyRepositoryRecoveryAuthorityMigration -and $ResumeRepositoryRecoveryPreparedRelease) {
        Invoke-RepositoryRecoveryIisUpdate -SourceRoot $SourceRoot -Commit $commit -ExistingRelease $ResumeRepositoryRecoveryPreparedRelease -ResumePrepared
        Complete-RecoveryReferenceWrite -Lease $recoveryWriter
        return
    }
    if ($ApplyRepositoryRecoveryAuthorityMigration -and $ResumeRepositoryRecoveryActivationRelease) {
        Invoke-RepositoryRecoveryIisUpdate -SourceRoot $SourceRoot -Commit $commit -ExistingRelease $ResumeRepositoryRecoveryActivationRelease -ResumeActivation -CancelledQueryTaskId $AcknowledgeCancelledQueryTaskId -ExpectedCancelledQueryTaskSha256 $ExpectedCancelledQueryTaskSha256
        Complete-RecoveryReferenceWrite -Lease $recoveryWriter
        return
    }
    Assert-IncrementalIisPreflight
    if ($sourceAccessChange) { Assert-SourceAccessConfigurationChange -Change $sourceAccessChange -Original }
    if ($dashboardSnapshotChange) { Assert-DashboardSnapshotConfigurationChange $dashboardSnapshotChange -Original }
    if ($EnableUnattendedDiscovery) {
        $hostingChange.Original = Get-IncrementalIisHostingSettings
        if (!$hostingChange.Original.ModuleEnabled) { throw 'Application Initialization must be enabled before unattended discovery.' }
    }
    Ensure-CpuSearchOwnerFile
    if ($ApplyRepositoryRecoveryAuthorityMigration) {
        Invoke-RepositoryRecoveryIisUpdate -SourceRoot $SourceRoot -Commit $commit
        Complete-RecoveryReferenceWrite -Lease $recoveryWriter
        return
    }
    if ($ApplyHybridPassageRebuild) {
        if ($PatchHybridRebuildRelease -or $ResumeHybridPatchRelease) {
            Invoke-HybridPassageIisPatch -SourceRoot $SourceRoot -Commit $commit -PredecessorRelease $PatchHybridRebuildRelease -ResumeRelease $ResumeHybridPatchRelease `
                -ExpectedCandidateHash $ExpectedPatchCandidateHash -ExpectedOperatorHash $ExpectedPatchOperatorHash
            Complete-RecoveryReferenceWrite -Lease $recoveryWriter
            return
        }
        Invoke-HybridPassageIisUpdate -SourceRoot $SourceRoot -Commit $commit -ResumeRelease $ResumeHybridRebuildRelease -ReplaceRelease $ReplaceHybridRebuildRelease
        Complete-RecoveryReferenceWrite -Lease $recoveryWriter
        return
    }
    if (-not (Test-Path -LiteralPath $IncrementalRecoveryRoot -PathType Container)) {
        New-Item -ItemType Directory -Path $IncrementalRecoveryRoot -Force | Out-Null
    }
    Assert-NotReparsePoint `
        -Path $IncrementalRecoveryRoot `
        -Message "The incremental recovery root cannot be a reparse point."

    $releaseId = "{0}-{1}" -f [DateTime]::UtcNow.ToString("yyyyMMddTHHmmssZ"), $commit.Substring(0, 12)
    $releaseRoot = Join-Path $IncrementalRecoveryRoot $releaseId
    if (Test-Path -LiteralPath $releaseRoot) {
        throw "The incremental recovery release directory already exists."
    }
    New-Item -ItemType Directory -Path $releaseRoot -Force | Out-Null
    if ($sourceAccessChange) {
        [IO.File]::WriteAllBytes((Join-Path $releaseRoot 'source-access-config-before.json'),$sourceAccessChange.Before)
        [IO.File]::WriteAllBytes((Join-Path $releaseRoot 'source-access-config-after.json'),$sourceAccessChange.After)
    }
    if($dashboardSnapshotChange) {
        [IO.File]::WriteAllBytes((Join-Path $releaseRoot 'dashboard-config-before.json'),$dashboardSnapshotChange.Before)
        [IO.File]::WriteAllBytes((Join-Path $releaseRoot 'dashboard-config-after.json'),$dashboardSnapshotChange.After)
    }
    Assert-NotReparsePoint `
        -Path $releaseRoot `
        -Message "The incremental recovery release directory cannot be a reparse point."
    if ($EnableUnattendedDiscovery) {
        [ordered]@{ Original=$hostingChange.Original; Desired=$hostingChange.Desired } | ConvertTo-Json -Depth 3 |
            Set-Content -LiteralPath (Join-Path $releaseRoot 'iis-hosting-settings.json') -Encoding utf8
    }
    $candidateRoot = Join-Path $releaseRoot "candidate"
    $previousRoot = Join-Path $releaseRoot "previous"
    $failedRoot = Join-Path $releaseRoot "failed"
    $interactiveHostCandidateRoot = Join-Path $releaseRoot "candidate-interactive-host"
    $interactiveHostPreviousRoot = Join-Path $releaseRoot "previous-interactive-host"
    $deploymentValidation = @{ HoldCreated = $false; Baseline = $null; MigrationsApplied = $false; RollbackVerified = $true; PayloadRollbackVerified = $false; JournalRecoveryRequired = $false; ApplicationStopFailed = $false }

    & dotnet publish $webProject -c Release --no-restore --nologo -o $candidateRoot
    if ($LASTEXITCODE -ne 0) {
        throw "Publishing the incremental IIS candidate failed."
    }
    Test-ApplicationPayload -Path $candidateRoot
    Publish-InteractiveHostCandidate -SourceRoot $SourceRoot -CandidateRoot $interactiveHostCandidateRoot
    if ($routineJournalProtected) {
        $candidatePayloads=@(
            @{Role='Web';Root=$candidateRoot}
            @{Role='Cli';Root=(Join-Path $SourceJournalHelperRoot 'payload')}
            @{Role='OutlookHost';Root=$interactiveHostCandidateRoot}
        )
        Invoke-DeploymentSourceJournalAdmission -CandidatePayloads $candidatePayloads -Action {}
    }
    if ($sourceJournalMode) {
        $journalDatabase=Get-SourceJournalDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)
        Assert-SourceJournalSchema -DatabaseState $journalDatabase -AllowBaseline:(!$DisableIncrementalSourceScanning)
        if ($journalDatabase.Identity -cne $ExpectedSourceJournalDatabaseIdentity) {throw 'journal-release-database-incarnation-changed'}
        foreach ($payload in @(@{Role='Web';Root=$candidateRoot},@{Role='OutlookHost';Root=$interactiveHostCandidateRoot})) {
            if ((Get-HybridPayloadFingerprint $payload.Root) -cne (Get-DeploymentSourceJournalReviewedHash $payload.Role)) {
                throw 'journal-release-published-payload-not-reviewed'
            }
        }
        if ($ApplyIncrementalSourceScanning) {
            $sourceJournalSqlBytes=Read-SourceJournalMigrationSql
            $sourceJournalHelperCandidateRoot=Join-Path $releaseRoot 'candidate-source-helper'
            $security=[Security.AccessControl.RawSecurityDescriptor]::new('O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)')
            $descriptor=[byte[]]::new($security.BinaryLength);$security.GetBinaryForm($descriptor,0)
            $privateRoot=[FluxSourceAccessInstallFile]::CreatePrivateDirectory($sourceJournalHelperCandidateRoot,$descriptor)
            try {
                & dotnet publish (Join-Path $SourceRoot 'src/FluxKnowledge.Cli/FluxKnowledge.Cli.csproj') -c Release --no-restore --nologo -o $sourceJournalHelperCandidateRoot
                if ($LASTEXITCODE -ne 0) {throw 'journal-release-helper-publish-failed'}
            } finally {$privateRoot.Dispose()}
            if ((Get-HybridPayloadFingerprint $sourceJournalHelperCandidateRoot) -cne (Get-DeploymentSourceJournalReviewedHash 'Cli')) {
                throw 'journal-release-published-helper-not-reviewed'
            }
            $options=(ConvertFrom-UniqueConfigurationJson $sourceJournalChange.After).SourceJournal
            $sourceJournalMigrationState=New-SourceJournalMigrationState -DatabaseState $journalDatabase -ReceiptDirectory $releaseRoot `
                -ReleaseId $releaseId -SqlSha256 (Get-SourceJournalMigrationContract).UpSha256
            $sourceJournalHelperState=New-SourceJournalHelperUpdate -InstallRoot $SourceJournalHelperRoot -TaskName 'FluxKnowledge.SourceAccess' `
                -ReleaseId $releaseId -CandidatePath $sourceJournalHelperCandidateRoot `
                -ExpectedCandidateSha256 (Get-SourceJournalHelperPayloadManifest $sourceJournalHelperCandidateRoot).Sha256 `
                -TaskObservation (Get-SourceJournalHelperTaskObservation -InstallRoot $SourceJournalHelperRoot -TaskName 'FluxKnowledge.SourceAccess') `
                -PipeName $options.PipeName -ApprovedVolumes $options.ApprovedVolumes `
                -ExpectedJournalPolicySha256 $sourceJournalRelease.RepairMode.ExpectedJournalPolicySha256
            if((ConvertFrom-UniqueConfigurationJson $sourceJournalHelperState.Policy.After).RepairEnabled -cne $sourceJournalRelease.RepairMode.HelperEnabled){
                throw 'journal-release-repair-policy-changed-after-preflight'
            }
            $sourceJournalNativePorts=New-SourceJournalHelperNativeTaskPorts -State $sourceJournalHelperState `
                -AssertApplicationStopped {Assert-DeploymentSourceJournalReleaseStopped} `
                -Probe {param($journal) Test-DeploymentSourceJournalHelperNativeState $journal}
        } elseif ((Get-HybridPayloadFingerprint (Join-Path $SourceJournalHelperRoot 'payload')) -cne (Get-DeploymentSourceJournalReviewedHash 'Cli')) {
            throw 'journal-release-installed-helper-not-reviewed'
        }
        Write-SegmentedUpdateJson (Join-Path $releaseRoot 'source-journal-release-binding.json') @{
            Version=1;ReleaseId=$releaseId;Commit=$commit;DatabaseIdentity=$ExpectedSourceJournalDatabaseIdentity;
            ReviewedPayloads=@($ReviewedSourceJournalPayloads);ConfigurationBeforeSha256=$sourceJournalChange.BeforeHash;
            ConfigurationAfterSha256=$sourceJournalChange.AfterHash;OptionsSha256=$sourceJournalChange.OptionsSha256;
            SqlSha256=$(if($ApplyIncrementalSourceScanning){(Get-SourceJournalMigrationContract).UpSha256}else{''});
            Disable=[bool]$DisableIncrementalSourceScanning;AllowlistOnly=[bool]$SourceJournalAllowlistOnly
        }
    }
    if($RefreshSourceAccessHelper){
        $sourceJournalHelperCandidateRoot=Join-Path $releaseRoot 'candidate-source-helper'
        $security=[Security.AccessControl.RawSecurityDescriptor]::new('O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)')
        $descriptor=[byte[]]::new($security.BinaryLength);$security.GetBinaryForm($descriptor,0)
        $privateRoot=[FluxSourceAccessInstallFile]::CreatePrivateDirectory($sourceJournalHelperCandidateRoot,$descriptor)
        try {
            & dotnet publish (Join-Path $SourceRoot 'src/FluxKnowledge.Cli/FluxKnowledge.Cli.csproj') -c Release --no-restore --nologo -o $sourceJournalHelperCandidateRoot
            if($LASTEXITCODE -ne 0){throw 'source-access-helper-refresh-publish-failed'}
        } finally { $privateRoot.Dispose() }
        $refreshCandidates=@{Web=$candidateRoot;Cli=$sourceJournalHelperCandidateRoot;OutlookHost=$interactiveHostCandidateRoot}
        $refreshOriginal=@{}
        foreach($payload in Get-DeploymentSourceJournalPayloads){
            if((Get-HybridPayloadFingerprint $refreshCandidates[$payload.Role]) -cne (Get-DeploymentSourceJournalReviewedHash $payload.Role)){
                throw 'source-access-helper-refresh-candidate-unreviewed'
            }
            $refreshOriginal[$payload.Role]=Get-HybridPayloadFingerprint $payload.Root
        }
        if($refreshOriginal.Cli -ine $ExpectedSourceAccessHelperBeforeSha256){throw 'source-access-helper-refresh-predecessor-changed'}
        Assert-SourceAccessConfigurationChange $sourceJournalChange -Original
        $journal=(ConvertFrom-UniqueConfigurationJson $sourceJournalChange.Before).SourceJournal
        $sourceJournalHelperState=New-SourceJournalHelperUpdate -InstallRoot $SourceJournalHelperRoot -TaskName 'FluxKnowledge.SourceAccess' `
            -ReleaseId $releaseId -CandidatePath $sourceJournalHelperCandidateRoot `
            -ExpectedCandidateSha256 (Get-SourceJournalHelperPayloadManifest $sourceJournalHelperCandidateRoot).Sha256 `
            -TaskObservation $refreshHelperTask -PipeName $journal.PipeName -ApprovedVolumes $journal.ApprovedVolumes `
            -PreserveJournalPolicy -ExpectedJournalPolicySha256 $sourceJournalRelease.RepairMode.ExpectedJournalPolicySha256
        $sourceJournalNativePorts=New-SourceJournalHelperNativeTaskPorts -State $sourceJournalHelperState `
            -AssertApplicationStopped {Assert-DeploymentSourceJournalReleaseStopped} `
            -Probe {param($candidate) Test-DeploymentSourceJournalHelperNativeState $candidate}
        $refreshCompanion=Get-RepositoryRecoveryTaskObservation
        Write-SegmentedUpdateJson (Join-Path $releaseRoot 'source-access-helper-refresh-binding.json') @{
            Version=1;ReleaseId=$releaseId;Commit=$commit;DatabaseIdentity=$ExpectedSourceJournalDatabaseIdentity
            ConfigurationSha256=$sourceJournalChange.BeforeHash;PredecessorPayloads=$refreshOriginal
            CandidatePayloads=@($ReviewedSourceJournalPayloads);HelperCheckpointPath=$sourceJournalHelperState.CheckpointPath
            Companion=$refreshCompanion;HelperTask=$refreshHelperTask;RepairPolicySha256=$sourceJournalHelperState.RepairPolicySha256
            JournalPolicySha256=$sourceJournalHelperState.Policy.BeforeHash;RootReadPlanSha256=$sourceJournalHelperState.RootReadPlanSha256
        }
    }
    if (-not (Test-Path -LiteralPath $InteractiveHostRoot -PathType Container)) {
        throw "The installed interactive-host payload root is missing."
    }
    Assert-NotReparsePoint -Path $InteractiveHostRoot -Message "The installed interactive-host payload root cannot be a reparse point."
    Test-InteractiveHostPayload -Path $InteractiveHostRoot
    if ($ApplyResumableSourceDeletionCleanupMigration) {
        # Generate and verify before disabling the task or changing either live payload.
        $migrationPlan.Up=New-SourceDeletionCleanupMigrationScript -SourceRoot $SourceRoot -OutputPath (Join-Path $releaseRoot 'source-deletion-cleanup-up.sql')
        Assert-SourceDeletionCleanupCompanionDatabase -Expected $sourceDeletionCleanupDatabase
        if ($SourceDeletionAcceptanceMaintenanceReceipt) {
            $sourceDeletionMaintenance=Assert-SourceDeletionAcceptanceMaintenance -ReceiptPath $SourceDeletionAcceptanceMaintenanceReceipt `
                -ExpectedSha256 $ExpectedSourceDeletionAcceptanceMaintenanceReceiptSha256
        }
        $sourceDeletionCleanupState=New-SourceDeletionCleanupMigrationState -DatabaseState $sourceDeletionCleanupDatabase -ReceiptDirectory $releaseRoot `
            -Binding @{ ReleaseId=$releaseId; Commit=$commit; SqlSha256=$migrationPlan.Up.Sha256;
                WebPayloadSha256=(Get-HybridPayloadFingerprint $candidateRoot);
                CompanionPayloadSha256=(Get-HybridPayloadFingerprint $interactiveHostCandidateRoot);
                OriginalWebSha256=(Get-HybridPayloadFingerprint $CanonicalDeployRoot);
                OriginalCompanionSha256=(Get-HybridPayloadFingerprint $InteractiveHostRoot);
                ConfigurationSha256=(Get-FileHash -LiteralPath (Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json') -Algorithm SHA256).Hash;
                CompanionConfigurationSha256=(Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $InteractiveHostRoot) 'appsettings.Production.json') -Algorithm SHA256).Hash;
                Task=(Get-SourceDeletionCleanupOriginalTask -Maintenance $sourceDeletionMaintenance);
                MaintenanceReceipt=$SourceDeletionAcceptanceMaintenanceReceipt;
                MaintenanceReceiptSha256=$ExpectedSourceDeletionAcceptanceMaintenanceReceiptSha256 }
    }
    if($ApplyTypedSchemaMigration){
        $typedContract = Get-PassageWindowEligibilityMigrationContract -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration
        $migrationPurpose = $typedContract.ArtifactPrefix + '-migration'
        $sqlTarget=Join-Path $releaseRoot ($typedContract.ArtifactPrefix + '-up.sql')
        Copy-Item -LiteralPath $migrationPlan.Up.Path -Destination $sqlTarget -ErrorAction Stop
        if((Get-FileHash -LiteralPath $sqlTarget).Hash -cne (Get-PassageWindowEligibilityMigrationContract -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration).UpSha256){throw 'window-eligibility-release-sql-changed'}
        $migrationPlan.Up.Path=$sqlTarget
        $sourceJournalHelperCandidateRoot=Join-Path $releaseRoot 'candidate-source-helper'
        $security=[Security.AccessControl.RawSecurityDescriptor]::new('O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)')
        $descriptor=[byte[]]::new($security.BinaryLength);$security.GetBinaryForm($descriptor,0)
        $privateRoot=[FluxSourceAccessInstallFile]::CreatePrivateDirectory($sourceJournalHelperCandidateRoot,$descriptor)
        try {
            & dotnet publish (Join-Path $SourceRoot 'src/FluxKnowledge.Cli/FluxKnowledge.Cli.csproj') -c Release --no-restore --nologo -o $sourceJournalHelperCandidateRoot
            if($LASTEXITCODE -ne 0){throw 'window-eligibility-helper-publish-failed'}
        } finally {$privateRoot.Dispose()}
        if((Get-HybridPayloadFingerprint $sourceJournalHelperCandidateRoot) -cne (Get-DeploymentSourceJournalReviewedHash 'Cli')){throw 'window-eligibility-helper-candidate-not-reviewed'}
        $policy=ConvertFrom-UniqueConfigurationJson (Read-SourceJournalHelperFile (Join-Path $SourceJournalHelperRoot 'journal-policy.json') 65536)
        $sourceJournalHelperState=New-SourceJournalHelperUpdate -InstallRoot $SourceJournalHelperRoot -TaskName 'FluxKnowledge.SourceAccess' `
            -ReleaseId $releaseId -CandidatePath $sourceJournalHelperCandidateRoot `
            -ExpectedCandidateSha256 (Get-SourceJournalHelperPayloadManifest $sourceJournalHelperCandidateRoot).Sha256 `
            -TaskObservation (Get-SourceJournalHelperTaskObservation -InstallRoot $SourceJournalHelperRoot -TaskName 'FluxKnowledge.SourceAccess') `
            -PipeName $policy.PipeName -ApprovedVolumes $policy.ApprovedVolumes -PreserveJournalPolicy
        $taskBinding=Get-RepositoryRecoveryTaskObservation
        $originalPayloads=@();$candidatePayloads=@()
        foreach($payload in @(Get-DeploymentSourceJournalPayloads)){
            $originalPayloads+=@{Role=$payload.Role;Root=$payload.Root;Sha256=(Get-HybridPayloadFingerprint (Assert-SegmentedUpdatePath $payload.Root))}
            $candidatePath=if($payload.Role -ceq 'Web'){$candidateRoot}elseif($payload.Role -ceq 'OutlookHost'){$interactiveHostCandidateRoot}else{$sourceJournalHelperCandidateRoot}
            $candidateHash=Get-HybridPayloadFingerprint (Assert-SegmentedUpdatePath $candidatePath)
            if($candidateHash -cne (Get-DeploymentSourceJournalReviewedHash $payload.Role)){throw 'window-eligibility-reviewed-payload-changed'}
            $candidatePayloads+=@{Role=$payload.Role;Root=$payload.Root;Sha256=$candidateHash}
        }
        $freshDatabase=Get-PassageWindowEligibilityDatabaseState -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration -ConnectionString (Get-DeploymentSqlConnectionString)
        $null=Get-PassageWindowEligibilityUpdatePlan $freshDatabase $ExpectedSourceJournalDatabaseIdentity $migrationPlan.Up
        $windowEligibilityReleaseBinding=@{Version=1;Purpose=($migrationPurpose+'-release');ReleaseId=$releaseId;Commit=$commit;
            Identity=$ExpectedSourceJournalDatabaseIdentity;Target=(Get-PassageWindowEligibilityMigrationContract -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration).Target;SqlSha256=$migrationPlan.Up.Sha256;
            OriginalPayloads=$originalPayloads;CandidatePayloads=$candidatePayloads;
            HelperCheckpointPath=$sourceJournalHelperState.CheckpointPath;
            HelperTask=$sourceJournalHelperState.OriginalTask;
            HelperJournalPolicySha256=$sourceJournalHelperState.Policy.BeforeHash;
            HelperRepairPolicySha256=$sourceJournalHelperState.RepairPolicySha256;
            HelperRootReadPlanSha256=$sourceJournalHelperState.RootReadPlanSha256;
            ConfigurationSha256=(Get-FileHash -LiteralPath (Assert-SegmentedUpdatePath (Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json'))).Hash;
            CompanionConfigurationSha256=(Get-FileHash -LiteralPath (Assert-SegmentedUpdatePath (Join-Path (Split-Path -Parent $InteractiveHostRoot) 'appsettings.Production.json'))).Hash;
            TaskIdentityHash=$taskBinding.IdentityHash;LauncherSha256=$taskBinding.LauncherSha256;
            EnableCompanionAfterValidation=$(if($mediaPredecessor){$mediaPredecessor.EnableCompanionAfterValidation}else{[bool]$taskBinding.Enabled})}
        if ($mediaConfigurationChange) {
            if ($windowEligibilityReleaseBinding.ConfigurationSha256 -cne $mediaConfigurationChange.BeforeHash) { throw 'media-configuration-drift-before-binding' }
            $windowEligibilityReleaseBinding.MediaOptionsSha256=$mediaConfigurationChange.OptionsHash
            $windowEligibilityReleaseBinding.MediaConfigurationAfterSha256=$mediaConfigurationChange.AfterHash
            $windowEligibilityReleaseBinding.MediaConfigurationBackup=$mediaConfigurationChange.Path+'.'+$releaseId+'.previous'
        }
        $windowBindingPath=Join-Path $releaseRoot ($migrationPurpose+'-release-binding.json')
        if(Test-Path -LiteralPath $windowBindingPath){throw 'window-eligibility-release-binding-already-exists'}
        Write-SegmentedUpdateJson $windowBindingPath $windowEligibilityReleaseBinding
        $windowEligibilityMigrationState=New-PassageWindowEligibilityMigrationState -DatabaseState $freshDatabase `
            -ReceiptDirectory $releaseRoot -ReleaseId $releaseId -Commit $commit -SqlSha256 $migrationPlan.Up.Sha256 -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration
        Write-SegmentedUpdateJson (Join-Path $releaseRoot 'manifest.json') @{
            commit=$commit;application_root=$CanonicalDeployRoot;migrations=$true;clean_slate=$false;
            ($typedContract.ManifestField)=@{Target=$windowEligibilityMigrationState.Target;SqlSha256=$migrationPlan.Up.Sha256;
                ReleaseBindingSha256=(Get-FileHash -LiteralPath $windowBindingPath).Hash}}
        $sourceJournalNativePorts=New-SourceJournalHelperNativeTaskPorts -State $sourceJournalHelperState `
            -AssertApplicationStopped {Assert-PassageWindowEligibilityStopped $windowEligibilityMigrationState $windowEligibilityReleaseBinding} `
            -Probe {param($candidate) Test-DeploymentSourceJournalHelperNativeState $candidate}
        $sourceJournalNativePorts['AssertRollbackAllowed']={
            if((Get-PassageWindowEligibilityStateKind -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration (Get-PassageWindowEligibilityDatabaseState -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration -ConnectionString (Get-DeploymentSqlConnectionString)) $windowEligibilityMigrationState.Identity) -cne 'Old'){
                throw 'typed-schema-helper-predecessor-requires-exact-baseline'
            }
        }
    }
    if($EnsureSourceDeletionPendingQueueIndex){
        $sqlTarget=Join-Path $releaseRoot 'source-deletion-pending-queue-index.sql'
        Copy-Item -LiteralPath $pendingQueueSql.Path -Destination $sqlTarget -ErrorAction Stop
        if((Get-FileHash -LiteralPath $sqlTarget).Hash -cne (Get-SourceDeletionPendingQueueContract).UpSha256){throw 'pending-queue-index-release-sql-changed'}
        $pendingQueueSql.Path=$sqlTarget
        $taskBinding=Get-RepositoryRecoveryTaskObservation
        $originalPayloads=@();$candidatePayloads=@()
        foreach($payload in @(Get-DeploymentSourceJournalPayloads)){
            $originalPayloads+=@{Role=$payload.Role;Root=$payload.Root;Sha256=(Get-HybridPayloadFingerprint (Assert-SegmentedUpdatePath $payload.Root))}
            $candidatePath=if($payload.Role -ceq 'Web'){$candidateRoot}elseif($payload.Role -ceq 'OutlookHost'){$interactiveHostCandidateRoot}else{$payload.Root}
            $candidateHash=Get-HybridPayloadFingerprint (Assert-SegmentedUpdatePath $candidatePath)
            if($candidateHash -cne (Get-DeploymentSourceJournalReviewedHash $payload.Role)){throw 'pending-queue-index-reviewed-payload-changed'}
            $candidatePayloads+=@{Role=$payload.Role;Root=$payload.Root;Sha256=$candidateHash}
        }
        $freshDatabase=Get-SourceDeletionPendingQueueDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)
        $null=Get-SourceDeletionPendingQueueUpdatePlan $freshDatabase $ExpectedSourceJournalDatabaseIdentity $pendingQueueSql
        $pendingQueueIndexBinding=@{Version=1;Purpose='source-deletion-pending-queue-index-release';ReleaseId=$releaseId;Commit=$commit;
            Identity=$ExpectedSourceJournalDatabaseIdentity;Target=(Get-SourceDeletionPendingQueueContract).Target;SqlSha256=$pendingQueueSql.Sha256;
            OriginalPayloads=$originalPayloads;CandidatePayloads=$candidatePayloads;
            ConfigurationSha256=(Get-FileHash -LiteralPath (Assert-SegmentedUpdatePath (Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json'))).Hash;
            CompanionConfigurationSha256=(Get-FileHash -LiteralPath (Assert-SegmentedUpdatePath (Join-Path (Split-Path -Parent $InteractiveHostRoot) 'appsettings.Production.json'))).Hash;
            TaskIdentityHash=$taskBinding.IdentityHash;LauncherSha256=$taskBinding.LauncherSha256;
            EnableCompanionAfterValidation=[bool]$taskBinding.Enabled}
        $pendingBindingPath=Join-Path $releaseRoot 'source-deletion-pending-queue-index-release-binding.json'
        if(Test-Path -LiteralPath $pendingBindingPath){throw 'pending-queue-index-release-binding-already-exists'}
        Write-SegmentedUpdateJson $pendingBindingPath $pendingQueueIndexBinding
        $pendingQueueIndexState=New-SourceDeletionPendingQueueState -DatabaseState $freshDatabase `
            -ReceiptDirectory $releaseRoot -ReleaseId $releaseId -Commit $commit -SqlSha256 $pendingQueueSql.Sha256
        Write-SegmentedUpdateJson (Join-Path $releaseRoot 'manifest.json') @{
            commit=$commit;application_root=$CanonicalDeployRoot;migrations=$false;clean_slate=$false;
            source_deletion_pending_queue=@{Target=$pendingQueueIndexState.Target;SqlSha256=$pendingQueueSql.Sha256;
                ReleaseBindingSha256=(Get-FileHash -LiteralPath $pendingBindingPath).Hash}}
    }
    if($ApplyVectorPublicationMetadataMigration){
        $sqlTarget=Join-Path $releaseRoot 'vector-publication-metadata-up.sql'
        Copy-Item -LiteralPath $migrationPlan.Up.Path -Destination $sqlTarget -ErrorAction Stop
        if((Get-FileHash -LiteralPath $sqlTarget).Hash -cne (Get-VectorPublicationMetadataMigrationContract).UpSha256){throw 'vector-metadata-release-sql-changed'}
        $migrationPlan.Up.Path=$sqlTarget
        $taskBinding=Get-RepositoryRecoveryTaskObservation
        $originalPayloads=@();$candidatePayloads=@()
        foreach($payload in @(Get-DeploymentSourceJournalPayloads)){
            $originalPayloads+=@{Role=$payload.Role;Root=$payload.Root;Sha256=(Get-HybridPayloadFingerprint (Assert-SegmentedUpdatePath $payload.Root))}
            $candidatePath=if($payload.Role -ceq 'Web'){$candidateRoot}elseif($payload.Role -ceq 'OutlookHost'){$interactiveHostCandidateRoot}else{$payload.Root}
            $candidateHash=Get-HybridPayloadFingerprint (Assert-SegmentedUpdatePath $candidatePath)
            if($candidateHash -cne (Get-DeploymentSourceJournalReviewedHash $payload.Role)){throw 'vector-metadata-reviewed-candidate-payload-changed'}
            $candidatePayloads+=@{Role=$payload.Role;Root=$payload.Root;Sha256=$candidateHash}
        }
        if($stoppedRecoveryBinding){
            $priorRelease=Join-Path $IncrementalRecoveryRoot $stoppedRecoveryBinding.PriorReleaseId
            $priorBinding=Read-SegmentedUpdateJson (Join-Path $priorRelease 'vector-publication-metadata-release-binding.json') $stoppedRecoveryBinding.MigrationReleaseBindingSha256
            foreach($candidate in $candidatePayloads){
                $prior=@($priorBinding.CandidatePayloads|Where-Object Role -CEQ $candidate.Role)
                if($prior.Count -ne 1 -or $prior[0].Root -cne $candidate.Root -or $prior[0].Sha256 -cne $candidate.Sha256){throw 'vector-metadata-resume-target-payload-changed'}
            }
        }
        $freshDatabase=Get-VectorPublicationMetadataDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)
        $initialKind=Get-VectorPublicationMetadataStateKind $freshDatabase $ExpectedSourceJournalDatabaseIdentity
        $vectorMetadataReleaseBinding=@{Version=1;Purpose='vector-publication-metadata-release';ReleaseId=$releaseId;Commit=$commit;InitialKind=$initialKind;
            Identity=$ExpectedSourceJournalDatabaseIdentity;Target=(Get-VectorPublicationMetadataMigrationContract).Target;SqlSha256=$migrationPlan.Up.Sha256;
            OriginalPayloads=$originalPayloads;CandidatePayloads=$candidatePayloads;
            ConfigurationSha256=(Get-FileHash -LiteralPath (Assert-SegmentedUpdatePath (Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json'))).Hash;
            CompanionConfigurationSha256=(Get-FileHash -LiteralPath (Assert-SegmentedUpdatePath (Join-Path (Split-Path -Parent $InteractiveHostRoot) 'appsettings.Production.json'))).Hash;
            TaskIdentityHash=$taskBinding.IdentityHash;LauncherSha256=$taskBinding.LauncherSha256;
            EnableCompanionAfterValidation=$(if($stoppedRecoveryBinding){$stoppedRecoveryBinding.EnableCompanionAfterValidation}else{[bool]$taskBinding.Enabled})}
        $vectorBindingPath=Join-Path $releaseRoot 'vector-publication-metadata-release-binding.json'
        if(Test-Path -LiteralPath $vectorBindingPath){throw 'vector-metadata-release-binding-already-exists'}
        Write-SegmentedUpdateJson $vectorBindingPath $vectorMetadataReleaseBinding
        $vectorBindingSha256=(Get-FileHash -LiteralPath $vectorBindingPath).Hash
        $vectorMetadataMigrationState=New-VectorPublicationMetadataMigrationState -DatabaseState $freshDatabase `
            -ReceiptDirectory $releaseRoot -ReleaseId $releaseId -Commit $commit -SqlSha256 $migrationPlan.Up.Sha256 `
            -ResumeIntentSha256 $(if($stoppedRecoveryBinding){$stoppedRecoveryBinding.MigrationIntentSha256}else{''}) `
            -ResumeReleaseBindingSha256 $(if($stoppedRecoveryBinding){$stoppedRecoveryBinding.MigrationReleaseBindingSha256}else{''})
        # This receipt must exist even if stop/hold succeeds but intent creation
        # is interrupted. No payload has changed at this point.
        Write-SegmentedUpdateJson (Join-Path $releaseRoot 'manifest.json') @{
            commit=$commit;staged_at_utc=[DateTime]::UtcNow.ToString('O');reviewed_legacy_index_payloads=@($ReviewedLegacyIndexPayloads);
            application_root=$CanonicalDeployRoot;migrations=$true;clean_slate=$false;
            vector_publication_metadata=@{Target=$vectorMetadataMigrationState.Target;SqlSha256=$vectorMetadataMigrationState.SqlSha256;ReleaseBindingSha256=$vectorBindingSha256}}
    }
    if ($RecoverStoppedPool) {
        # Recovery never starts the failed predecessor just to admit deployment.
        # Deny work and capture exact rollback bytes before either payload changes.
        Assert-StoppedPoolRecoveryBaseline
        $recoveryOriginalPayloadHash = Get-HybridPayloadFingerprint -Path $CanonicalDeployRoot
        $recoveryOriginalInteractiveHostHash = Get-HybridPayloadFingerprint -Path $InteractiveHostRoot
        if ($OfflineCodeMaintenanceReceipt) {
            $offlineCodeState=New-OfflineCodeMaintenanceState -StatePath (Join-Path (Split-Path -Parent $OfflineCodeMaintenanceReceipt) ('offline-code-update-'+$releaseId+'.json')) -ReleaseId $releaseId `
                -CandidateWebSha256 (Get-HybridPayloadFingerprint $candidateRoot) -CandidateCompanionSha256 (Get-HybridPayloadFingerprint $interactiveHostCandidateRoot)
            Move-OfflineCodeMaintenanceHold -StatePath $offlineCodeState.StatePath -State $offlineCodeState
        }
        Stop-HybridIisAfterGpuDrain
        if ($stoppedRecoveryBinding) {
            Move-IncrementalStoppedRecoveryHold -Binding $stoppedRecoveryBinding -ReleaseId $releaseId `
                -StatePath (Join-Path $releaseRoot 'stopped-release-hold-transfer.json')
        }
        [void](New-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $releaseId)
        $deploymentValidation.HoldCreated = $true
        $deploymentValidation.Baseline = Get-RetainedPipelineStateBaseline
        if($EnableDashboardSnapshots) {
            $snapshotReceipt=Read-SegmentedUpdateJson $OfflineCodeMaintenanceReceipt $ExpectedOfflineCodeMaintenanceReceiptSha256
            Invoke-DashboardSnapshotActivation -State $offlineCodeState -Binding $snapshotReceipt.DashboardSnapshot `
                -ReadState { Get-DashboardSnapshotDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString) } `
                -Enable { Enable-DashboardSnapshotDatabaseOption -ConnectionString (Get-DeploymentSqlConnectionString) -Binding $snapshotReceipt.DashboardSnapshot } `
                -WriteState { Write-SegmentedUpdateJson $offlineCodeState.StatePath $offlineCodeState }
            Assert-OfflineCodeMaintenance -RequireStopped -OriginalPayloads
        }
        [ordered]@{ observed_at_utc=[DateTime]::UtcNow.ToString('O'); pool='Stopped';
            application_hash=$recoveryOriginalPayloadHash; interactive_host_hash=$recoveryOriginalInteractiveHostHash;
            offline_code_state=if($offlineCodeState){$offlineCodeState.StatePath}else{$null};
            offline_code_receipt_sha256=if($offlineCodeState){$offlineCodeState.ReceiptSha256}else{$null} } |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $releaseRoot 'stopped-pool-recovery-baseline.json') -Encoding utf8
    }
    if($ApplyTypedSchemaMigration){
        if($mediaPredecessor){
            $null=Invoke-DeploymentPassageWindowPreDdlAbort -PriorReleaseId $mediaPredecessor.ReleaseId `
                -ExpectedBindingSha256 $ExpectedUnattemptedPassageWindowBindingSha256 -MediaTranscription -VerifyOnly
            $forwardIntent=Join-Path (Join-Path $IncrementalRecoveryRoot $mediaPredecessor.ReleaseId) 'media-transcription-hold-forward-intent.json'
            Write-PassageWindowEligibilityRecord $forwardIntent @{
                PriorReleaseId=$mediaPredecessor.ReleaseId;PriorBindingSha256=$ExpectedUnattemptedPassageWindowBindingSha256;
                ReleaseId=$releaseId;ReleaseBindingSha256=(Get-FileHash -LiteralPath $windowBindingPath).Hash;RecordedUtc=[DateTimeOffset]::UtcNow}
            Write-IncrementalStoppedRecoveryHoldTransfer -Binding @{PriorReleaseId=$mediaPredecessor.ReleaseId;
                ReceiptSha256=$ExpectedUnattemptedPassageWindowBindingSha256} -ReleaseId $releaseId `
                -StatePath (Join-Path $releaseRoot 'stopped-release-hold-transfer.json')
        }
        $windowEligibilityPreparationStarted=$true
        Invoke-PassageWindowEligibilityPreparation $windowEligibilityMigrationState $windowEligibilityReleaseBinding $migrationPlan.Up.Path
    }
    if($EnsureSourceDeletionPendingQueueIndex){
        $pendingQueuePreparationStarted=$true
        Invoke-SourceDeletionPendingQueuePreparation $pendingQueueIndexState $pendingQueueIndexBinding $pendingQueueSql.Path
    }
    if($ApplyVectorPublicationMetadataMigration){
        $vectorMetadataPreparationStarted=$true
        Invoke-VectorPublicationMetadataPreparation $vectorMetadataMigrationState $vectorMetadataReleaseBinding $migrationPlan.Up.Path
    }
    if($RefreshSourceAccessHelper){
        Write-SegmentedUpdateJson (Join-Path $releaseRoot 'manifest.json') @{
            commit=$commit;application_root=$CanonicalDeployRoot;migrations=$false;clean_slate=$false
            source_access_helper_refresh=@{ReleaseId=$releaseId;BindingSha256=(Get-FileHash -LiteralPath (Join-Path $releaseRoot 'source-access-helper-refresh-binding.json')).Hash}
        }
        Write-SegmentedUpdateJson (Join-Path $releaseRoot 'source-access-helper-refresh-intent.json') @{
            ReleaseId=$releaseId;BindingSha256=(Get-FileHash -LiteralPath (Join-Path $releaseRoot 'source-access-helper-refresh-binding.json')).Hash
            State='PreparingOwnedHold'
        }
        $refreshTask=Get-RepositoryRecoveryTaskObservation
        if($refreshTask.IdentityHash -cne $refreshCompanion.IdentityHash -or $refreshTask.LauncherSha256 -cne $refreshCompanion.LauncherSha256 -or
           $refreshTask.Enabled -cne $refreshCompanion.Enabled){throw 'source-access-helper-refresh-companion-changed'}
        if(Test-Path -LiteralPath $ValidationHoldPath){throw 'source-access-refresh-refuses-existing-hold'}
        $interactiveHostTaskWasEnabled=$refreshCompanion.Enabled
        $refreshPreparationStarted=$true
        Stop-HybridIisAfterGpuDrain -OnStopRequested {
            [void](New-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $releaseId)
            $deploymentValidation.HoldCreated=$true
        }
        Assert-HybridDeploymentHoldOwner -Path $ValidationHoldPath -ReleaseId $releaseId
        if($refreshTask.Enabled){Disable-ScheduledTask -TaskName $InteractiveHostTaskName -ErrorAction Stop|Out-Null}
        Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
        Assert-DeploymentSourceJournalReleaseStopped
        $deploymentValidation.Baseline=Get-RetainedPipelineStateBaseline
    }
    $interactiveHostTask = Get-ScheduledTask -TaskName $InteractiveHostTaskName -ErrorAction Stop
    $interactiveHostTaskWasEnabled = if($RefreshSourceAccessHelper){$refreshCompanion.Enabled}elseif($ApplyTypedSchemaMigration){$windowEligibilityReleaseBinding.EnableCompanionAfterValidation} elseif($EnsureSourceDeletionPendingQueueIndex){$pendingQueueIndexBinding.EnableCompanionAfterValidation} elseif($ApplyVectorPublicationMetadataMigration){$vectorMetadataReleaseBinding.EnableCompanionAfterValidation} elseif ($stoppedRecoveryBinding) { $stoppedRecoveryBinding.EnableCompanionAfterValidation } elseif ($null -ne $sourceDeletionMaintenance) { [bool]$sourceDeletionMaintenance.Original.Task.Enabled } else { [bool]$interactiveHostTask.Settings.Enabled }
    if ($interactiveHostTask.Settings.Enabled) {
        Disable-ScheduledTask -TaskName $InteractiveHostTaskName -ErrorAction Stop | Out-Null
    }
    Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
    Copy-InteractiveHostPayload -Source $InteractiveHostRoot -Destination $interactiveHostPreviousRoot
    if ($null -ne $sourceDeletionMaintenance) {
        [void](Assert-SourceDeletionAcceptanceMaintenance -ReceiptPath $SourceDeletionAcceptanceMaintenanceReceipt `
            -ExpectedSha256 $ExpectedSourceDeletionAcceptanceMaintenanceReceiptSha256)
    }
    $interactiveHostMutationStarted = $true
    $interactiveHostRollbackVerified = $false
    Copy-InteractiveHostPayload -Source $interactiveHostCandidateRoot -Destination $InteractiveHostRoot
    if ($ApplyMigrations) {
        $migrationPlan.Up = New-SourceDeletionMigrationScript -SourceRoot $SourceRoot -Direction up -OutputPath (Join-Path $releaseRoot "source-deletion-up.sql")
        $migrationPlan.Down = New-SourceDeletionMigrationScript -SourceRoot $SourceRoot -Direction down -OutputPath (Join-Path $releaseRoot "source-deletion-down.sql")
    }
    if ($ApplyCorpusChunkFullTextMigration) {
        $migrationPlan.Up = New-CorpusFullTextMigrationScript -SourceRoot $SourceRoot -Direction up -OutputPath (Join-Path $releaseRoot 'corpus-fulltext-up.sql')
        $migrationPlan.Down = New-CorpusFullTextMigrationScript -SourceRoot $SourceRoot -Direction down -OutputPath (Join-Path $releaseRoot 'corpus-fulltext-down.sql')
    }
    if ($ApplyCodeDisclosureProofMigration) {
        $migrationPlan.Up = New-CodeDisclosureMigrationScript -SourceRoot $SourceRoot -OutputPath (Join-Path $releaseRoot 'code-disclosure-up.sql')
    }

    $manifest = [ordered]@{
        commit = $commit
        staged_at_utc = [DateTime]::UtcNow.ToString("O")
        reviewed_legacy_index_payloads = @($ReviewedLegacyIndexPayloads)
        application_root = $CanonicalDeployRoot
        migrations = [bool]$applyAnyMigration
        clean_slate = $false
        vector_publication_metadata = if($ApplyVectorPublicationMetadataMigration){
            @{Target=$vectorMetadataMigrationState.Target;SqlSha256=$vectorMetadataMigrationState.SqlSha256;ReleaseBindingSha256=$vectorBindingSha256}
        }else{$null}
    } | ConvertTo-Json
    if(!$RefreshSourceAccessHelper -and !($stoppedRecoveryBinding -and $stoppedRecoveryBinding.SourceAccessHelperRefreshReference) -and
        !$ApplyVectorPublicationMetadataMigration -and !$EnsureSourceDeletionPendingQueueIndex -and !$ApplyTypedSchemaMigration){[IO.File]::WriteAllText((Join-Path $releaseRoot "manifest.json"), $manifest, [Text.UTF8Encoding]::new($false))}

    $swap = Invoke-IncrementalApplicationPayloadSwap `
        -ApplicationRoot $CanonicalDeployRoot `
        -CandidateRoot $candidateRoot `
        -PreviousRoot $previousRoot `
        -FailedRoot $failedRoot `
        -AssertRollbackAllowed {
            if($ApplyTypedSchemaMigration){throw 'window-eligibility-forward-recovery-required-retain-hold'}
            if($EnsureSourceDeletionPendingQueueIndex){throw 'pending-queue-index-forward-recovery-required-retain-hold'}
            if($ApplyVectorPublicationMetadataMigration){throw 'vector-metadata-forward-recovery-required-retain-hold'}
            Assert-DeploymentSourceJournalPredecessorRestorationAllowed
        } `
        -RestartPreviousApplication:(-not ($ApplyTypedSchemaMigration -or $EnsureSourceDeletionPendingQueueIndex -or $ApplyVectorPublicationMetadataMigration -or $RecoverStoppedPool -or $ApplyResumableSourceDeletionCleanupMigration)) `
        -ActivateCandidate {
            Invoke-CandidatePayloadActivation -CandidateRoot $candidateRoot -ApplicationRoot $CanonicalDeployRoot
            if ($sourceJournalMode) {
                $journalPorts=@{
                    AssertStopped={Assert-DeploymentSourceJournalReleaseStopped}
                    AssertPayloadSet={param($helperInstalled) Assert-DeploymentSourceJournalReleasePayloadSet $helperInstalled}
                    UpdateHelper={Invoke-SourceJournalHelperUpdate -State $sourceJournalHelperState -Ports $sourceJournalNativePorts}
                    ApplyConfiguration={Set-SourceAccessConfigurationChange -Change $sourceJournalChange}
                    ReadDatabaseState={Get-SourceJournalDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)}
                    RunMigration={Invoke-SourceJournalDeploymentSql -SqlBytes $sourceJournalSqlBytes `
                        -ConnectionString (Get-DeploymentSqlConnectionString) -ExpectedDatabaseIdentity $ExpectedSourceJournalDatabaseIdentity}
                    RetireVerification={Invoke-DeploymentSourceJournalVerificationRetirement}
                }
                Invoke-SourceJournalReleaseActivation -MigrationState $sourceJournalMigrationState `
                    -ExpectedDatabaseIdentity $ExpectedSourceJournalDatabaseIdentity -Ports $journalPorts -Disable:$DisableIncrementalSourceScanning
            }
            if ($mediaConfigurationChange) {
                Assert-PassageWindowEligibilityStopped $windowEligibilityMigrationState $windowEligibilityReleaseBinding
                Assert-DeploymentSourceJournalReleasePayloadSet $true
                Set-MediaTranscriptionConfigurationChange $mediaConfigurationChange $windowEligibilityReleaseBinding.MediaConfigurationBackup
            }
            if($RefreshSourceAccessHelper){
                Assert-DeploymentSourceJournalReleaseStopped
                Invoke-SourceJournalHelperUpdate -State $sourceJournalHelperState -Ports $sourceJournalNativePorts
                Assert-DeploymentSourceJournalReleasePayloadSet $true
            }
            if ($sourceAccessChange) { Set-SourceAccessConfigurationChange -Change $sourceAccessChange }
            if ($dashboardSnapshotChange) { Set-DashboardSnapshotConfigurationChange $dashboardSnapshotChange }
            if ($EnableUnattendedDiscovery) {
                $hostingChange.Attempted = $true
                $hostingChange.RollbackVerified = $false
                Set-IncrementalIisHostingSettings -Expected $hostingChange.Original -Desired $hostingChange.Desired
            }
        } `
        -StopApplication {
            if ($ApplyResumableSourceDeletionCleanupMigration -and $sourceDeletionCleanupState.ForwardRecoveryRequired) {
                throw 'Source deletion hold release was attempted; outcome requires reconciliation. Predecessor rollback is forbidden.'
            }
            if ($ApplyResumableSourceDeletionCleanupMigration -and $SourceDeletionAcceptanceMaintenanceReceipt -and !$sourceDeletionCleanupState.Attempted) {
                Assert-StoppedPoolRecoveryBaseline
                if ((Test-Path -LiteralPath $ValidationHoldPath) -or
                    (Get-SourceDeletionAcceptanceIisHash) -cne $sourceDeletionMaintenance.Original.IisSha256) {
                    throw 'Maintenance pool/binding or absent-hold fence changed before migration; reconciliation required.'
                }
                Assert-SourceDeletionAcceptanceCpuOwnerFree
            }
            $deploymentValidation.ApplicationStopFailed=$false
            try {
                if($RefreshSourceAccessHelper -and (Get-WebAppPoolState -Name $SiteName).Value -ceq 'Stopped'){
                    Assert-DeploymentSourceJournalReleaseStopped
                } elseif ($sourceJournalMode) {$sourceJournalRelease.StopProof=Stop-HybridIisAfterGpuDrain -PassThru}
                else {Stop-HybridIisAfterGpuDrain}
            } catch {$deploymentValidation.ApplicationStopFailed=$true;throw}
            [void](New-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $releaseId)
            if (-not $deploymentValidation.HoldCreated) {
                $deploymentValidation.HoldCreated = $true
            }
            if ($null -eq $deploymentValidation.Baseline) {
                $deploymentValidation.Baseline = Get-RetainedPipelineStateBaseline
            }
            if($ApplyTypedSchemaMigration){
                Invoke-PassageWindowEligibilityStoppedAttempt $windowEligibilityMigrationState $windowEligibilityReleaseBinding $migrationPlan.Up.Path
            }
            if($EnsureSourceDeletionPendingQueueIndex){
                Invoke-SourceDeletionPendingQueueStoppedAttempt $pendingQueueIndexState $pendingQueueIndexBinding $pendingQueueSql.Path
            }
            if($ApplyVectorPublicationMetadataMigration){
                Invoke-VectorPublicationMetadataStoppedAttempt $vectorMetadataMigrationState $vectorMetadataReleaseBinding $migrationPlan.Up.Path
            }
            if ($ApplyResumableSourceDeletionCleanupMigration -and !$sourceDeletionCleanupState.Attempted) {
                Assert-SourceDeletionCleanupReleaseBinding -State $sourceDeletionCleanupState
                Invoke-SourceDeletionCleanupMigrationAttempt -State $sourceDeletionCleanupState `
                    -ReadState { Get-SourceDeletionCleanupDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString) } `
                    -RunUp {
                        if ((Get-FileHash -LiteralPath $migrationPlan.Up.Path -Algorithm SHA256).Hash -cne $sourceDeletionCleanupState.Binding.SqlSha256) { throw 'Source deletion migration SQL changed after preparation.' }
                        Invoke-GeneratedSqlScript -Path $migrationPlan.Up.Path
                    }
            }
            if ($ApplyMigrations -and -not $deploymentValidation.MigrationsApplied) {
                Assert-SourceDeletionMigrationBaseline -AppliedMigrationIds (Get-AppliedMigrationIds)
                $deploymentValidation.RollbackVerified = $false
                Invoke-GeneratedSqlScript -Path $migrationPlan.Up.Path
                $postMigrationHistory = Get-AppliedMigrationIds
                if ($postMigrationHistory[-1] -cne $SourceDeletionMigrationTarget) {
                    throw "The reviewed source-deletion migration was not recorded as the active schema target."
                }
                $deploymentValidation.MigrationsApplied = $true
            }
            if ($ApplyCorpusChunkFullTextMigration) {
                Invoke-CorpusFullTextMigrationAttempt -State $corpusMigrationState `
                    -ReadState { Get-CorpusFullTextDatabaseState } `
                    -RunUp { Invoke-GeneratedSqlScript -Path $migrationPlan.Up.Path }
            }
            if ($ApplyCodeDisclosureProofMigration) {
                Invoke-CodeDisclosureMigrationAttempt -State $codeDisclosureMigrationState `
                    -ReadState { Get-CodeDisclosureDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString) } `
                    -RunUp { Invoke-GeneratedSqlScript -Path $migrationPlan.Up.Path }
            }
        } `
        -StartApplication {
            if($ApplyTypedSchemaMigration){Assert-PassageWindowEligibilityActivation}
            if($EnsureSourceDeletionPendingQueueIndex){
                if(!$pendingQueueIndexState.Applied -or
                    (Confirm-SourceDeletionPendingQueueOutcome -State $pendingQueueIndexState `
                        -ReadState {Get-SourceDeletionPendingQueueDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)}) -cne 'New'){
                    throw 'pending-queue-index-start-requires-exact-successor'
                }
                Assert-DeploymentSourceJournalReleasePayloadSet $true
            }
            if($ApplyVectorPublicationMetadataMigration){
                if(!$vectorMetadataMigrationState.Applied -or
                    (Confirm-VectorPublicationMetadataMigrationOutcome -State $vectorMetadataMigrationState `
                        -ReadState {Get-VectorPublicationMetadataDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)}) -cne 'New'){
                    throw 'vector-metadata-start-requires-complete-successor'
                }
                Assert-DeploymentSourceJournalReleasePayloadSet $true
            }
            if ($OfflineCodeMaintenanceReceipt) { Start-OfflineCodeMaintenanceIntent -StatePath $offlineCodeState.StatePath -State $offlineCodeState }
            if ($ApplyResumableSourceDeletionCleanupMigration) {
                Assert-SourceDeletionCleanupReleaseBinding -State $sourceDeletionCleanupState
                Assert-SourceDeletionCleanupActivation -State $sourceDeletionCleanupState `
                    -ReadState { Get-SourceDeletionCleanupDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString) }
                if ((Get-HybridPayloadFingerprint $CanonicalDeployRoot) -cne $sourceDeletionCleanupState.Binding.WebPayloadSha256 -or
                    (Get-HybridPayloadFingerprint $InteractiveHostRoot) -cne $sourceDeletionCleanupState.Binding.CompanionPayloadSha256) { throw 'Source deletion candidate payload differs from its durable binding.' }
            }
            if($RefreshSourceAccessHelper){
                if(!$sourceJournalHelperState.Completed){throw 'source-access-helper-refresh-helper-not-confirmed'}
                Assert-DeploymentSourceJournalReleasePayloadSet $true
                Assert-SourceJournalHelperBindings $sourceJournalHelperState $sourceJournalNativePorts
                Assert-HybridDeploymentHoldOwner -Path $ValidationHoldPath -ReleaseId $releaseId
            }
            if($stoppedRecoveryBinding -and $stoppedRecoveryBinding.SourceAccessHelperRefresh){
                Assert-SourceAccessHelperRefreshRecoveryInstalled $stoppedRecoveryBinding.SourceAccessHelperRefresh
            }
            $startAttemptUtc = [DateTime]::UtcNow
            Start-IndexCompatibleWebAppPool -Name $SiteName -RequiredHoldReleaseId $(if ($ApplyTypedSchemaMigration -or $RefreshSourceAccessHelper -or
                ($stoppedRecoveryBinding -and $stoppedRecoveryBinding.SourceAccessHelperRefresh)) { $releaseId })
            Wait-IisAppPoolState -Name $SiteName -ExpectedState "Started" -TimeoutSeconds $ReadinessTimeoutSeconds
            if ($hostingChange.Attempted -and !$hostingChange.RollbackVerified) {
                $hostingChange.PreloadReceipt = Wait-IncrementalIisPreloadStartup -AfterUtc $startAttemptUtc `
                    -TimeoutSeconds $ReadinessTimeoutSeconds
                $hostingChange.PreloadReceipt | ConvertTo-Json |
                    Set-Content -LiteralPath (Join-Path $releaseRoot 'iis-preload-startup.json') -Encoding utf8
            }
        } `
        -ValidateApplication {
            if ($sourceJournalMode) {Assert-SourceAccessConfigurationChange -Change $sourceJournalChange}
            if ($sourceAccessChange) { Assert-SourceAccessConfigurationChange -Change $sourceAccessChange }
            if ($dashboardSnapshotChange) { Assert-DashboardSnapshotConfigurationChange $dashboardSnapshotChange }
            if ($EnableUnattendedDiscovery -and
                !(Test-IisHostingSettingsMatch (Get-IncrementalIisHostingSettings) $hostingChange.Desired)) {
                throw 'The activated unattended discovery hosting settings changed.'
            }
            if ($DeferReadinessForScopedRemediation) {
                [void](Invoke-ScopedReadinessRemediationProbes -Origin $loopbackOrigin.Origin -TimeoutSeconds $ReadinessTimeoutSeconds)
            }
            else {
                Invoke-RequiredLoopbackProbes -Origin $loopbackOrigin.Origin -TimeoutSeconds $ReadinessTimeoutSeconds -ReadinessBudgetSeconds $StoppedRecoveryReadinessBudgetSeconds
            }
            Assert-RetainedPipelineStateUnchanged `
                -Baseline $deploymentValidation.Baseline `
                -Current (Get-RetainedPipelineStateBaseline)
            if ($ApplyIncrementalSourceScanning -or $RefreshSourceAccessHelper) {Confirm-DeploymentSourceJournalHelperTransport}
            if($stoppedRecoveryBinding -and $stoppedRecoveryBinding.SourceAccessHelperRefresh){
                Confirm-SourceAccessHelperRefreshRecoveryTransport $stoppedRecoveryBinding.SourceAccessHelperRefresh
            }
            if ($sourceJournalMode -and !$sourceJournalRelease.RetirementConfirmed) {throw 'journal-release-policy-transition-unconfirmed'}
            if ($ApplyResumableSourceDeletionCleanupMigration) {
                Assert-SourceDeletionCleanupReleaseBinding -State $sourceDeletionCleanupState
                Assert-SourceDeletionCleanupActivation -State $sourceDeletionCleanupState `
                    -ReadState { Get-SourceDeletionCleanupDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString) }
                Invoke-SourceDeletionCleanupHoldRelease -State $sourceDeletionCleanupState `
                    -ReleaseHold { Remove-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $releaseId }
            }
        } `
        -ValidateRollbackApplication {
            if ($sourceAccessChange) { Assert-SourceAccessConfigurationChange -Change $sourceAccessChange -Original }
            if ($dashboardSnapshotChange) { Assert-DashboardSnapshotConfigurationChange $dashboardSnapshotChange -Original }
            if ($hostingChange.Attempted -and
                !(Test-IisHostingSettingsMatch (Get-IncrementalIisHostingSettings) $hostingChange.Original)) {
                throw 'The prior IIS hosting settings were not restored; hold retained.'
            }
            if ($ApplyResumableSourceDeletionCleanupMigration) {
                Assert-StoppedPoolRecoveryBaseline
                if ((Get-HybridPayloadFingerprint $CanonicalDeployRoot) -cne $sourceDeletionCleanupState.Binding.OriginalWebSha256) {
                    throw 'Source deletion migration did not restore the exact prior application bytes; hold retained.'
                }
            }
            elseif ($RecoverStoppedPool) {
                Assert-StoppedPoolRecoveryBaseline
                if ((Get-HybridPayloadFingerprint -Path $CanonicalDeployRoot) -cne $recoveryOriginalPayloadHash) {
                    throw 'Stopped-pool recovery did not restore the exact prior application bytes.'
                }
            }
            elseif ($ApplyCodeDisclosureProofMigration) {
                Confirm-CodeDisclosureMigrationRecovery -State $codeDisclosureMigrationState `
                    -ReadState { Get-CodeDisclosureDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString) } `
                    -ValidatePriorApplication {
                        Invoke-RequiredLoopbackProbes -Origin $loopbackOrigin.Origin -TimeoutSeconds $ReadinessTimeoutSeconds
                        Assert-RetainedPipelineStateUnchanged -Baseline $deploymentValidation.Baseline -Current (Get-RetainedPipelineStateBaseline)
                    }
            }
            elseif ($ApplyCorpusChunkFullTextMigration) {
                Confirm-CorpusFullTextMigrationRollback -State $corpusMigrationState -ValidatePriorApplication {
                    Invoke-RequiredLoopbackProbes -Origin $loopbackOrigin.Origin -TimeoutSeconds $ReadinessTimeoutSeconds
                    Assert-RetainedPipelineStateUnchanged -Baseline $deploymentValidation.Baseline -Current (Get-RetainedPipelineStateBaseline)
                }
            }
            elseif ($DeferReadinessForScopedRemediation) {
                [void](Invoke-ScopedReadinessRemediationProbes -Origin $loopbackOrigin.Origin -TimeoutSeconds $ReadinessTimeoutSeconds)
            }
            else {
                Invoke-RequiredLoopbackProbes -Origin $loopbackOrigin.Origin -TimeoutSeconds $ReadinessTimeoutSeconds
            }
            Assert-RetainedPipelineStateUnchanged `
                -Baseline $deploymentValidation.Baseline `
                -Current (Get-RetainedPipelineStateBaseline)
            $deploymentValidation.PayloadRollbackVerified = $true
        } `
        -PrepareRollbackApplication {
            if($ApplyTypedSchemaMigration){throw 'window-eligibility-forward-recovery-required-retain-hold'}
            if($EnsureSourceDeletionPendingQueueIndex){throw 'pending-queue-index-forward-recovery-required-retain-hold'}
            Assert-DeploymentSourceJournalPredecessorRestorationAllowed
            if ($sourceAccessChange -and $sourceAccessChange.Attempted) { Restore-SourceAccessConfigurationChange -Change $sourceAccessChange }
            if ($dashboardSnapshotChange -and $dashboardSnapshotChange.Attempted) { Restore-DashboardSnapshotConfigurationChange $dashboardSnapshotChange }
            if ($hostingChange.Attempted) {
                Restore-IncrementalIisHostingSettings -Original $hostingChange.Original -Desired $hostingChange.Desired
                $hostingChange.RollbackVerified = $true
            }
            if ($ApplyCodeDisclosureProofMigration) {
                Confirm-CodeDisclosureSchemaRecovery -State $codeDisclosureMigrationState `
                    -ReadState { Get-CodeDisclosureDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString) }
            }
            if ($ApplyCorpusChunkFullTextMigration) {
                Undo-CorpusFullTextMigrationAttempt -State $corpusMigrationState `
                    -ReadState { Get-CorpusFullTextDatabaseState } `
                    -RunDown { Invoke-GeneratedSqlScript -Path $migrationPlan.Down.Path }
            }
            if ($ApplyMigrations -and $deploymentValidation.MigrationsApplied) {
                Assert-SourceDeletionMigrationRollbackSafe
                Invoke-GeneratedSqlScript -Path $migrationPlan.Down.Path
                Assert-SourceDeletionMigrationBaseline -AppliedMigrationIds (Get-AppliedMigrationIds)
                $deploymentValidation.MigrationsApplied = $false
                $deploymentValidation.RollbackVerified = $true
            }
        }

    if (!$ApplyResumableSourceDeletionCleanupMigration) {
        if ($OfflineCodeMaintenanceReceipt) {
            Assert-OfflineCodeMaintenance -CandidatePayloads
            $offlineCodeState.ReleaseIntentUtc=[DateTime]::UtcNow.ToString('O')
            Write-SegmentedUpdateJson $offlineCodeState.StatePath $offlineCodeState
        }
        if (($ApplyIncrementalSourceScanning -or $RefreshSourceAccessHelper) -and !$sourceJournalRelease.TransportConfirmed) {throw 'journal-release-held-transport-unconfirmed'}
        if($RefreshSourceAccessHelper){
            Assert-DeploymentSourceJournalReleasePayloadSet $true
            $currentDatabase=Get-SourceJournalDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)
            Assert-SourceJournalSchema $currentDatabase
            if($currentDatabase.Identity -cne $ExpectedSourceJournalDatabaseIdentity -or
               ($currentDatabase.History -join '|') -cne ($refreshDatabase.History -join '|') -or
               $currentDatabase.SchemaSha256 -cne $refreshDatabase.SchemaSha256){throw 'source-access-helper-refresh-database-drift'}
            Assert-SourceAccessConfigurationChange $sourceJournalChange -Original
            Assert-SourceJournalHelperBindings $sourceJournalHelperState $sourceJournalNativePorts
        }
        if($ApplyTypedSchemaMigration){Assert-PassageWindowEligibilityActivation}
        # From this attempt onwards workers may have observed the hold disappear.
        $holdReleaseAttempted = $true
        $issuedHelperRecovery=$stoppedRecoveryBinding -and $stoppedRecoveryBinding.SourceAccessHelperRefresh
        if($issuedHelperRecovery){
            if(!(Test-Path -LiteralPath (Join-Path $releaseRoot 'source-access-helper-refresh-recovery-transport.json'))){throw 'helper-refresh-recovery-transport-required'}
            Assert-SourceAccessHelperRefreshRecoveryInstalled $stoppedRecoveryBinding.SourceAccessHelperRefresh
        }
        $releasedTypedHold=Remove-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $releaseId -RequireOwned:($ApplyTypedSchemaMigration -or $RefreshSourceAccessHelper -or $issuedHelperRecovery)
    }
    $deploymentValidation.HoldCreated = $false
    # Commit boundary: workers may now write. No automatic schema or mixed-payload rollback after this point.
    $holdReleased = $true
    if ($DeferReadinessForScopedRemediation) {
        $postHoldReadiness = Invoke-ScopedReadinessRemediationProbes -Origin $loopbackOrigin.Origin -TimeoutSeconds $ReadinessTimeoutSeconds -AfterHoldRelease
    }
    else {
        Invoke-RequiredLoopbackProbes -Origin $loopbackOrigin.Origin -TimeoutSeconds $ReadinessTimeoutSeconds -ReadinessBudgetSeconds $StoppedRecoveryReadinessBudgetSeconds
    }
    if ($interactiveHostTaskWasEnabled) {
        $companionRelease=@{}
        if ($ApplyTypedSchemaMigration -or $RefreshSourceAccessHelper -or $issuedHelperRecovery) { $companionRelease=@{ReleasedHold=$releasedTypedHold;ExpectedReleaseId=$releaseId} }
        Enable-IndexCompatibleOutlookTask -TaskName $InteractiveHostTaskName @companionRelease -ErrorAction Stop | Out-Null
    }

    $recoveryReferenceAudit=Complete-DeploymentRecoveryReferenceWrite -Lease $recoveryWriter `
        -ConnectionString (Get-DeploymentSqlConnectionString) -WebRoot $candidateRoot `
        -IndexRoot (Join-Path $CanonicalLiveRoot 'Data/Index')
    $claudeAdapter = @{status='not-routine'}
    if ($routineRelease) {
        try {
            $claudeAdapter = & (Join-Path $PSScriptRoot 'update-claude-adapter.ps1') -SourceRoot $SourceRoot -Commit $commit
        }
        catch {
            # The service has already been released. An adapter update must not trigger IIS recovery.
            $claudeAdapter = @{status='failed';exception=$_.Exception.GetType().FullName}
        }
    }
    [ordered]@{
        ok = $true
        mode = "applied"
        commit = $commit
        claude_adapter = $claudeAdapter
        release_root = $releaseRoot
        rollback_payload = $swap.PreviousPayload
        recovery_reference_audit = $recoveryReferenceAudit
        unattended_discovery_hosting = if ($EnableUnattendedDiscovery) { Get-IncrementalIisHostingSettings } else { $null }
        source_access_configuration_sha256 = if ($sourceAccessChange) { $sourceAccessChange.AfterHash } else { $null }
        dashboard_configuration_sha256 = if ($dashboardSnapshotChange) { $dashboardSnapshotChange.AfterHash } else { $null }
        source_journal_configuration_sha256 = if ($sourceJournalMode) { $sourceJournalChange.AfterHash } else { $null }
        source_journal_transport_confirmed = [bool]$sourceJournalRelease.TransportConfirmed
        source_journal_retirement_confirmed = [bool]$sourceJournalRelease.RetirementConfirmed
        unattended_discovery_startup = $hostingChange.PreloadReceipt
        migrations = [bool]$applyAnyMigration
        migration = if ($ApplyIncrementalSourceScanning) {
            @{target=(Get-SourceJournalMigrationContract).Migrations[-1];script_sha256=(Get-SourceJournalMigrationContract).UpSha256}
        } elseif ($applyAnyMigration) { [ordered]@{ target = $migrationPlan.Up.To; script_sha256 = $migrationPlan.Up.Sha256 } } else { $null }
        clean_slate = $false
        deployment_validation_hold = if ($DeferReadinessForScopedRemediation) {
            "released-after-unchanged-state-validation; readiness remediation pending"
        }
        else {
            "released-after-unchanged-state-validation"
        }
        interactive_host = [ordered]@{
            root = $InteractiveHostRoot
            task = $InteractiveHostTaskName
            activation = "next ordinary scheduled run; not triggered by deployment"
            rollback_payload = $interactiveHostPreviousRoot
        }
        readiness_remediation = if ($DeferReadinessForScopedRemediation) {
            $postHoldReadiness
        }
        else {
            $null
        }
    } | ConvertTo-Json -Depth 3
}
catch {
    $deploymentFailure = $_
    if($RefreshSourceAccessHelper -and $refreshPreparationStarted -and !$interactiveHostMutationStarted){
        try {Restore-SourceAccessHelperRefreshBeforeSwap}
        catch {throw ('source-access-refresh-predecessor-recovery-unconfirmed: '+$deploymentFailure.Exception.Message+'; '+$_.Exception.Message)}
        throw $deploymentFailure
    }
    if ($holdReleaseAttempted -or $holdReleased -or ($ApplyResumableSourceDeletionCleanupMigration -and $null -ne $sourceDeletionCleanupState -and $sourceDeletionCleanupState.ForwardRecoveryRequired)) {
        throw "Deployment hold release was attempted; outcome requires reconciliation after a failure. Current matching payloads and schema are retained; do not replay migration or predecessor rollback. Inspect recovery release $releaseRoot. Failure: $($_.Exception.Message)"
    }
    if ($OfflineCodeMaintenanceReceipt -and $offlineCodeState -and $offlineCodeState.StartIntentUtc) {
        throw "Offline code maintenance start was attempted; retain matching payloads, predecessor and hold for a fresh reviewed stop and forward recovery. Recovery=$releaseRoot. Failure: $($_.Exception.Message)"
    }
    if ($mediaPredecessor -and !$windowEligibilityPreparationStarted) {
        throw "Media deployment stopped before migration preparation. The validation hold is retained. Inspect the predecessor and successor transfer records before another attempt. Predecessor=$($mediaPredecessor.ReleaseId) Recovery=$releaseRoot. Failure: $($_.Exception.Message)"
    }
    if($ApplyTypedSchemaMigration -and $null -ne $windowEligibilityMigrationState -and
        ($windowEligibilityPreparationStarted -or $windowEligibilityMigrationState.Attempted -or $interactiveHostMutationStarted -or $deploymentValidation.HoldCreated)){
        [void](New-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $releaseId)
        $deploymentValidation.HoldCreated=$true
        try {
            Disable-ScheduledTask -TaskName $InteractiveHostTaskName -ErrorAction Stop|Out-Null
            Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
            Stop-HybridIisAfterGpuDrain
            if ($mediaConfigurationChange -and $mediaConfigurationChange.Attempted) {
                Assert-HybridDeploymentHoldOwner -Path $ValidationHoldPath -ReleaseId $releaseId
                Restore-MediaTranscriptionConfigurationChange $mediaConfigurationChange $windowEligibilityReleaseBinding.MediaConfigurationBackup
            }
            if($sourceJournalHelperState.Attempted -and !$sourceJournalHelperState.Completed -and !$sourceJournalHelperState.RollbackVerified){
                &$sourceJournalNativePorts.DisableTask
                &$sourceJournalNativePorts.StopTask
                &$sourceJournalNativePorts.AssertExited
            }
        } catch {throw "Window eligibility migration recovery requires a proved stop; preserve payloads and hold. Recovery=$releaseRoot. Original: $($deploymentFailure.Exception.Message) Stop: $($_.Exception.Message)"}
        try {
            $null=Confirm-PassageWindowEligibilityMigrationOutcome -State $windowEligibilityMigrationState `
                -ReadState {Get-PassageWindowEligibilityDatabaseState -Outlook:$ApplyOutlookWatchedSourceMigration -CodexWorkspace:$ApplyCodexWorkspaceNotesMigration -MediaTranscription:$ApplyMediaTranscriptionGpuMigration -GpuResidency:$ApplyGpuModelResidencyMigration -AncestorReconciliation:$ApplyAncestorReconciliationMigration -OutlookRecursiveCapture:$ApplyOutlookRecursiveCaptureMigration -ConnectionString (Get-DeploymentSqlConnectionString)}
        } catch {$windowEligibilityMigrationState.SettledState='Unknown'}
        Write-SegmentedUpdateJson (Join-Path $releaseRoot ($migrationPurpose+'-failure-reconciliation.json')) @{
            ReleaseId=$releaseId;Identity=$windowEligibilityMigrationState.Identity;Attempted=$windowEligibilityMigrationState.Attempted;
            SettledState=$windowEligibilityMigrationState.SettledState;Error=$deploymentFailure.Exception.Message;
            ScriptStackTrace=$deploymentFailure.ScriptStackTrace;ErrorTarget=[string]$deploymentFailure.TargetObject;
            HoldRetained=$true;PredecessorStarted=$false}
        throw "Window eligibility migration deployment failed; state=$($windowEligibilityMigrationState.SettledState), hosts stopped and hold retained; no Down or automatic replay. Review forward recovery using exact receipts. Recovery=$releaseRoot. Original: $($deploymentFailure.Exception.Message)"
    }
    if($EnsureSourceDeletionPendingQueueIndex -and $null -ne $pendingQueueIndexState -and
        ($pendingQueuePreparationStarted -or $pendingQueueIndexState.Attempted -or $interactiveHostMutationStarted -or $deploymentValidation.HoldCreated)){
        [void](New-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $releaseId)
        $deploymentValidation.HoldCreated=$true
        try {
            Disable-ScheduledTask -TaskName $InteractiveHostTaskName -ErrorAction Stop|Out-Null
            Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
            Stop-HybridIisAfterGpuDrain
        } catch {throw "Pending queue index recovery requires a proved stop; preserve payloads and hold. Recovery=$releaseRoot. Original: $($deploymentFailure.Exception.Message) Stop: $($_.Exception.Message)"}
        try {
            $null=Confirm-SourceDeletionPendingQueueOutcome -State $pendingQueueIndexState `
                -ReadState {Get-SourceDeletionPendingQueueDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)}
        } catch {$pendingQueueIndexState.SettledState='Unknown'}
        Write-SegmentedUpdateJson (Join-Path $releaseRoot 'source-deletion-pending-queue-index-failure-reconciliation.json') @{
            ReleaseId=$releaseId;Identity=$pendingQueueIndexState.Identity;Attempted=$pendingQueueIndexState.Attempted;
            SettledState=$pendingQueueIndexState.SettledState;Error=$deploymentFailure.Exception.Message;HoldRetained=$true;PredecessorStarted=$false}
        throw "Pending queue index deployment failed; state=$($pendingQueueIndexState.SettledState), hosts stopped and hold retained; no Down or automatic replay. Review forward recovery using exact receipts. Recovery=$releaseRoot. Original: $($deploymentFailure.Exception.Message)"
    }
    if($ApplyVectorPublicationMetadataMigration -and $null -ne $vectorMetadataMigrationState -and
        ($vectorMetadataPreparationStarted -or $vectorMetadataMigrationState.Attempted -or $interactiveHostMutationStarted -or $deploymentValidation.HoldCreated)){
        # Additive schema is retained. Do not send this release through legacy
        # Down or predecessor-restore handlers, even when SQL rolled back fully.
        [void](New-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $releaseId)
        $deploymentValidation.HoldCreated=$true
        try {
            Disable-ScheduledTask -TaskName $InteractiveHostTaskName -ErrorAction Stop|Out-Null
            Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
            Stop-HybridIisAfterGpuDrain
        } catch {
            throw "Vector metadata recovery requires a proved stop; preserve payloads and hold. Recovery=$releaseRoot. Original: $($deploymentFailure.Exception.Message) Stop: $($_.Exception.Message)"
        }
        try {
            $null=Confirm-VectorPublicationMetadataMigrationOutcome -State $vectorMetadataMigrationState `
                -ReadState {Get-VectorPublicationMetadataDatabaseState -ConnectionString (Get-DeploymentSqlConnectionString)}
        } catch {$vectorMetadataMigrationState.SettledState='Unknown'}
        Write-SegmentedUpdateJson (Join-Path $releaseRoot 'vector-publication-metadata-failure-reconciliation.json') @{
            ReleaseId=$releaseId;Identity=$vectorMetadataMigrationState.Identity;Target=$vectorMetadataMigrationState.Target;
            Attempted=$vectorMetadataMigrationState.Attempted;SettledState=$vectorMetadataMigrationState.SettledState;
            Error=$deploymentFailure.Exception.Message;HoldRetained=$true;PredecessorStarted=$false}
        throw "Vector metadata deployment failed; state=$($vectorMetadataMigrationState.SettledState), hosts stopped and hold retained; no Down or automatic replay. Use the exact typed stopped-recovery binding after review. Recovery=$releaseRoot. Original: $($deploymentFailure.Exception.Message)"
    }
    if ($interactiveHostMutationStarted) {
        try { Assert-DeploymentSourceJournalPredecessorRestorationAllowed }
        catch {
            # An unavailable boundary is also unsafe after payload mutation. Keep
            # all current bytes and the durable hold; never guess at a Down path.
            $journalRecoveryFailure = $_
            $deploymentValidation.JournalRecoveryRequired = $true
            [void](New-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $releaseId)
            $deploymentValidation.HoldCreated = $true
            try {
                Disable-ScheduledTask -TaskName $InteractiveHostTaskName -ErrorAction Stop | Out-Null
                Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
                Stop-JournalFailureApplication -DeploymentValidation $deploymentValidation
            }
            catch {
                throw "Journal recovery requires a proved stop; current payloads and hold retained. Recovery=$releaseRoot. Original failure: $($deploymentFailure.Exception.Message) Stop failure: $($_.Exception.Message)"
            }
            throw "Journal recovery required; Web and companion stopped, current payloads and hold retained without predecessor restoration. Recovery=$releaseRoot. Original failure: $($deploymentFailure.Exception.Message) Boundary: $($journalRecoveryFailure.Exception.Message)"
        }
        try {
            if ($ApplyResumableSourceDeletionCleanupMigration) {
                Disable-ScheduledTask -TaskName $InteractiveHostTaskName -ErrorAction Stop | Out-Null
                Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
                if ((Get-HybridPayloadFingerprint $CanonicalDeployRoot) -cne $sourceDeletionCleanupState.Binding.OriginalWebSha256) {
                    throw 'Source deletion predecessor web restoration is unverified; companion bytes and recovery evidence retained, task disabled, hold retained. Inspect pool and payload state before separately reviewed recovery.'
                }
            }
            if ($null -eq $interactiveHostPreviousRoot -or
                -not (Test-Path -LiteralPath $interactiveHostPreviousRoot -PathType Container)) {
                throw "Deployment failed after the interactive-host payload was mutated, and no rollback payload is available. The scheduled task remains disabled."
            }
            if ($RecoverStoppedPool) { Assert-StoppedPoolRecoveryBaseline }
            Test-InteractiveHostPayload -Path $interactiveHostPreviousRoot
            Restore-InteractiveHostPayload -PreviousRoot $interactiveHostPreviousRoot -LiveRoot $InteractiveHostRoot
            Test-InteractiveHostPayload -Path $InteractiveHostRoot
            if ($ApplyResumableSourceDeletionCleanupMigration -and
                (Get-HybridPayloadFingerprint $InteractiveHostRoot) -cne $sourceDeletionCleanupState.Binding.OriginalCompanionSha256) {
                throw 'Source deletion migration did not restore the exact prior interactive-host bytes; task disabled and hold retained.'
            }
            if ($RecoverStoppedPool -and
                (Get-HybridPayloadFingerprint -Path $InteractiveHostRoot) -cne $recoveryOriginalInteractiveHostHash) {
                throw 'Stopped-pool recovery did not restore the exact prior interactive-host bytes.'
            }
        }
        catch {
            if ($RecoverStoppedPool) {
                throw "Stopped-pool recovery failed; application rollback verified=$($deploymentValidation.PayloadRollbackVerified); companion restored=False; hold retained; recovery=$releaseRoot. Original failure: $($deploymentFailure.Exception.Message) Companion restoration failure: $($_.Exception.Message)"
            }
            throw
        }
        $interactiveHostRollbackVerified = $true
        if ($RecoverStoppedPool) {
            throw "Stopped-pool recovery failed; application rollback verified=$($deploymentValidation.PayloadRollbackVerified); companion restored=True; hold retained; recovery=$releaseRoot. Original failure: $($deploymentFailure.Exception.Message)"
        }
        throw "Deployment failed after the interactive-host payload was mutated. The prior payload was restored and the scheduled task remains disabled for operator review. Original failure: $($deploymentFailure.Exception.Message)"
    }
    if ($interactiveHostTaskWasEnabled -and -not $interactiveHostMutationStarted -and -not $ApplyResumableSourceDeletionCleanupMigration) {
        Enable-IndexCompatibleOutlookTask -TaskName $InteractiveHostTaskName -ErrorAction SilentlyContinue | Out-Null
    }
    throw
}
finally {
    try {
    if ($leaseAcquired -and -not $holdReleaseAttempted -and $null -ne $deploymentValidation -and
        (-not $deploymentValidation.ContainsKey('JournalRecoveryRequired') -or -not $deploymentValidation.JournalRecoveryRequired) -and
        (Test-IncrementalRollbackHoldRelease -Validation $deploymentValidation `
            -ApplyMigrations ([bool]$ApplyMigrations) `
            -ApplyCorpusChunkFullTextMigration ([bool]$ApplyCorpusChunkFullTextMigration) `
            -CorpusRollbackVerified $(if ($ApplyCorpusChunkFullTextMigration) { [bool]$corpusMigrationState.RollbackVerified } else { $true }) `
            -ApplyCodeDisclosureProofMigration ([bool]$ApplyCodeDisclosureProofMigration) `
            -CodeDisclosureRecoveryVerified $(if ($ApplyCodeDisclosureProofMigration) { [bool]$codeDisclosureMigrationState.RollbackVerified } else { $true }) `
            -ApplyResumableSourceDeletionCleanupMigration ([bool]$ApplyResumableSourceDeletionCleanupMigration) `
            -InteractiveHostMutationStarted $interactiveHostMutationStarted `
            -InteractiveHostRollbackVerified $interactiveHostRollbackVerified `
            -RecoverStoppedPool ([bool]($RecoverStoppedPool -or $mediaPredecessor)) `
            -HostingRollbackVerified ([bool]$hostingChange.RollbackVerified -and (!$sourceAccessChange -or $sourceAccessChange.RollbackVerified) -and
                (!$dashboardSnapshotChange -or $dashboardSnapshotChange.RollbackVerified)))) {
        Remove-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $releaseId
    }
    } finally {
        try { Close-SourceJournalHelperNativeTaskPorts $sourceJournalNativePorts }
        finally {
            try { Close-SourceJournalHelperUpdate $sourceJournalHelperState }
            finally {
                try { if ($null -ne $recoveryWriter) { Close-RecoveryReferenceWrite -Lease $recoveryWriter } }
                finally {
                    if ($leaseAcquired) { $mutex.ReleaseMutex() }
                    $mutex.Dispose()
                }
            }
        }
    }
}
