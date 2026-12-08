using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluxKnowledge.Application.Documents;
using FluxKnowledge.Application.Indexing;
using FluxKnowledge.Application.IntegrationV1;
using FluxKnowledge.Application.Pipeline;
using FluxKnowledge.Application.Text;
using FluxKnowledge.Application.Workers;
using FluxKnowledge.Domain.Gpu;
using FluxKnowledge.Domain.Jobs;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Configurations;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence;

public sealed partial class SqlSourceWorkRecovery
{
    private sealed record VerifiedCheckpointArtifact(ArtifactEntity Artifact, Guid JobId, Guid DeliveryId, string Operation,
        VerifiedCanonicalChunks? CanonicalChunks);

    private async Task<IReadOnlyList<VerifiedCheckpointArtifact>> ReadVerifiedCheckpointPrefixAsync(
        FluxKnowledgeDbContext db, RediscoveredJob candidate, OutboxMessageEntity delivery, CancellationToken token)
    {
        var job = candidate.Job;
        var record = candidate.Record;
        if (delivery.DispatchGeneration == 0) return [];
        var receipts = await (from message in db.OutboxMessages.AsNoTracking()
                              join completed in db.Jobs.AsNoTracking() on message.JobId equals completed.Id
                              join artifact in db.Artifacts.AsNoTracking() on message.CompletedArtifactId equals artifact.Id
                              where message.PipelineRecordId == record.Id && message.SourceRevision == record.Revision &&
                                    message.Stage < job.Stage && message.DispatchedAtUtc != null &&
                                    message.LeaseOwner == null && message.LeaseExpiresAtUtc == null &&
                                    completed.PipelineRecordId == record.Id && completed.SourceRevision == record.Revision &&
                                    completed.Stage == message.Stage &&
                                    EF.Functions.Collate(completed.Operation, SchemaConfiguration.SchedulerFenceCollation) ==
                                        EF.Functions.Collate(message.Operation, SchemaConfiguration.SchedulerFenceCollation) &&
                                    completed.PublicState == (int)PublicJobState.Completed &&
                                    artifact.PipelineRecordId == record.Id && artifact.SourceRevision == record.Revision && artifact.Stage == message.Stage
                              orderby message.DispatchGeneration
                              select new { message.Operation, message.DispatchGeneration, Artifact = artifact, completed.Id, MessageId = message.Id })
            .Take((int)PipelineStage.Publish).ToArrayAsync(token).ConfigureAwait(false);

        var prefix = new List<VerifiedCheckpointArtifact>();
        foreach (var receipt in receipts)
        {
            var stage = (int)PipelineStage.Extract + prefix.Count;
            if (receipt.DispatchGeneration != prefix.Count || receipt.Artifact.Stage != stage ||
                receipt.Operation != ExpectedOperation(stage, candidate.Input.OriginKind == 0, candidate.Input.Extension) ||
                !HasValidCheckpointContent(candidate, receipt.Artifact)) break;
            if (stage == (int)PipelineStage.Normalise && !MatchesNormalisation(prefix[^1].Artifact, receipt.Artifact)) break;
            VerifiedCanonicalChunks? chunks = null;
            if (stage == (int)PipelineStage.CanonicalIndex)
            {
                var normalised = prefix[^1].Artifact;
                if (normalised.ContentHash != receipt.Artifact.ContentHash || normalised.SearchText != receipt.Artifact.SearchText ||
                    normalised.DocumentMetadataJson != receipt.Artifact.DocumentMetadataJson) break;
                chunks = await ReadVerifiedCanonicalChunksAsync(db, candidate.Input, receipt.Artifact, token).ConfigureAwait(false);
                if (chunks is null) break;
            }
            prefix.Add(new(receipt.Artifact, receipt.Id, receipt.MessageId, receipt.Operation, chunks));
        }
        return prefix;
    }

