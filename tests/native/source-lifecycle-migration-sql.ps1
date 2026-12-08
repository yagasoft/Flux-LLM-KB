[CmdletBinding()]
param([Parameter(Mandatory)][string]$SourceRoot)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Import-Module (Join-Path $SourceRoot 'scripts/deploy/incremental-source-journal-migration.psm1') -Force
$migrationModule = Join-Path $SourceRoot 'scripts/deploy/incremental-source-journal-migration.psm1'

function Get-DisposableConnection([string]$EnvironmentVariable) {
    $raw = [Environment]::GetEnvironmentVariable($EnvironmentVariable)
    $raw = $raw -replace '(?i)(^|;)\s*Trust Server Certificate\s*=', '$1TrustServerCertificate=' -replace '(?i)(^|;)\s*Connect Retry Count\s*=', '$1ConnectRetryCount='
    $builder = [Data.SqlClient.SqlConnectionStringBuilder]::new($raw)
    if ($builder.InitialCatalog -cnotmatch '^FluxKnowledge_Phase1Tests_[0-9a-f]{32}$') {
        throw 'Lifecycle migration tests require the generated disposable catalogue.'
    }
    $builder['Pooling'] = $false
    $builder.ConnectionString
}
$testConnection = Get-DisposableConnection 'FLUXKNOWLEDGE_JOURNAL_DISPOSABLE_SQL'

function Assert-Equal($Actual, $Expected) {
    if ($Actual -cne $Expected) { throw "Expected '$Expected', observed '$Actual'." }
}

function Assert-Refusal([scriptblock]$Action, [string]$Reason) {
    try { & $Action }
    catch {
        if ($_.Exception.Message -like "*$Reason*") { return }
        throw
    }
    throw "Expected refusal '$Reason'."
}

function Invoke-TestSql([string]$Sql) {
    $connection = [Data.SqlClient.SqlConnection]::new($testConnection)
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        try { $command.CommandText = $Sql; $null = $command.ExecuteNonQuery() }
        finally { $command.Dispose() }
    }
    finally { $connection.Dispose() }
}

# Use the previously deployed 86 script to establish its reviewed physical
# default representation. Independently compare this release's DDL against EF.
Import-Module (Join-Path $SourceRoot 'scripts/deploy/incremental-passage-window-eligibility-migration.psm1') -Force
$predecessor = Get-SourceJournalDatabaseState -ConnectionString $testConnection
$previousSql = Join-Path $SourceRoot 'scripts/deploy/outlook-recursive-capture-up.sql'
Invoke-PassageWindowEligibilityMigrationSql -OutlookRecursiveCapture -SqlPath $previousSql -ConnectionString $testConnection -ExpectedDatabaseIdentity $predecessor.Identity
$before = Get-SourceJournalDatabaseState -ConnectionString $testConnection
$reference = Get-SourceJournalDatabaseState (Get-DisposableConnection 'FLUXKNOWLEDGE_LIFECYCLE_EF_REFERENCE_SQL')
$identity = $before.Identity
Assert-Equal $reference.History[-1] '20261202004300_AddCheckpointExecutionLineage'
Assert-Equal (Get-SourceLifecycleMigrationStateKind $before $identity) 'Old'
Assert-SourceJournalSchema $before
Assert-Refusal { Get-SourceLifecycleMigrationStateKind $before 'another-incarnation' } 'source-lifecycle-database-incarnation-changed'

$sql = Read-SourceLifecycleMigrationSql
$tampered = [byte[]]$sql.Clone()
$tampered[0] = $tampered[0] -bxor 1
Assert-Refusal { Invoke-SourceLifecycleMigrationSql $tampered $testConnection $identity } 'source-lifecycle-sql-bytes-changed'
Assert-Refusal { Invoke-SourceLifecycleMigrationSql $sql $testConnection 'another-incarnation' } 'source-lifecycle-database-incarnation-changed'

Invoke-TestSql 'CREATE INDEX IX_SourceRevisions_SuppressedPhysical ON dbo.SourceRevisions (Id);'
Assert-Refusal { Assert-SourceJournalSchema (Get-SourceJournalDatabaseState $testConnection) } 'source-lifecycle-predecessor-shape-invalid'
Assert-Refusal { Invoke-SourceLifecycleMigrationSql $sql $testConnection $identity } 'source-lifecycle-predecessor-shape-invalid'
Invoke-TestSql 'DROP INDEX IX_SourceRevisions_SuppressedPhysical ON dbo.SourceRevisions;'

Invoke-TestSql @'
CREATE TRIGGER dbo.TestRefuseLifecycleCandidateHistory ON dbo.__EFMigrationsHistory AFTER INSERT AS
BEGIN
    IF EXISTS (SELECT 1 FROM inserted WHERE MigrationId = N'20261202004300_AddCheckpointExecutionLineage')
        THROW 51037, 'Fixture refusal during the last history insert.', 1;
END;
'@
Assert-Refusal { Invoke-SourceLifecycleMigrationSql $sql $testConnection $identity } 'Fixture refusal during the last history insert'
Assert-Equal (Get-SourceLifecycleMigrationStateKind (Get-SourceJournalDatabaseState $testConnection) $identity) 'Old'
Invoke-TestSql 'DROP TRIGGER dbo.TestRefuseLifecycleCandidateHistory;'

