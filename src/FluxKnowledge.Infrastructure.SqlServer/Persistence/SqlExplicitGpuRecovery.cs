using FluxKnowledge.Application.Documents;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence;

internal static class SqlExplicitGpuRecovery
{
    internal sealed record DerivedInputBinding(Guid OwnerId, Guid InputId, Guid BranchId, long BranchGeneration,
        string CompletionReceipt, Guid MemberId, Guid ArtifactId);
    internal static Task<bool> IsMarkedAsync(FluxKnowledgeDbContext context, Guid recordId, Guid? embedJobId, CancellationToken ct) =>
        context.AuditEvents.FromSqlInterpolated($"""
            SELECT * FROM AuditEvents WHERE PipelineRecordId={recordId}
              AND JSON_VALUE(CASE WHEN ISJSON(DetailsJson)=1 THEN DetailsJson ELSE {"{}"} END,'$.requireSettledGpuPublicationProof')={"true"}
              AND ((EventType={"embedding recovery queued"} AND ({embedJobId} IS NULL OR
                    JSON_VALUE(CASE WHEN ISJSON(DetailsJson)=1 THEN DetailsJson ELSE {"{}"} END,'$.jobId')={(embedJobId == null ? null : embedJobId.Value.ToString("D"))}))
                OR (EventType={"pipeline.rediscovered_work_queued"} AND ({embedJobId} IS NULL OR
                    JSON_VALUE(CASE WHEN ISJSON(DetailsJson)=1 THEN DetailsJson ELSE {"{}"} END,'$.embeddingJobId')={(embedJobId == null ? null : embedJobId.Value.ToString("D"))})))
            """).AnyAsync(ct);

