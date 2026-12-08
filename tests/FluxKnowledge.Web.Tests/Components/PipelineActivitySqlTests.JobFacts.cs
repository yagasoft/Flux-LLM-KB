using System.Data;
using System.Data.Common;
using System.Text.Json;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Application.Workers;
using FluxKnowledge.Domain.Jobs;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using FluxKnowledge.Integration.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace FluxKnowledge.Web.Tests.Components;

public sealed partial class PipelineActivitySqlTests
{
    [NativeSqlServerFact]
    public async Task Snapshot_job_facts_preserve_complete_rows_and_cannot_mix_a_later_committed_job_change()
    {
        await EnableOwnedSnapshotAsync();
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedGpuReadLockAsync(now);
        var queued = await SeedActivityJobAsync(seed.Root, now, PublicJobState.WorkerQueued, null);
        await SeedActivityJobAsync(seed.Root, now, PublicJobState.Failed, null, suppressed: true);
        await SeedActivityJobAsync(seed.Root, now, PublicJobState.Completed, null);
        await using var context = new TestDbContextFactory(_fixture.ConnectionString).CreateDbContext();
        var ingress = new SourceIdentityEntity { Id = Guid.NewGuid(), SourceKind = "synthetic ingress", StableKey = Guid.NewGuid().ToString("N"), CreatedAtUtc = now };
        var ingressRecord = new PipelineRecordEntity { Id = Guid.NewGuid(), SourceIdentityId = ingress.Id, Revision = 1,
            ContentHash = new string('a', 64), CurrentStage = (int)PipelineStage.Extract, RegisteredAtUtc = now };
        ingressRecord.RootLineageRecordId = ingressRecord.Id;
        context.SourceIdentities.Add(ingress); context.PipelineRecords.Add(ingressRecord);
        context.Jobs.Add(new() { Id = Guid.NewGuid(), PipelineRecordId = ingressRecord.Id, SourceRevision = 1,
            Stage = (int)PipelineStage.Extract, Operation = PipelineOperations.ExtractUtf8, PublicState = (int)PublicJobState.WorkerQueued, DueAtUtc = now });
        await context.SaveChangesAsync();
        var jobId = await context.Jobs.Where(j => j.PipelineRecordId == queued).Select(j => j.Id).SingleAsync();
        await context.Jobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(s => s.SetProperty(j => j.Reason, new string('r', 512)));
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Snapshot);
        await using var scope = await SqlSelectedBranchReadScope.CreateAsync(context, [], default);
        var admission = new DeploymentHoldAdmission(false, null);
        var evidence = await SqlGpuActivityReadEvidence.ReadAsync(context, default);
        var original = await SqlPipelineActivityQuery.Jobs(context, now, admission, scope, evidence).OrderBy(j => j.Id).ToArrayAsync();
        var originalClassifications = await SqlPipelineActivityQuery.JobClassifications(context, now, admission, scope, evidence).ToArrayAsync();
        var localIngress = Assert.Single(original, j => j.PipelineRecordId == ingressRecord.Id);
        Assert.Null(localIngress.SourceRootId); Assert.Null(localIngress.LogicalSourceRevisionId);
        Assert.Equal("Local ingress (synthetic ingress)", localIngress.FullPath);
        await scope.MaterializeGpuFactsAsync(now, evidence, default);
        await scope.MaterializeJobFactsAsync(now, admission, evidence, default);
        await using (var writer = new TestDbContextFactory(_fixture.ConnectionString).CreateDbContext())
            await writer.Jobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(s => s
                .SetProperty(j => j.PublicState, (int)PublicJobState.Failed).SetProperty(j => j.Reason, "committed-after-facts"));
        var captured = await SqlPipelineActivityQuery.Jobs(context, now, admission, scope, evidence).OrderBy(j => j.Id).ToArrayAsync();
        Assert.Equal(JsonSerializer.Serialize(original), JsonSerializer.Serialize(captured));
        var capturedClassifications = await SqlPipelineActivityQuery.JobClassifications(context, now, admission, scope, evidence).ToArrayAsync();
        Assert.Equal(originalClassifications.Select(row => JsonSerializer.Serialize(row)).Order(StringComparer.Ordinal),
            capturedClassifications.Select(row => JsonSerializer.Serialize(row)).Order(StringComparer.Ordinal));
        Assert.Equal(new string('r', 512), Assert.Single(captured, j => j.Id == jobId).Reason);
        Assert.Throws<InvalidOperationException>(() => SqlPipelineActivityQuery.Jobs(context, now.AddTicks(1), admission, scope, evidence));
        Assert.Throws<InvalidOperationException>(() => SqlPipelineActivityQuery.Jobs(context, now, new(true, null), scope, evidence));
        Assert.Throws<InvalidOperationException>(() => SqlPipelineActivityQuery.Jobs(context, now, admission, scope, new("[]", 0)));
        Assert.Throws<InvalidOperationException>(() => SqlPipelineActivityQuery.JobClassifications(context, now.AddTicks(1), admission, scope, evidence));
        Assert.Throws<InvalidOperationException>(() => SqlPipelineActivityQuery.JobClassifications(context, now, new(true, null), scope, evidence));
        Assert.Throws<InvalidOperationException>(() => SqlPipelineActivityQuery.JobClassifications(context, now, admission, scope, new("[]", 0)));
        await scope.CompleteAsync(default);
        Assert.Equal(0, await JobFactsTableExistsAsync(context));
        await transaction.RollbackAsync();
        Assert.Throws<InvalidOperationException>(() => SqlPipelineActivityQuery.Jobs(context, now, admission, scope, evidence));
        Assert.Throws<InvalidOperationException>(() => SqlPipelineActivityQuery.JobClassifications(context, now, admission, scope, evidence));
        await using var fresh = new TestDbContextFactory(_fixture.ConnectionString).CreateDbContext();
        var changed = await fresh.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId);
        Assert.Equal((int)PublicJobState.Failed, changed.PublicState);
        Assert.Equal("committed-after-facts", changed.Reason);
    }

    [NativeSqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Job_facts_reject_GPU_facts_from_outside_the_current_snapshot(bool priorSnapshot)
    {
        await EnableOwnedSnapshotAsync();
        await using var context = new TestDbContextFactory(_fixture.ConnectionString).CreateDbContext();
        await using var scope = await SqlSelectedBranchReadScope.CreateAsync(context, [], default);
        var now = DateTimeOffset.UtcNow;
        var evidence = new SqlGpuActivityReadEvidence("[]", 0);
        if (priorSnapshot)
        {
            await using var previous = await context.Database.BeginTransactionAsync(IsolationLevel.Snapshot);
            await scope.MaterializeGpuFactsAsync(now, evidence, default);
            await previous.CommitAsync();
        }
        else await scope.MaterializeGpuFactsAsync(now, evidence, default);
        await using var current = await context.Database.BeginTransactionAsync(IsolationLevel.Snapshot);
        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.MaterializeJobFactsAsync(now, new(false, null), evidence, default).AsTask());
        Assert.Equal(0, await JobFactsTableExistsAsync(context));
        await scope.CompleteAsync(default);
        await current.CommitAsync();
    }

    [NativeSqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Job_facts_require_an_actual_snapshot_even_when_GPU_facts_exist(bool readCommitted)
    {
        await using var context = new TestDbContextFactory(_fixture.ConnectionString).CreateDbContext();
        await using var transaction = readCommitted ? await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted) : null;
        await using var scope = await SqlSelectedBranchReadScope.CreateAsync(context, [], default);
        var now = DateTimeOffset.UtcNow;
        var evidence = new SqlGpuActivityReadEvidence("[]", 0);
        await scope.MaterializeGpuFactsAsync(now, evidence, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.MaterializeJobFactsAsync(now, new(false, null), evidence, default).AsTask());
        Assert.Equal(0, await JobFactsTableExistsAsync(context));
        await scope.CompleteAsync(default);
    }

    [NativeSqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_or_cancelled_job_facts_fail_closed_clean_up_and_allow_a_fresh_scope(bool cancel)
    {
        await EnableOwnedSnapshotAsync();
        using var stopping = new CancellationTokenSource();
        var fault = new JobFactsPreparationFailure(cancel, stopping);
        await using var context = new TestDbContextFactory(_fixture.ConnectionString, fault).CreateDbContext();
        await context.Database.OpenConnectionAsync();
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Snapshot);
        var now = DateTimeOffset.UtcNow;
        var evidence = new SqlGpuActivityReadEvidence("[]", 0);
        await using (var scope = await SqlSelectedBranchReadScope.CreateAsync(context, [], default))
        {
            await scope.MaterializeGpuFactsAsync(now, evidence, default);
            var failure = await Record.ExceptionAsync(() => scope.MaterializeJobFactsAsync(now, new(false, null), evidence, stopping.Token).AsTask());
            if (cancel) Assert.IsAssignableFrom<OperationCanceledException>(failure);
            else Assert.IsType<InvalidOperationException>(failure);
            Assert.True(fault.Failed);
            Assert.Throws<InvalidOperationException>(() => SqlPipelineActivityQuery.Jobs(context, now, new(false, null), scope, evidence));
            await Assert.ThrowsAsync<InvalidOperationException>(() => scope.MaterializeJobFactsAsync(now, new(false, null), evidence, default).AsTask());
        }
        Assert.Equal(0, await JobFactsTableExistsAsync(context));
        Assert.Equal(0, await FactsTableExistsAsync(context));
        Assert.Equal(0, await context.Database.SqlQueryRaw<int>("SELECT CASE WHEN OBJECT_ID('tempdb..#FluxPipelineSelectedBranches') IS NULL THEN 0 ELSE 1 END AS [Value]").SingleAsync());
        await using (var retry = await SqlSelectedBranchReadScope.CreateAsync(context, [], default))
        {
            await retry.MaterializeGpuFactsAsync(now, evidence, default);
            await retry.MaterializeJobFactsAsync(now, new(false, null), evidence, default);
            _ = await SqlPipelineActivityQuery.Jobs(context, now, new(false, null), retry, evidence).ToArrayAsync();
            await retry.CompleteAsync(default);
        }
        Assert.Equal(0, await JobFactsTableExistsAsync(context));
        await transaction.RollbackAsync();
        await context.Database.CloseConnectionAsync();
    }

    [NativeSqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Snapshot_job_facts_count_repeated_removal_evidence_once(bool repeatBlocker)
    {
        await EnableOwnedSnapshotAsync();
        var now = DateTimeOffset.UtcNow;
        var root = await AddActivityRootAsync(now);
        var removed = Revision(Guid.NewGuid(), root, "removed-evidence.txt", now, suppressed: true);
        var removedRecord = await SeedActivityJobAsync(root, now, PublicJobState.Failed, null, source: removed);
        var currentRecord = await SeedActivityJobAsync(root, now, PublicJobState.WorkerQueued, null);

        await using var context = new TestDbContextFactory(_fixture.ConnectionString).CreateDbContext();
        var removedJob = await context.Jobs.Where(job => job.PipelineRecordId == removedRecord).Select(job => job.Id).SingleAsync();
        var blocker = new { Id = removedJob, Blocker = 2 };
        var evidence = new SqlGpuActivityReadEvidence("[]", 0,
            RemovedInputIdsJson: JsonSerializer.Serialize(repeatBlocker ? new[] { removed.Id } : new[] { removed.Id, removed.Id }),
            RemovedJobBlockersJson: JsonSerializer.Serialize(repeatBlocker ? new[] { blocker, blocker } : new[] { blocker }));
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Snapshot);
        await using var scope = await SqlSelectedBranchReadScope.CreateAsync(context, [], default);
        var admission = new DeploymentHoldAdmission(false, null);
        await scope.MaterializeGpuFactsAsync(now, evidence, default);
        await scope.MaterializeJobFactsAsync(now, admission, evidence, default);

        var rows = await SqlPipelineActivityQuery.Jobs(context, now, admission, scope, evidence)
            .Where(job => job.PipelineRecordId == removedRecord || job.PipelineRecordId == currentRecord)
            .ToArrayAsync();
        var historical = Assert.Single(rows, job => job.PipelineRecordId == removedRecord);
        Assert.True(historical.IsHistorical);
        Assert.Equal(2, historical.RemovalCleanupBlocker);
        var current = Assert.Single(rows, job => job.PipelineRecordId == currentRecord);
        Assert.False(current.IsHistorical);
        Assert.Equal(0, current.RemovalCleanupBlocker);
        await scope.CompleteAsync(default);
        await transaction.CommitAsync();
    }

    [NativeSqlServerFact]
    public async Task Conflicting_blockers_fail_the_snapshot_and_batch_tables_do_not_survive()
    {
        await EnableOwnedSnapshotAsync();
        var now = DateTimeOffset.UtcNow;
        var root = await AddActivityRootAsync(now);
        var record = await SeedActivityJobAsync(root, now, PublicJobState.Failed, null, suppressed: true);
        await using var context = new TestDbContextFactory(_fixture.ConnectionString).CreateDbContext();
        var job = await context.Jobs.Where(row => row.PipelineRecordId == record).Select(row => row.Id).SingleAsync();
        var conflicting = new SqlGpuActivityReadEvidence("[]", 0,
            RemovedJobBlockersJson: JsonSerializer.Serialize(new[] { new { Id = job, Blocker = 1 }, new { Id = job, Blocker = 2 } }));
        var clean = new SqlGpuActivityReadEvidence("[]", 0);
        var admission = new DeploymentHoldAdmission(false, null);

        await context.Database.OpenConnectionAsync();
        await using (var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Snapshot))
        {
            await using (var scope = await SqlSelectedBranchReadScope.CreateAsync(context, [], default))
            {
                await scope.MaterializeGpuFactsAsync(now, conflicting, default);
                await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() =>
                    scope.MaterializeJobFactsAsync(now, admission, conflicting, default).AsTask());
                Assert.Throws<InvalidOperationException>(() => SqlPipelineActivityQuery.Jobs(context, now, admission, scope, conflicting));
            }
            await transaction.RollbackAsync();
        }
        await AssertNoRemovedEvidenceTablesAsync(context);
        await using (var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Snapshot))
        await using (var scope = await SqlSelectedBranchReadScope.CreateAsync(context, [], default))
        {
            await scope.MaterializeGpuFactsAsync(now, clean, default);
            await scope.MaterializeJobFactsAsync(now, admission, clean, default);
            Assert.Equal(0, (await SqlPipelineActivityQuery.Jobs(context, now, admission, scope, clean)
                .SingleAsync(row => row.Id == job)).RemovalCleanupBlocker);
            await scope.CompleteAsync(default);
            await transaction.CommitAsync();
        }
        await context.Database.CloseConnectionAsync();
    }

    [NativeSqlServerFact]
    public async Task Cancelling_the_job_facts_batch_after_preparation_allows_a_fresh_snapshot_on_the_open_connection()
    {
        await EnableOwnedSnapshotAsync();
        var now = DateTimeOffset.UtcNow;
        var evidence = new SqlGpuActivityReadEvidence("[]", 0);
        var admission = new DeploymentHoldAdmission(false, null);
        var preparedLock = $"job-evidence-prepared-{Guid.NewGuid():N}";
        var delay = new DelayAfterJobEvidencePreparation(preparedLock);
        await using var observer = new TestDbContextFactory(_fixture.ConnectionString).CreateDbContext();
        await observer.Database.OpenConnectionAsync();
        await using var context = new TestDbContextFactory(_fixture.ConnectionString, delay).CreateDbContext();
        await context.Database.OpenConnectionAsync();
        var connection = (Microsoft.Data.SqlClient.SqlConnection)context.Database.GetDbConnection();
        var connectionId = connection.ClientConnectionId;

        await using (var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Snapshot))
        {
            await using (var scope = await SqlSelectedBranchReadScope.CreateAsync(context, [], default))
            {
                await scope.MaterializeGpuFactsAsync(now, evidence, default);
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var population = scope.MaterializeJobFactsAsync(now, admission, evidence, stop.Token).AsTask();
                var prepared = false;
                using (var observation = new CancellationTokenSource(TimeSpan.FromSeconds(6)))
                {
                    try
                    {
                        while (!observation.IsCancellationRequested && !population.IsCompleted)
                        {
                            // The same batch takes this transaction-owned lock
                            // after loading the evidence and before its delay.
                            var available = await observer.Database.SqlQuery<int>(
                                $"SELECT APPLOCK_TEST('public', {preparedLock}, 'Exclusive', 'Session') AS [Value]")
                                .SingleAsync(observation.Token);
                            if (available == 0)
                            {
                                prepared = true;
                                break;
                            }
                            await Task.Delay(50, observation.Token);
                        }
                    }
                    catch (OperationCanceledException) when (observation.IsCancellationRequested) { }
                    finally { await stop.CancelAsync(); }
                }
                var failure = await Record.ExceptionAsync(() => population);
                Assert.True(prepared, "The SQL batch must reach the point after preparing removal evidence.");
                Assert.True(failure is OperationCanceledException ||
                    failure is Microsoft.Data.SqlClient.SqlException sql && sql.Errors.Cast<Microsoft.Data.SqlClient.SqlError>()
                        .All(error => error.Number is 0 or 3621), failure?.ToString());
                Assert.Throws<InvalidOperationException>(() => SqlPipelineActivityQuery.Jobs(context, now, admission, scope, evidence));
            }
            await transaction.RollbackAsync();
        }

        Assert.Equal(connectionId, connection.ClientConnectionId);
        await AssertNoRemovedEvidenceTablesAsync(context);
        await using (var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Snapshot))
        await using (var scope = await SqlSelectedBranchReadScope.CreateAsync(context, [], default))
        {
            await scope.MaterializeGpuFactsAsync(now, evidence, default);
            await scope.MaterializeJobFactsAsync(now, admission, evidence, default);
            _ = await SqlPipelineActivityQuery.Jobs(context, now, admission, scope, evidence).ToArrayAsync();
            await scope.CompleteAsync(default);
            await transaction.CommitAsync();
        }
        await context.Database.CloseConnectionAsync();
    }

    private sealed class DelayAfterJobEvidencePreparation(string preparedLock) : DbCommandInterceptor
    {
        private bool _injected;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            const string insert = "INSERT INTO #FluxPipelineJobFacts";
            if (!_injected && command.CommandText.Contains(insert, StringComparison.Ordinal))
            {
                _injected = true;
                command.CommandText = command.CommandText.Replace(insert, $"""
                    DECLARE @testLock int;
                    EXEC @testLock = sys.sp_getapplock @Resource=N'{preparedLock}', @LockMode='Exclusive',
                        @LockOwner='Transaction', @LockTimeout=0;
                    IF @testLock < 0 THROW 51000, 'Could not signal job evidence preparation.', 1;
                    WAITFOR DELAY '00:00:08';
                    {insert}
                    """, StringComparison.Ordinal);
            }
            return ValueTask.FromResult(result);
        }
    }

    private static async Task AssertNoRemovedEvidenceTablesAsync(FluxKnowledgeDbContext context)
    {
        Assert.Equal(0, await context.Database.SqlQueryRaw<int>("""
            SELECT CASE WHEN OBJECT_ID('tempdb..#FluxPipelineRemovedInputs') IS NULL
                AND OBJECT_ID('tempdb..#FluxPipelineRemovedJobBlockers') IS NULL THEN 0 ELSE 1 END AS [Value]
            """).SingleAsync());
    }

    private static Task<int> JobFactsTableExistsAsync(FluxKnowledgeDbContext context) => context.Database.SqlQueryRaw<int>(
        "SELECT CASE WHEN OBJECT_ID('tempdb..#FluxPipelineJobFacts') IS NULL THEN 0 ELSE 1 END AS [Value]").SingleAsync();

    private sealed class JobFactsPreparationFailure(bool cancel, CancellationTokenSource stopping) : DbCommandInterceptor
    {
        public bool Failed { get; private set; }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Failed && command.CommandText.Contains("INSERT INTO #FluxPipelineJobFacts", StringComparison.Ordinal))
            {
                Failed = true;
                if (cancel) { stopping.Cancel(); cancellationToken.ThrowIfCancellationRequested(); }
                throw new InvalidOperationException("Injected job-fact preparation failure after CREATE.");
            }
            return ValueTask.FromResult(result);
        }
    }
}
