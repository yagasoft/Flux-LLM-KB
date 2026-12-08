using FluxKnowledge.Application.Contracts;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Gpu;
using FluxKnowledge.Application.Workers;
using FluxKnowledge.Domain.Gpu;
using FluxKnowledge.Domain.Jobs;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Configurations;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using FluxKnowledge.Infrastructure.SqlServer.Workers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data;

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence;

public sealed class SqlSourceWorkRetirement(IDbContextFactory<FluxKnowledgeDbContext> factory, TimeProvider clock,
    EmbeddingGpuExecutor? embeddings = null, PaddleOcrVlmExecutionRegistry? ocr = null,
    IStatusEventPublisher? statusEvents = null) : ISourceWorkRetirement
{
    public async ValueTask<int> RetireAsync(CancellationToken cancellationToken)
    {
        await using var execution = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var (retired, changed) = await execution.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
            await SqlPublishedPassageSelection.AcquireFenceAsync(db, cancellationToken).ConfigureAwait(false);
            await SqlGpuSchedulerStore.AcquireMutationLockAsync(db, transaction.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
            // Check cancellation under the same exclusion fence as return and
            // execution. An earlier candidate read cannot cancel new work.
            if (embeddings is not null || ocr is not null)
            {
                var active = await UnavailableActiveTaskIds(db).ToArrayAsync(cancellationToken).ConfigureAwait(false);
                foreach (var id in active) { embeddings?.RequestCancellation(id); ocr?.RequestCancellation(id); }
            }
            var obsolete = ConfirmedUnavailableRecords(db);
            var unconfirmed = SqlRemovedSourceWork.UnconfirmedJobIds(db);
            // A scheduler deferral counts as an attempt without admitting a task.
            var ready = db.GpuMiniTasks.Where(x => x.ParentJobId != null && x.ExecutionState == (int)GpuMiniTaskExecutionState.Ready &&
                    x.AdmissionGeneration == 0 && x.BatchId == null && x.SourceRevision == x.ParentJob!.SourceRevision &&
                    obsolete.Contains(x.ParentJob.PipelineRecordId) && !unconfirmed.Contains(x.ParentJobId.Value))
                .OrderBy(x => x.CreatedSequence).Take(128).Select(x => x.Id);
            var gpuTasks = await db.GpuMiniTasks.Where(x => ready.Contains(x.Id))
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.ExecutionState, (int)GpuMiniTaskExecutionState.Cancelled), cancellationToken).ConfigureAwait(false);
            var now = clock.GetUtcNow();
            var obsoleteInputs = ConfirmedUnavailableInputs(db).Select(input => input.Id);
            var branches = await db.SourceProcessorBranches.Where(branch => obsoleteInputs.Contains(branch.SourceRevisionId) &&
                    (branch.State == (int)RetainedProcessorBranchState.Pending || branch.State == (int)RetainedProcessorBranchState.Running) &&
                    (branch.LeaseExpiresAtUtc == null || branch.LeaseExpiresAtUtc <= now))
                .OrderBy(x => x.UpdatedAtUtc).ThenBy(x => x.Id).Take(128).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            foreach (var branch in branches)
            {
                branch.State = (int)RetainedProcessorBranchState.Blocked;
                branch.LeaseOwner = null; branch.LeaseExpiresAtUtc = null; branch.UpdatedAtUtc = now;
                var activity = await db.SourceActivities.SingleAsync(x => x.Id == branch.SourceActivityId, cancellationToken).ConfigureAwait(false);
                activity.State = (int)SourceActivityState.CancelledSuperseded;
                activity.Reason = "source-removed"; activity.UpdatedAtUtc = now;
                foreach (var attempt in await db.SourceProcessorAttempts.Where(x => x.BranchId == branch.Id && x.FinishedAtUtc == null)
                             .ToArrayAsync(cancellationToken).ConfigureAwait(false))
                {
                    attempt.FinishedAtUtc = now;
                    attempt.OutcomeCode = "source-removed";
                }
            }
            var unbound = await db.SourceActivities.Where(activity => activity.ResultingPipelineRecordId == null &&
                    obsoleteInputs.Contains(activity.SourceRevisionId) &&
                    (activity.State == (int)SourceActivityState.Pending || activity.State == (int)SourceActivityState.Running ||
                     activity.State == (int)SourceActivityState.FailedRetryable) &&
                    !db.SourceProcessorBranches.Any(branch => branch.SourceActivityId == activity.Id &&
                        branch.State == (int)RetainedProcessorBranchState.Running && branch.LeaseExpiresAtUtc > now))
                .OrderBy(x => x.UpdatedAtUtc).ThenBy(x => x.Id).Take(128).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            foreach (var activity in unbound)
            {
                activity.State = (int)SourceActivityState.CancelledSuperseded;
                activity.Reason = "source-removed"; activity.UpdatedAtUtc = now;
            }
            var jobs = await db.Jobs.Where(job => obsolete.Contains(job.PipelineRecordId) && job.SourceRevision == job.PipelineRecord.Revision &&
                    (job.PublicState == (int)PublicJobState.WorkerQueued || job.PublicState == (int)PublicJobState.GpuQueued ||
                     job.PublicState == (int)PublicJobState.GpuProcessing) &&
                    job.LeaseOwner == null && job.LeaseExpiresAtUtc == null &&
                    !db.GpuMiniTasks.Any(task => task.ParentJobId == job.Id && (task.ExecutionState == (int)GpuMiniTaskExecutionState.Active ||
                        task.ExecutionState == (int)GpuMiniTaskExecutionState.Ready)) &&
                    (job.PublicState != (int)PublicJobState.GpuProcessing || db.GpuMiniTasks.Any(task =>
                        task.ParentJobId == job.Id && task.SourceRevision == job.SourceRevision)) &&
                    !unconfirmed.Contains(job.Id))
                .OrderBy(x => x.DueAtUtc).ThenBy(x => x.Id).Take(128).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            var revoked = await RevokeInProcessClaimsAsync(db, obsolete, now, cancellationToken).ConfigureAwait(false);
            foreach (var job in jobs.Concat(revoked))
            {
                if (job.PublicState is (int)PublicJobState.GpuQueued or (int)PublicJobState.GpuProcessing)
                    await ReleaseSettledGpuDeliveryAsync(db, job, cancellationToken).ConfigureAwait(false);
                job.PublicState = (int)PublicJobState.Failed;
                job.Reason = "source-removed";
                job.ErrorDetails = null;
                job.LeaseOwner = null;
                job.LeaseExpiresAtUtc = null;
            }
            var recordIds = jobs.Concat(revoked).Select(x => x.PipelineRecordId).Distinct().ToArray();
            if (recordIds.Length > 0)
                await db.SourceActivities.Where(x => x.ResultingPipelineRecordId != null && recordIds.Contains(x.ResultingPipelineRecordId.Value) &&
                        x.ResultingPipelineRecordRevision == x.ResultingPipelineRecord!.Revision &&
                        x.SourceRevisionId == x.ResultingPipelineRecord.SourceRevisionId &&
                        (x.State == (int)SourceActivityState.Pending || x.State == (int)SourceActivityState.Running ||
                         x.State == (int)SourceActivityState.FailedRetryable || x.State == (int)SourceActivityState.DeferredUnsupported))
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.State, (int)SourceActivityState.CancelledSuperseded)
                        .SetProperty(x => x.Reason, "source-removed").SetProperty(x => x.UpdatedAtUtc, now), cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            var retiredCount = jobs.Length + revoked.Length + branches.Length;
            return (retiredCount, retiredCount != 0 || unbound.Length != 0 || gpuTasks != 0);
        }).ConfigureAwait(false);
        if (changed && statusEvents is not null)
            await statusEvents.PublishAsync(new StatusChanged(null, "sources", clock.GetUtcNow()), CancellationToken.None)
                .ConfigureAwait(false);
        return retired;
    }

    private static Task<int> ReleaseSettledGpuDeliveryAsync(FluxKnowledgeDbContext db, JobEntity job, CancellationToken token)
    {
        // A GPU hand-off moves the job out of worker ownership but leaves its
        // original dispatch lease in place. Only retirement candidates that
        // passed the native cleanup check can release that inert worker lease.
        var latestHandoff = db.GpuMiniTasks.Where(task => task.ParentJobId == job.Id && task.SourceRevision == job.SourceRevision)
            .OrderByDescending(task => task.CreatedSequence).Select(task => task.HandoffLeaseOwner).Take(1);
        return db.OutboxMessages.Where(delivery => delivery.JobId == job.Id && delivery.PipelineRecordId == job.PipelineRecordId &&
                delivery.SourceRevision == job.SourceRevision && delivery.Stage == job.Stage && delivery.Operation == job.Operation &&
                delivery.DispatchedAtUtc == null && delivery.CompletedArtifactId == null &&
                delivery.LeaseOwner != null && delivery.LeaseExpiresAtUtc != null && latestHandoff.Any(owner =>
                    EF.Functions.Collate(owner!, SchemaConfiguration.SchedulerFenceCollation) ==
                    EF.Functions.Collate(delivery.LeaseOwner, SchemaConfiguration.SchedulerFenceCollation)))
            .ExecuteUpdateAsync(set => set.SetProperty(delivery => delivery.LeaseOwner, (string?)null)
                .SetProperty(delivery => delivery.LeaseExpiresAtUtc, (DateTimeOffset?)null), token);
    }

    private static async Task<JobEntity[]> RevokeInProcessClaimsAsync(FluxKnowledgeDbContext db, IQueryable<Guid> obsolete,
        DateTimeOffset now, CancellationToken token)
    {
        // These stages run in the application process and can only commit
        // through the lease-fenced SQL transition. Native stages drain using
        // their own ownership and cleanup proof.
        var claims = await (from job in db.Jobs
                            join delivery in db.OutboxMessages on job.Id equals delivery.JobId
                            where obsolete.Contains(job.PipelineRecordId) && job.SourceRevision == job.PipelineRecord.Revision &&
                                job.PublicState == (int)PublicJobState.WorkerProcessing && job.LeaseOwner != null && job.LeaseExpiresAtUtc != null &&
                                job.AttemptCount > 0 && job.LeaseGeneration >= job.AttemptCount && delivery.LeaseGeneration >= job.AttemptCount &&
                                (job.Operation == PipelineOperations.ExtractUtf8 || job.Operation == PipelineOperations.NormaliseText ||
                                 job.Operation == PipelineOperations.CanonicalIndex) &&
                                delivery.PipelineRecordId == job.PipelineRecordId && delivery.SourceRevision == job.SourceRevision &&
                                EF.Functions.Collate(delivery.Operation, SchemaConfiguration.SchedulerFenceCollation) ==
                                    EF.Functions.Collate(job.Operation, SchemaConfiguration.SchedulerFenceCollation) &&
                                delivery.Stage == job.Stage && delivery.DispatchGeneration == job.Stage - (int)PipelineStage.Extract &&
                                EF.Functions.Collate(delivery.LeaseOwner!, SchemaConfiguration.SchedulerFenceCollation) ==
                                    EF.Functions.Collate(job.LeaseOwner, SchemaConfiguration.SchedulerFenceCollation) &&
                                delivery.LeaseExpiresAtUtc != null && delivery.DispatchedAtUtc == null && delivery.CompletedArtifactId == null &&
                                !db.GpuMiniTasks.Any(task => task.ParentJobId == job.Id) &&
                                !db.EmbeddingGpuRequests.Any(request => request.ParentJobId == job.Id) &&
                                !db.DocumentOcrRequests.Any(request => request.ParentJobId == job.Id) &&
                                !db.MediaTranscriptionGpuRequests.Any(request => request.ParentJobId == job.Id)
                            orderby job.DueAtUtc, job.Id
                            select new { Job = job, Delivery = delivery }).Take(128).ToArrayAsync(token).ConfigureAwait(false);
        foreach (var claim in claims)
        {
            var claimJob = claim.Job;
            var claimDelivery = claim.Delivery;
            await db.JobAttempts.Where(attempt => attempt.JobId == claimJob.Id && attempt.CompletedAtUtc == null &&
                    attempt.LeaseOwner == claimJob.LeaseOwner && attempt.AttemptNumber == claimJob.AttemptCount &&
                    attempt.LeaseGeneration == claimJob.LeaseGeneration)
                .ExecuteUpdateAsync(set => set.SetProperty(attempt => attempt.CompletedAtUtc, now)
                    .SetProperty(attempt => attempt.Outcome, "source-removed"), token).ConfigureAwait(false);
            OperatorEventAppender.Add(db, new OperatorEventDraft("pipeline.removed_cpu_claim_fenced", "pipeline", "information",
                "source-reconciliation", now, PipelineRecordId: claimJob.PipelineRecordId,
                Details: new { jobId = claimJob.Id, deliveryId = claimDelivery.Id, claimJob.Stage, claimJob.AttemptCount,
                    jobLeaseGeneration = claimJob.LeaseGeneration, deliveryLeaseGeneration = claimDelivery.LeaseGeneration }));
            claim.Delivery.LeaseOwner = null;
            claim.Delivery.LeaseExpiresAtUtc = null;
        }
        return claims.Select(claim => claim.Job).ToArray();
    }

    internal static IQueryable<Guid> UnavailableActiveTaskIds(FluxKnowledgeDbContext db)
    {
        var unavailable = ConfirmedUnavailableRecords(db);
        // Keep the confirmed record test correlated to active native work.
        return db.GpuMiniTasks.AsNoTracking().Where(task => task.ParentJobId != null &&
                task.ExecutionState == (int)GpuMiniTaskExecutionState.Active &&
                task.SourceRevision == task.ParentJob!.SourceRevision && task.SourceRevision == task.ParentJob.PipelineRecord.Revision &&
                unavailable.Any(recordId => recordId == task.ParentJob.PipelineRecordId))
            .OrderBy(task => task.CreatedSequence).Take(128).Select(task => task.Id);
    }

    private static IQueryable<Guid> ConfirmedUnavailableRecords(FluxKnowledgeDbContext db)
    {
        var inputs = ConfirmedUnavailableInputs(db);
        return db.PipelineRecords.Where(record => record.SourceRevisionId != null &&
                record.SourceRevision!.SourceRoot.State != (int)SourceRootState.Deleting &&
                (record.IsDeleted || inputs.Any(input => input.Id == record.SourceRevisionId)))
            .Select(record => record.Id);
    }

    private static IQueryable<SourceRevisionEntity> ConfirmedUnavailableInputs(FluxKnowledgeDbContext db) =>
        db.SourceRevisions.Where(input => input.SourceRoot.State != (int)SourceRootState.Deleting &&
            (input.SuppressedAtUtc != null || input.OriginKind != 0 && input.ParentSourceRevision != null &&
                input.ParentSourceRevision.SourceRootId == input.SourceRootId &&
                (input.ParentSourceRevision.SuppressedAtUtc != null ||
                 input.OriginKind != 1 && input.ParentSourceRevision.OriginKind == 1 &&
                 input.ParentSourceRevision.ParentSourceRevision != null &&
                 input.ParentSourceRevision.ParentSourceRevision.OriginKind == 0 &&
                 input.ParentSourceRevision.ParentSourceRevision.SourceRootId == input.SourceRootId &&
                 input.ParentSourceRevision.ParentSourceRevision.SuppressedAtUtc != null)));
}
