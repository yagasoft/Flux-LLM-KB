using System.Data;
using System.Text.Json;
using FluxKnowledge.Application.Documents;
using FluxKnowledge.Application.Pipeline;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Application.Workers;
using FluxKnowledge.Domain.Jobs;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using FluxKnowledge.Infrastructure.SqlServer.Workers;
using Microsoft.EntityFrameworkCore;

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence;

internal static class SqlVisioTerminalRetry
{
    private const string RetryableFailure = "visio-document-extraction-failed";
    internal sealed record QueuedRetry(Guid BranchId, Guid RecordId);

    internal static async Task<QueuedRetry?> TryQueueAsync(IDbContextFactory<FluxKnowledgeDbContext> factory,
        DocumentReprocessRequest request, ISourceWorkAdmission admission, IDeploymentValidationHold deploymentHold, CancellationToken token)
    {
        if (request.FailedExtractJobId is not { } failedJobId || failedJobId == Guid.Empty ||
            request.ExpectedFailedJobLeaseGeneration is not > 0 || request.ExpectedRootConfigurationRevision is not > 0 ||
            request.ExpectedInputSha256 is not { Length: 64 } ||
            request.ExpectedProcessorFingerprint != DocumentProcessingInput.Visio.ParentProcessorFingerprint)
            return null;

        await using var execution = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        return await execution.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var context = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
            await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, token).ConfigureAwait(false);
            await SqlPublishedPassageSelection.AcquireFenceAsync(context, token).ConfigureAwait(false);
            if (deploymentHold.IsHeld || await context.IndexState.AnyAsync(row =>
                row.Id == 1 && row.CorpusRebuildOperationId != null, token).ConfigureAwait(false)) return null;

            var bindings = SqlRetainedTextRegistrationStore.ReadVisioBranchInputs(context);
            var candidates = await (
                from input in bindings
                join owner in context.SourceRevisions on input.OwnerId equals owner.Id
                join child in context.SourceRevisions on input.InputId equals child.Id
                join artifact in context.SourceArtifacts on child.Id equals artifact.SourceRevisionId
                join pipeline in context.PipelineRecords on input.Activity.ResultingPipelineRecordId equals pipeline.Id
                join failed in context.Jobs on pipeline.Id equals failed.PipelineRecordId
                join delivery in context.OutboxMessages on failed.Id equals delivery.JobId
                where input.OwnerId == request.SourceRevisionId.Value && input.ContentHash == request.ExpectedInputSha256 &&
                    input.RootConfigurationRevision == request.ExpectedRootConfigurationRevision &&
                    input.Activity.State == (int)SourceActivityState.FailedTerminal && input.Activity.Reason == RetryableFailure &&
                    VisioDocumentPipelineRunner.ReadEligiblePreparations(context).Any(preparation =>
                        preparation.Id == input.PreparationActivityId && preparation.SourceRevisionId == input.OwnerId) &&
                    pipeline.SourceRevisionId == child.Id && pipeline.Revision == input.Activity.ResultingPipelineRecordRevision &&
                    pipeline.Revision > 0 && pipeline.Revision < long.MaxValue && !pipeline.IsDeleted && !pipeline.CompletionCriteriaMet &&
                    pipeline.CheckpointSupersededAtUtc == null && pipeline.ContentHash == request.ExpectedInputSha256 &&
                    pipeline.CurrentStage == (int)PipelineStage.Extract &&
                    failed.Id == failedJobId && failed.SourceRevision == pipeline.Revision &&
                    failed.Stage == (int)PipelineStage.Extract && failed.Operation == PipelineOperations.ExtractVisio &&
                    failed.PublicState == (int)PublicJobState.Failed && failed.Reason == RetryableFailure &&
                    failed.LeaseGeneration == request.ExpectedFailedJobLeaseGeneration && failed.AttemptCount > 0 &&
                    failed.LeaseOwner == null && failed.LeaseExpiresAtUtc == null && failed.ErrorDetails == null &&
                    delivery.PipelineRecordId == pipeline.Id && delivery.SourceRevision == pipeline.Revision &&
                    delivery.Stage == failed.Stage && delivery.Operation == PipelineOperations.ExtractVisio && delivery.DispatchGeneration == 0 &&
                    delivery.LeaseGeneration > 0 && delivery.DispatchedAtUtc != null && delivery.CompletedArtifactId == null &&
                    delivery.LeaseOwner == null && delivery.LeaseExpiresAtUtc == null
                select new { Input = input, Owner = owner, Child = child, Artifact = artifact, Record = pipeline, Job = failed, Dispatch = delivery })
                .Take(2).ToArrayAsync(token).ConfigureAwait(false);
            if (candidates.Length != 1) return null;
            var match = candidates[0];
            var (record, job, dispatch, activity) = (match.Record, match.Job, match.Dispatch, match.Input.Activity);
            if (match.Child.ByteLength <= 0 || match.Child.ByteLength != match.Owner.ByteLength ||
                match.Artifact.ByteLength != match.Child.ByteLength ||
                !string.Equals(match.Artifact.ContentSha256, request.ExpectedInputSha256, StringComparison.Ordinal) ||
                !string.Equals(match.Artifact.StoreRelativePath, Path.Combine("sha256", request.ExpectedInputSha256[..2],
                    request.ExpectedInputSha256 + ".bin"), StringComparison.OrdinalIgnoreCase) ||
                !await SqlSourceWorkEligibility.IsAvailableAsync(context, record.Id, token, admission).ConfigureAwait(false) ||
                !await HasSettledFailureAsync(context, activity, dispatch, token).ConfigureAwait(false) ||
                await HasCompetingWorkAsync(context, match.Owner, record, job, dispatch, token).ConfigureAwait(false))
                return null;
            if (deploymentHold.IsHeld) return null;