    private static bool MatchesNormalisation(ArtifactEntity extract, ArtifactEntity normalised)
    {
        try
        {
            string? metadata = null;
            var text = extract.DocumentMetadataJson is null
                ? UnicodeTextNormalisation.FormKC(extract.SearchText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'))
                : DocumentOcrProvenance.NormaliseTextAndMetadata(extract.SearchText, extract.DocumentMetadataJson, out metadata);
            return text == normalised.SearchText && metadata == normalised.DocumentMetadataJson;
        }
        catch (Exception failure) when (failure is JsonException or InvalidOperationException or ArgumentException) { return false; }
    }

    private static bool HasValidCheckpointContent(RediscoveredJob candidate, ArtifactEntity artifact)
    {
        if (artifact.ContentHash.Length != 64) return false;
        var stage = (PipelineStage)artifact.Stage;
        if (stage == PipelineStage.Embed)
            return artifact.ContentType == EmbedDraftDefaults.ArtifactContentType && Guid.TryParseExact(artifact.SearchText, "D", out _);
        if (stage == PipelineStage.Extract && UsesBinaryExtraction(candidate))
        {
            if (artifact.ContentHash != candidate.Input.ContentSha256) return false;
            if (artifact.DocumentMetadataJson is null) return true;
            try
            {
                return DocumentOcrProvenance.Parse(artifact.DocumentMetadataJson).Pages.All(page =>
                    page.StartOffset <= artifact.SearchText.Length && page.Length <= artifact.SearchText.Length - page.StartOffset);
            }
            catch (Exception failure) when (failure is JsonException or InvalidOperationException or ArgumentException) { return false; }
        }
        var text = Encoding.UTF8.GetBytes(artifact.SearchText);
        var hash = Convert.ToHexStringLower(SHA256.HashData(text));
        if (stage != PipelineStage.Extract) return hash == artifact.ContentHash;
        return artifact.ContentType == "text/plain; charset=utf-8" && artifact.DocumentMetadataJson is null &&
            artifact.ContentHash == candidate.Input.ContentSha256 && (hash == artifact.ContentHash && text.LongLength == candidate.Input.ByteLength ||
            text.LongLength + 3 == candidate.Input.ByteLength &&
            Convert.ToHexStringLower(SHA256.HashData([0xef, 0xbb, 0xbf, .. text])) == artifact.ContentHash);
    }

    private static bool UsesBinaryExtraction(RediscoveredJob candidate) =>
        ExpectedOperation((int)PipelineStage.Extract, candidate.Input.OriginKind == 0, candidate.Input.Extension) != PipelineOperations.ExtractUtf8;

    private async Task<bool> CreateCheckpointSuccessorAsync(FluxKnowledgeDbContext db, IDbContextTransaction transaction,
        RediscoveredJob candidate, SourceActivityEntity activity, IReadOnlyList<VerifiedCheckpointArtifact> verified,
        PhysicalCapture capture, DateTimeOffset now, CancellationToken token, bool replacedUnstartedHandoff = false)
    {
        var predecessor = candidate.Record;
        if (predecessor.CheckpointSupersededAtUtc is not null || predecessor.IsDeleted || predecessor.Revision == long.MaxValue ||
            await db.PipelineRecords.AnyAsync(record => record.SourceIdentityId == predecessor.SourceIdentityId &&
                record.Revision > predecessor.Revision, token).ConfigureAwait(false)) return false;

        await SqlGpuSchedulerStore.AcquireMutationLockAsync(db, transaction.GetDbTransaction(), token).ConfigureAwait(false);
        var jobs = db.Jobs.Where(row => row.PipelineRecordId == predecessor.Id && row.SourceRevision == predecessor.Revision);
        var oldJobIds = jobs.Select(row => row.Id);
        if (await SqlRemovedSourceWork.UnconfirmedJobIds(db).AnyAsync(id => oldJobIds.Contains(id), token).ConfigureAwait(false) ||
            await db.GpuMiniTasks.AnyAsync(task => task.ParentJobId != null && oldJobIds.Contains(task.ParentJobId.Value) &&
                (task.ExecutionState == (int)GpuMiniTaskExecutionState.Ready || task.ExecutionState == (int)GpuMiniTaskExecutionState.Active), token)
                .ConfigureAwait(false) ||
            await db.OutboxMessages.AnyAsync(row => row.PipelineRecordId == predecessor.Id && row.SourceRevision == predecessor.Revision &&
                (row.LeaseOwner != null || row.LeaseExpiresAtUtc != null), token).ConfigureAwait(false) ||
            await db.DocumentPublications.AnyAsync(row => row.PipelineRecordId == predecessor.Id &&
                row.PipelineRecordRevision == predecessor.Revision, token).ConfigureAwait(false)) return false;
        if (!await HasSettledNativeCheckpointHistoryAsync(db, jobs, token,
                replacedUnstartedHandoff ? candidate.Job.Id : null).ConfigureAwait(false)) return false;

        // Document extraction stores the input digest, not a digest of the produced text.
        // A legacy document prefix cannot be copied once a checkpoint in that chain is damaged.
        if (UsesBinaryExtraction(candidate)) verified = [];
        if (verified.Count > (int)PipelineStage.Embed - (int)PipelineStage.Extract) return false;
        var stage = (int)PipelineStage.Extract + verified.Count;
        var operation = ExpectedOperation(stage, candidate.Input.OriginKind == 0, candidate.Input.Extension);
        if (operation is null) return false;

        predecessor.IsDeleted = true;
        predecessor.CheckpointSupersededAtUtc = now;
        // Release the unique current-source binding before inserting the successor. Both writes share the same transaction.
        await db.SaveChangesAsync(token).ConfigureAwait(false);
        var successor = new PipelineRecordEntity
        {
            Id = Guid.NewGuid(), SourceIdentityId = predecessor.SourceIdentityId, SourceRevisionId = predecessor.SourceRevisionId,
            Revision = predecessor.Revision + 1, ContentHash = predecessor.ContentHash, RootLineageRecordId = predecessor.RootLineageRecordId,
            ParentRevisionRecordId = predecessor.Id, CurrentStage = stage, RegisteredAtUtc = now
        };
        db.PipelineRecords.Add(successor);
        await db.SaveChangesAsync(token).ConfigureAwait(false);

        var reused = new List<object>();
        foreach (var verifiedArtifact in verified)
        {
            var artifact = verifiedArtifact.Artifact;
            var adopted = new ArtifactEntity
            {
                Id = Guid.NewGuid(), PipelineRecordId = successor.Id, SourceRevision = successor.Revision,
                Stage = artifact.Stage, ContentHash = artifact.ContentHash, ContentType = artifact.ContentType,
                SearchText = artifact.SearchText, DocumentMetadataJson = artifact.DocumentMetadataJson, CreatedAtUtc = now
            };
            db.Artifacts.Add(adopted);
            if (verifiedArtifact.CanonicalChunks is { } chunks) CopyVerifiedCanonicalChunks(db, chunks, adopted, now);
            EnqueueStage(artifact.Stage, verifiedArtifact.Operation, adopted.Id);
            reused.Add(new { priorArtifactId = artifact.Id, verifiedArtifact.JobId, verifiedArtifact.DeliveryId, artifactId = adopted.Id });
        }
        EnqueueStage(stage, operation, null);
        activity.ResultingPipelineRecordId = successor.Id;
        activity.ResultingPipelineRecordRevision = successor.Revision;
        activity.State = (int)SourceActivityState.Pending;
        activity.Reason = null;
        activity.UpdatedAtUtc = now;
        db.AuditEvents.Add(new AuditEventEntity
        {
            PipelineRecordId = successor.Id, SourceRevisionId = candidate.Input.Id, SourceRootId = candidate.Root.Id,
            EventType = replacedUnstartedHandoff ? "pipeline.rediscovered_unstarted_embedding_replaced" : "pipeline.rediscovered_checkpoint_rewound",
            EventFamily = "pipeline", Severity = "information",
            Actor = "source-reconciliation", CorrelationId = $"source:{candidate.Input.Id:N}", OccurredAtUtc = now,
            DetailsJson = JsonSerializer.Serialize(new
            {
                predecessorId = predecessor.Id, successorId = successor.Id, activityId = activity.Id, stage,
                capture.ScanRequestId, capture.LeaseGeneration, reused
            }, DiscoveryJson)
        });
        await db.SaveChangesAsync(token).ConfigureAwait(false);
        return true;

        void EnqueueStage(int checkpointStage, string checkpointOperation, Guid? adoptedArtifactId)
        {
            var adopted = adoptedArtifactId.HasValue;
            var job = new JobEntity
            {
                Id = Guid.NewGuid(), PipelineRecordId = successor.Id, SourceRevision = successor.Revision,
                Stage = checkpointStage, Operation = checkpointOperation, DueAtUtc = now,
                PublicState = (int)(adopted ? PublicJobState.Completed : PublicJobState.WorkerQueued),
                Reason = adopted ? "checkpoint-adopted" : null
            };
            db.Jobs.Add(job);
            var generation = checkpointStage - (int)PipelineStage.Extract;
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = Guid.NewGuid(), JobId = job.Id, PipelineRecordId = successor.Id, SourceRevision = successor.Revision,
                Stage = checkpointStage, Operation = checkpointOperation, DispatchGeneration = generation,
                IdempotencyKey = SqlPipelineStore.CreateIdempotencyKey(successor.Id, successor.Revision, (PipelineStage)checkpointStage, generation),
                CreatedAtUtc = now, DueAtUtc = now, DispatchedAtUtc = adopted ? now : null, CompletedArtifactId = adoptedArtifactId
            });
        }
    }

    private async Task<bool> HasSettledNativeCheckpointHistoryAsync(FluxKnowledgeDbContext db, IQueryable<JobEntity> jobs,
        CancellationToken token, Guid? provenUnadmittedJobId)
    {
        var owners = await jobs.Where(job => db.EmbeddingGpuRequests.Any(request => request.ParentJobId == job.Id))
            .AsNoTracking().Take(2).ToArrayAsync(token).ConfigureAwait(false);
        if (owners.Length == 0) return true;
        if (owners.Length != 1 || owners[0].Stage != (int)PipelineStage.Embed || embeddingRuntime is null) return false;
        var owner = owners[0];
        if (owner.Id == provenUnadmittedJobId) return true;
        var draft = await db.IndexGenerations.AsNoTracking().SingleOrDefaultAsync(row => row.EmbeddingJobId == owner.Id, token).ConfigureAwait(false);
        if (draft is null) return false;
        var epoch = await db.IndexState.Where(row => row.Id == 1).Select(row => row.CorpusEpoch).SingleAsync(token).ConfigureAwait(false);
        try
        {
            SqlEmbeddingCheckpointStore.ValidateDraft(draft, owner.Id, embeddingRuntime.Profile, epoch);
            // Replaced failed attempts may be historical. An unresolved group must keep its original owner and retry budget.
            _ = await SqlEmbeddingRetry.ReadSettledGpuBindingAsync(db, owner, draft, embeddingRuntime, token,
                repositoryRecovery: true, reuseCheckpointValidation: true).ConfigureAwait(false);
            return true;
        }
        catch (NativeOperationException) { return false; }
        catch (InvalidOperationException exception) when (exception.Message.StartsWith("embedding-checkpoint-", StringComparison.Ordinal))
        {
            return false;
        }
    }
}