    internal static async Task<bool> HasCurrentInputAsync(FluxKnowledgeDbContext context, Guid sourceId, CancellationToken ct,
        Guid? pipelineRecordId = null)
    {
        var source = await context.SourceRevisions.AsNoTracking().SingleOrDefaultAsync(value => value.Id == sourceId, ct);
        if (source is null || source.SuppressedAtUtc != null) return false;
        if (source.OriginKind != 0)
        {
            if (pipelineRecordId is not { } recordId) return false;
            var record = await context.PipelineRecords.AsNoTracking().SingleOrDefaultAsync(row => row.Id == recordId, ct);
            if (record is null || await ReadCurrentDerivedBindingAsync(context, source, record, ct) is not { } binding) return false;
            return await context.AuditEvents.FromSqlInterpolated($"""
                SELECT audit.* FROM AuditEvents audit
                CROSS APPLY (SELECT CASE WHEN ISJSON(audit.DetailsJson)=1 THEN audit.DetailsJson ELSE {"{}"} END) proof([Json])
                WHERE audit.EventType={"pipeline.rediscovered_work_queued"} AND audit.PipelineRecordId={recordId}
                  AND audit.SourceRootId={source.SourceRootId} AND audit.SourceRevisionId={binding.OwnerId}
                  AND JSON_VALUE(proof.Json, '$.requireSettledGpuPublicationProof')={"true"}
                  AND JSON_VALUE(proof.Json, '$.derivedInput.inputId')={binding.InputId.ToString("D")}
                  AND JSON_VALUE(proof.Json, '$.derivedInput.branchId')={binding.BranchId.ToString("D")}
                  AND TRY_CONVERT(bigint, JSON_VALUE(proof.Json, '$.derivedInput.branchGeneration'))={binding.BranchGeneration}
                  AND JSON_VALUE(proof.Json, '$.derivedInput.completionReceipt')={binding.CompletionReceipt}
                  AND JSON_VALUE(proof.Json, '$.derivedInput.memberId')={binding.MemberId.ToString("D")}
                  AND JSON_VALUE(proof.Json, '$.derivedInput.artifactId')={binding.ArtifactId.ToString("D")}
                """).AnyAsync(ct);
        }
        if (!await SqlPhysicalSourceHistory.IsValidAsync(context, source, ct)) return false;
        var root = await context.SourceRootConfigurations.AsNoTracking().SingleAsync(value => value.Id == source.SourceRootId, ct);
        if (root.State != (int)SourceRootState.Enabled || root.FollowLinks) return false;
        if (root.CrawlMode == (int)SourceDiscoveryMode.GitTracked)
            return await SqlGitTextSelection.ReadAsync(context, sourceId, ct) is not null;
        if (!Path.IsPathFullyQualified(source.CanonicalPath)) return false;
        var relative = Path.GetRelativePath(root.CanonicalPath, source.CanonicalPath);
        if (Path.IsPathRooted(relative) || relative is "." or ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return false;
        relative = SqlSourceChangeJournalStore.NormaliseRelative(relative);
        var key = SqlSourceChangeJournalStore.PathKey(relative);
        var entry = await context.SourceInventoryEntries.AsNoTracking().SingleOrDefaultAsync(value => value.SourceRootId == source.SourceRootId && value.PathFingerprint == key, ct);
        if (entry is null || !string.Equals(SqlSourceChangeJournalStore.NormaliseRelative(entry.RelativePath), relative, StringComparison.OrdinalIgnoreCase)) return false;
        return await (from inventory in context.SourceInventoryEntries
            join scan in context.SourceRootScanStates on inventory.SourceRootId equals scan.SourceRootId
            join artifact in context.SourceArtifacts on inventory.SourceArtifactId equals artifact.Id
            where inventory.Id == entry.Id && inventory.SourceRootId == source.SourceRootId && inventory.SourceRevisionId == source.Id &&
                inventory.BaselineEpoch == scan.BaselineEpoch && !inventory.IsDirectory && !inventory.IsAncestor &&
                artifact.SourceRevisionId == source.Id && artifact.ContentSha256 == source.ContentSha256 && artifact.ByteLength == source.ByteLength &&
                artifact.ReferenceCount > 0 && artifact.ChecksumVerifiedAtUtc != default
            select inventory.Id).AnyAsync(ct);
    }

    internal static IQueryable<Guid> PendingDerivedOwnerIds(FluxKnowledgeDbContext context, Guid rootId) =>
        context.Database.SqlQuery<Guid>($"""
            SELECT DISTINCT owner.Id AS [Value]
            FROM SourceRevisions AS input
            INNER JOIN SourceRevisions AS owner ON owner.Id=input.ParentSourceRevisionId AND owner.SourceRootId=input.SourceRootId
            INNER JOIN PipelineRecords AS record ON record.SourceRevisionId=input.Id AND record.IsDeleted=0 AND record.CompletionCriteriaMet=0
            WHERE owner.SourceRootId={rootId} AND owner.OriginKind=0 AND owner.SuppressedAtUtc IS NULL
              AND input.OriginKind=2 AND input.SuppressedAtUtc IS NULL AND input.Classification={DocumentProcessingInput.VisioClassification}
              AND record.CurrentStage IN ({(int)PipelineStage.Embed},{(int)PipelineStage.Publish})
              AND EXISTS (
                 SELECT 1 FROM AuditEvents AS audit
                 CROSS APPLY (SELECT CASE WHEN ISJSON(audit.DetailsJson)=1 THEN audit.DetailsJson ELSE {"{}"} END) proof([Json])
                 WHERE audit.PipelineRecordId=record.Id AND audit.SourceRootId=owner.SourceRootId AND audit.SourceRevisionId=owner.Id
                   AND audit.EventType={"pipeline.rediscovered_work_queued"}
                   AND JSON_VALUE(proof.Json, '$.requireSettledGpuPublicationProof')={"true"}
                   AND TRY_CONVERT(uniqueidentifier, JSON_VALUE(proof.Json, '$.derivedInput.inputId'))=input.Id)
            """);

    internal static async Task<DerivedInputBinding?> ReadCurrentDerivedBindingAsync(FluxKnowledgeDbContext context,
        SourceRevisionEntity input, PipelineRecordEntity record, CancellationToken ct)
    {
        if (input.OriginKind != 2 || input.SuppressedAtUtc is not null ||
            input.Classification != DocumentProcessingInput.VisioClassification || record.IsDeleted ||
            record.SourceRevisionId != input.Id || record.ContentHash != input.ContentSha256)
            return null;
        SqlRetainedPublicationBinding? binding;
        try { binding = await SqlRetainedPublicationBinding.ReadAsync(context, record, ct).ConfigureAwait(false); }
        catch (InvalidOperationException error) when (error.Message is "document-publication-source-unavailable" or
            "The document publication has no exact completed retained-processor binding." or "document-recovery-binding-stale")
        { return null; }
        if (binding is null || binding.Owner.Id != input.ParentSourceRevisionId || binding.Owner.OriginKind != 0 ||
            binding.Owner.ContentSha256 != input.ContentSha256 || binding.Owner.ByteLength != input.ByteLength ||
            binding.Branch.CompletionReceiptFingerprint is not { } receipt || binding.Branch.LeaseGeneration <= 0 ||
            binding.ChildActivity.ActivityKind != (int)SourceActivityKind.DocumentParsing ||
            binding.ChildActivity.ExecutionClass != (int)ExecutionClass.InProcess ||
            binding.ChildActivity.ProcessorVersion != DocumentProcessingInput.VisioProcessorVersion ||
            binding.ChildActivity.DescriptorFingerprint != DocumentProcessingInput.VisioProcessorFingerprint ||
            binding.ChildArtifact.ReferenceCount <= 0 || binding.ChildArtifact.ChecksumVerifiedAtUtc == default)
            return null;
        var root = await context.SourceRootConfigurations.AsNoTracking().SingleAsync(row => row.Id == input.SourceRootId, ct).ConfigureAwait(false);
        if (!await SqlSourceWorkRecovery.HasCurrentPhysicalRecoveryCaptureAsync(context, root, binding.Owner, ct).ConfigureAwait(false) ||
            !await HasCurrentInputAsync(context, binding.Owner.Id, ct).ConfigureAwait(false))
            return null;
        return new(binding.Owner.Id, input.Id, binding.Branch.Id, binding.Branch.LeaseGeneration, receipt, binding.Member.Id, binding.ChildArtifact.Id);
    }
}