$gate = [Threading.Barrier]::new(2)
try {
    $results = 1..2 | ForEach-Object -ThrottleLimit 2 -Parallel {
        Import-Module $using:migrationModule -Force
        $barrier = $using:gate
        if (!$barrier.SignalAndWait([TimeSpan]::FromSeconds(15))) { throw 'The competing migration did not reach the test barrier.' }
        try {
            Invoke-SourceLifecycleMigrationSql $using:sql $using:testConnection $using:identity
            'Applied'
        } catch { $_.Exception.Message }
    }
    Assert-Equal (($results | Sort-Object) -join '|') 'Applied|source-lifecycle-exact-predecessor-required'
} finally { $gate.Dispose() }
$after = Get-SourceJournalDatabaseState -ConnectionString $testConnection
Assert-Equal (Get-SourceLifecycleMigrationStateKind $after $identity) 'New'
Assert-Equal $after.SchemaSha256 $reference.SchemaSha256
Assert-Equal $after.SourceLifecycleSchemaSha256 $reference.SourceLifecycleSchemaSha256
Assert-Equal $after.History.Count 89
Assert-Equal ($after.History[86..88] -join '|') '20261201234054_ScheduleSourceNamespaceGapReconciliation|20261202002042_IndexSuppressedPhysicalSourceCandidates|20261202004300_AddCheckpointExecutionLineage'
Assert-SourceJournalSchema $after
Assert-Refusal { Invoke-SourceLifecycleMigrationSql $sql $testConnection $identity } 'source-lifecycle-exact-predecessor-required'

$area = Join-Path 'I:\Codex Workspaces\Staging\FluxKnowledge' ('SourceLifecycleMigration-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $area
try {
    $payloads = @('Web', 'Cli', 'OutlookHost' | ForEach-Object {
        $root = Join-Path $area $_
        $null = New-Item -ItemType Directory -Path $root
        $entry = Join-Path $root ('FluxKnowledge.' + $_ + '.dll')
        [IO.File]::WriteAllText($entry, "disposable $_")
        @{ Role = $_; Root = $root; Sha256 = (Get-FileHash -LiteralPath $entry).Hash }
    })
    $hold = Join-Path $area 'release-intent.json'
    [IO.File]::WriteAllText($hold, '{}')
    Assert-Refusal {
        New-SourceJournalMigrationState $after $area 'legacy-release' (Get-SourceJournalMigrationContract).UpSha256
    } 'journal-schema-legacy-migration-successor-unsupported'
    $writes = @{ Count = 0 }
    $admit = @{
        ReadState = { Get-SourceJournalDatabaseState $testConnection }
        ExpectedDatabaseIdentity = $identity
        ReviewedPayloads = $payloads
        CurrentPayloads = $payloads
        ReadPayloadFingerprint = {
            param($root)
            (Get-FileHash -LiteralPath (Join-Path $root ('FluxKnowledge.' + [IO.Path]::GetFileName($root) + '.dll'))).Hash
        }
        Action = { $writes.Count++ }
        RequireFeatureSchema = $true
    }
    Invoke-SourceJournalApplicationAdmission @admit
    Invoke-SourceJournalApplicationAdmission @admit -IntentPath $hold
    Assert-Equal $writes.Count 2

    Invoke-TestSql 'ALTER INDEX IX_SourceRevisions_SuppressedPhysical ON dbo.SourceRevisions DISABLE;'
    Assert-Refusal { Invoke-SourceJournalApplicationAdmission @admit } 'source-lifecycle-successor-shape-invalid'
    Assert-Refusal { Invoke-SourceJournalApplicationAdmission @admit -IntentPath $hold } 'source-lifecycle-successor-shape-invalid'
    Assert-Equal $writes.Count 2

    Invoke-TestSql @'
ALTER INDEX IX_SourceRevisions_SuppressedPhysical ON dbo.SourceRevisions REBUILD;
ALTER TABLE dbo.PipelineRecords NOCHECK CONSTRAINT CK_PipelineRecords_CheckpointSuperseded;
'@
    Assert-Refusal { Assert-SourceJournalSchema (Get-SourceJournalDatabaseState $testConnection) } 'source-lifecycle-successor-shape-invalid'
    Invoke-TestSql @'
ALTER TABLE dbo.PipelineRecords WITH CHECK CHECK CONSTRAINT CK_PipelineRecords_CheckpointSuperseded;
DELETE FROM dbo.__EFMigrationsHistory WHERE MigrationId = N'20261202004300_AddCheckpointExecutionLineage';
'@
    Assert-Refusal { Invoke-SourceJournalApplicationAdmission @admit -IntentPath $hold } 'source-lifecycle-migration-history-invalid'
    Assert-Equal $writes.Count 2
}
finally {
    $resolved = [IO.Path]::GetFullPath($area)
    if (!$resolved.StartsWith('I:\Codex Workspaces\Staging\FluxKnowledge\SourceLifecycleMigration-', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Unsafe lifecycle migration fixture cleanup.'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