            var now = DateTimeOffset.UtcNow;
            // Releasing only the current input binding preserves all old job, delivery and attempt rows.
            // The successor starts at canonical dispatch generation zero with its own pipeline revision.
            var retired = await context.PipelineRecords.Where(row => row.Id == record.Id && row.RowVersion == record.RowVersion)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.IsDeleted, true)
                    .SetProperty(row => row.CheckpointSupersededAtUtc, now), token).ConfigureAwait(false);
            if (retired != 1) return null;
            var successorId = Guid.NewGuid();
            var successorRevision = record.Revision + 1;
            var successorJobId = Guid.NewGuid();
            var successorDispatchId = Guid.NewGuid();
            context.PipelineRecords.Add(new PipelineRecordEntity
            {
                Id = successorId, SourceIdentityId = record.SourceIdentityId, SourceRevisionId = record.SourceRevisionId,
                Revision = successorRevision, ContentHash = record.ContentHash, RootLineageRecordId = record.RootLineageRecordId,
                ParentRevisionRecordId = record.Id, CurrentStage = (int)PipelineStage.Extract, RegisteredAtUtc = now
            });
            context.Jobs.Add(new JobEntity
            {
                Id = successorJobId, PipelineRecordId = successorId, SourceRevision = successorRevision,
                Stage = (int)PipelineStage.Extract, Operation = PipelineOperations.ExtractVisio,
                PublicState = (int)PublicJobState.WorkerQueued, DueAtUtc = now
            });
            context.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = successorDispatchId, JobId = successorJobId, PipelineRecordId = successorId, SourceRevision = successorRevision,
                Stage = (int)PipelineStage.Extract, Operation = PipelineOperations.ExtractVisio, DispatchGeneration = 0,
                IdempotencyKey = SqlPipelineStore.CreateIdempotencyKey(successorId, successorRevision, PipelineStage.Extract, 0),
                CreatedAtUtc = now, DueAtUtc = now
            });
            OperatorEventAppender.Add(context, new OperatorEventDraft("pipeline.visio_terminal_retry_queued", "pipeline", "information",
                "trusted-local-cli", now, PipelineRecordId: successorId, SourceRootId: match.Input.RootId,
                SourceRevisionId: match.Input.OwnerId, SourceActivityId: activity.Id, CorrelationId: $"visio-retry:{job.Id:N}",
                Details: new
                {
                    predecessorRecordId = record.Id, predecessorRevision = record.Revision,
                    jobId = job.Id, job.LeaseGeneration, job.AttemptCount, job.Reason,
                    dispatchId = dispatch.Id, dispatch.DispatchGeneration, dispatchLeaseGeneration = dispatch.LeaseGeneration,
                    dispatch.DispatchedAtUtc, dispatch.IdempotencyKey, job.RowVersion,
                    dispatchVersion = dispatch.RowVersion, activityVersion = activity.RowVersion,
                    priorActivityEvidence = activity.AttemptEvidenceJson, successorJobId, successorDispatchId
                }));
            await context.SaveChangesAsync(token).ConfigureAwait(false);
            var relinked = await context.SourceActivities.Where(row => row.Id == activity.Id && row.RowVersion == activity.RowVersion)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.ResultingPipelineRecordId, successorId)
                    .SetProperty(row => row.ResultingPipelineRecordRevision, successorRevision)
                    .SetProperty(row => row.State, (int)SourceActivityState.Pending)
                    .SetProperty(row => row.Reason, (string?)null)
                    .SetProperty(row => row.AttemptEvidenceJson, (string?)null)
                    .SetProperty(row => row.UpdatedAtUtc, now), token).ConfigureAwait(false);
            if (relinked != 1 || deploymentHold.IsHeld) return null;
            await transaction.CommitAsync(token).ConfigureAwait(false);
            return new QueuedRetry(match.Input.BranchId, successorId);
        }).ConfigureAwait(false);
    }

    private static async Task<bool> HasSettledFailureAsync(FluxKnowledgeDbContext context, SourceActivityEntity activity,
        OutboxMessageEntity dispatch, CancellationToken token)
    {
        var receipts = await context.AuditEvents.Where(row => row.PipelineRecordId == dispatch.PipelineRecordId &&
                row.EventType == "pipeline stage failed" && row.Actor == nameof(ExtractVisioStageWorker))
            .Select(row => new { row.DetailsJson, row.OccurredAtUtc }).Take(2).ToArrayAsync(token).ConfigureAwait(false);
        if (receipts.Length != 1 || activity.AttemptEvidenceJson is not { Length: > 0 and <= 1024 } evidence ||
            receipts[0].DetailsJson.Length is < 1 or > 8192 || receipts[0].OccurredAtUtc > dispatch.DispatchedAtUtc ||
            activity.UpdatedAtUtc > dispatch.DispatchedAtUtc)
            return false;
        try
        {
            using var activityProof = JsonDocument.Parse(evidence);
            using var receipt = JsonDocument.Parse(receipts[0].DetailsJson);
            return HasFields(activityProof.RootElement, 1) && HasFields(receipt.RootElement, 3) &&
                Matches(activityProof.RootElement, "terminalStageFailure", RetryableFailure) &&
                Matches(receipt.RootElement, "Reason", RetryableFailure) &&
                Matches(receipt.RootElement, "IdempotencyKey", dispatch.IdempotencyKey) &&
                receipt.RootElement.TryGetProperty("ErrorDetails", out var error) && error.ValueKind == JsonValueKind.Null;
        }
        catch (JsonException) { return false; }

        static bool HasFields(JsonElement document, int count) => document.ValueKind == JsonValueKind.Object &&
            document.EnumerateObject().Count() == count;
        static bool Matches(JsonElement document, string key, string expected) =>
            document.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() == expected;
    }

    private static async Task<bool> HasCompetingWorkAsync(FluxKnowledgeDbContext context, SourceRevisionEntity owner,
        PipelineRecordEntity record, JobEntity job, OutboxMessageEntity dispatch, CancellationToken token) =>
        await context.SourceRevisions.AnyAsync(row => row.Id != owner.Id && row.SourceRootId == owner.SourceRootId &&
            row.OriginKind == 0 && row.SuppressedAtUtc == null && (row.StableSourceIdentity == owner.StableSourceIdentity ||
                EF.Functions.Collate(row.CanonicalPath, "Latin1_General_100_CI_AS") == owner.CanonicalPath), token).ConfigureAwait(false) ||
        await context.SourceProcessorBranches.AnyAsync(row => row.SourceRevisionId == owner.Id &&
            (row.State == (int)RetainedProcessorBranchState.Pending || row.State == (int)RetainedProcessorBranchState.Running),
            token).ConfigureAwait(false) ||
        await context.DocumentPublications.AnyAsync(row => row.OwnerSourceRevisionId == owner.Id ||
            row.PipelineRecordId == record.Id, token).ConfigureAwait(false) ||
        await context.PipelineRecords.AnyAsync(row => row.SourceIdentityId == record.SourceIdentityId &&
            row.Revision > record.Revision, token).ConfigureAwait(false) ||
        await (from other in context.PipelineRecords
            join child in context.SourceRevisions on other.SourceRevisionId equals child.Id
            join activeJob in context.Jobs on other.Id equals activeJob.PipelineRecordId
            where other.Id != record.Id && !other.IsDeleted && child.ParentSourceRevisionId == owner.Id && child.OriginKind == 2 &&
                child.SuppressedAtUtc == null && activeJob.SourceRevision == other.Revision &&
                activeJob.PublicState <= (int)PublicJobState.GpuProcessing
            select activeJob.Id).AnyAsync(token).ConfigureAwait(false) ||
        await context.Jobs.AnyAsync(row => row.PipelineRecordId == record.Id && row.Id != job.Id, token).ConfigureAwait(false) ||
        await context.OutboxMessages.AnyAsync(row => row.PipelineRecordId == record.Id && row.Id != dispatch.Id,
            token).ConfigureAwait(false) ||
        await context.JobAttempts.AnyAsync(row => row.JobId == job.Id && row.CompletedAtUtc == null, token).ConfigureAwait(false) ||
        await context.Artifacts.AnyAsync(row => row.PipelineRecordId == record.Id, token).ConfigureAwait(false);
}
