using FluxKnowledge.Application.Sources;
using FluxKnowledge.Application.Documents;
using FluxKnowledge.Application.Workers;
using FluxKnowledge.Domain.Jobs;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Configurations;
using Microsoft.EntityFrameworkCore;

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence;

/// <summary>Current status excludes a policy predecessor only when its exact retained binding has a recognised durable successor.</summary>
public static class SqlCurrentSourceActivities
{
    /// <summary>Legacy pending text without an admitted successor or executable binding needs explicit retained-policy assessment.</summary>
    public static IQueryable<Guid> UnadmittedLegacyTextIds(FluxKnowledgeDbContext context) =>
        from activity in context.SourceActivities.AsNoTracking()
        join revision in context.SourceRevisions.AsNoTracking() on activity.SourceRevisionId equals revision.Id
        where revision.OriginKind == 0 && revision.SuppressedAtUtc == null &&
            (revision.Classification == "Unknown" || revision.Classification == "DeferredPolicy") &&
            activity.ActivityKind == (int)SourceActivityKind.TextExtraction && activity.ExecutionClass == (int)ExecutionClass.InProcess &&
            activity.ProcessorVersion == "phase-3a-v1" && activity.DescriptorFingerprint == SourceActivityEntity.LegacyDescriptorFingerprint &&
            activity.State == (int)SourceActivityState.Pending && activity.AttemptCount == 0 && activity.LastAttemptAtUtc == null &&
            activity.RequiredCapability == null && activity.Reason == null && activity.ResultingPipelineRecordId == null &&
            EF.Functions.Collate(activity.InputFingerprint, SchemaConfiguration.SchedulerFenceCollation) ==
                EF.Functions.Collate(revision.ContentSha256, SchemaConfiguration.SchedulerFenceCollation) &&
            !context.PipelineRecords.Any(record => record.SourceRevisionId == revision.Id) &&
            !context.SourceProcessorBranches.Any(branch => branch.SourceRevisionId == revision.Id) &&
            // Pending and Deferred states are disjoint. Keep the owner lookup
            // keyed by revision/state without a redundant self-ID inequality.
            !context.SourceActivities.Any(owner => owner.SourceRevisionId == revision.Id &&
                (owner.State == (int)SourceActivityState.DeferredPolicy || owner.State == (int)SourceActivityState.DeferredUnsupported)) &&
            !context.SourceActivities.Any(successor => successor.SourceRevisionId == revision.Id &&
                (successor.ProcessorVersion == RetainedDefaultPolicy.Version && successor.DescriptorFingerprint == RetainedDefaultPolicy.TextFingerprint ||
                 successor.ProcessorVersion == RetainedDefaultPolicy.UnsupportedBinary.ProcessorVersion &&
                 successor.DescriptorFingerprint == RetainedDefaultPolicy.UnsupportedBinary.ProcessorFingerprint))
        select activity.Id;

    public static IQueryable<SourceActivityEntity> Query(FluxKnowledgeDbContext context)
    {
        var documentRecoveries = ReadDocumentRecoveryResolutions(context);
        var recoveredManualFailureIds =
            from proof in documentRecoveries
            join origin in ReadManualOrigins(context) on proof.RecoveryActivityId equals origin.RecoveryActivityId
            select origin.FailedActivityId;
        return QueryWithDirectRecoveryExclusions(context, documentRecoveries)
            .Where(activity => activity.State != (int)SourceActivityState.FailedTerminal ||
                !recoveredManualFailureIds.Contains(activity.Id));
    }

    internal static IQueryable<SourceActivityEntity> QueryWithoutDocumentInputs(FluxKnowledgeDbContext context) =>
        // Manual failure proof requires the activity's own revision to be a document input.
        QueryWithDirectRecoveryExclusions(context, ReadDocumentRecoveryResolutions(context))
            .Where(activity => activity.SourceRevision.OriginKind != 2);

    private static IQueryable<SourceActivityEntity> QueryWithDirectRecoveryExclusions(
        FluxKnowledgeDbContext context, IQueryable<DocumentRecoveryResolution> documentRecoveries) =>
        context.SourceActivities.AsNoTracking()
        .Where(activity => activity.State != (int)FluxKnowledge.Domain.Sources.SourceActivityState.CancelledSuperseded || activity.Reason != RetainedDefaultPolicy.RelationshipKind)
        .Where(activity => !context.SourceActivityRelations.Any(relation =>
            relation.PredecessorActivityId == activity.Id && relation.RelationshipKind == RetainedDefaultPolicy.RelationshipKind &&
            relation.ReasonCode == RetainedDefaultPolicy.Version && context.SourceActivities.Any(successor =>
                successor.Id == relation.SuccessorActivityId && successor.SourceRevisionId == activity.SourceRevisionId &&
                successor.InputFingerprint == activity.InputFingerprint &&
                (successor.ProcessorVersion == RetainedDefaultPolicy.Version && successor.DescriptorFingerprint == RetainedDefaultPolicy.TextFingerprint ||
                 successor.ProcessorVersion == RetainedDefaultPolicy.UnsupportedBinary.ProcessorVersion && successor.DescriptorFingerprint == RetainedDefaultPolicy.UnsupportedBinary.ProcessorFingerprint ||
                 successor.ProcessorVersion == OoxmlStructuralTextProcessor.Capability.ProcessorVersion && successor.DescriptorFingerprint == OoxmlStructuralTextProcessor.Capability.ProcessorFingerprint ||
                 successor.ProcessorVersion == OoxmlStructuralTextProcessor.PreviousProcessorVersion && successor.DescriptorFingerprint == OoxmlStructuralTextProcessor.PreviousProcessorFingerprint || successor.ProcessorVersion == OoxmlStructuralTextProcessor.Version3ProcessorVersion && successor.DescriptorFingerprint == OoxmlStructuralTextProcessor.Version3ProcessorFingerprint ||
                 successor.ProcessorVersion == MediaMetadataRetainedProcessor.Capability.ProcessorVersion && successor.DescriptorFingerprint == MediaMetadataRetainedProcessor.Capability.ProcessorFingerprint ||
                 successor.ProcessorVersion == ZipArchiveRetainedProcessor.Capability.ProcessorVersion && successor.DescriptorFingerprint == ZipArchiveRetainedProcessor.Capability.ProcessorFingerprint ||
                 successor.ProcessorVersion == TarArchiveRetainedProcessor.Capability.ProcessorVersion && successor.DescriptorFingerprint == TarArchiveRetainedProcessor.Capability.ProcessorFingerprint ||
                 successor.ProcessorVersion == RetainedCsharpCodeProcessor.ProcessorVersion && successor.DescriptorFingerprint == RetainedCsharpCodeProcessor.Capability.ProcessorFingerprint))))
        .Where(activity => !documentRecoveries.Any(proof => proof.PredecessorActivityId == activity.Id));

    internal static IQueryable<Guid> ResolvedDocumentRecoveryPredecessors(FluxKnowledgeDbContext context) =>
        ReadDocumentRecoveryResolutions(context).Select(proof => proof.PredecessorActivityId);

    private static IQueryable<DocumentRecoveryResolution> ReadDocumentRecoveryResolutions(FluxKnowledgeDbContext context) =>
        from relation in context.SourceActivityRelations.AsNoTracking()
        join prior in context.SourceActivities on relation.PredecessorActivityId equals prior.Id
        join successor in context.SourceActivities on relation.SuccessorActivityId equals successor.Id
        join input in context.SourceRevisions on successor.SourceRevisionId equals input.Id
        join priorInput in context.SourceRevisions on prior.SourceRevisionId equals priorInput.Id
        join owner in context.SourceRevisions on input.ParentSourceRevisionId equals (Guid?)owner.Id
        join publication in context.DocumentPublications on owner.Id equals publication.OwnerSourceRevisionId
        join record in context.PipelineRecords on successor.ResultingPipelineRecordId equals (Guid?)record.Id
        join member in context.SourceProcessorBranchMembers on (Guid?)input.Id equals member.ChildSourceRevisionId
        join branch in context.SourceProcessorBranches on member.BranchId equals branch.Id
        join ownerActivity in context.SourceActivities on branch.SourceActivityId equals ownerActivity.Id
        where relation.RelationshipKind == DocumentProcessingInput.DocumentRecoveryChildRelationship && relation.ReasonCode == DocumentProcessingInput.DocumentRecoveryVersion &&
            successor.State == (int)SourceActivityState.Completed && successor.InputFingerprint == prior.InputFingerprint &&
            input.SuppressedAtUtc == null && input.OriginKind == 2 &&
            EF.Functions.Collate(input.ContentSha256, SchemaConfiguration.SchedulerFenceCollation) == EF.Functions.Collate(successor.InputFingerprint, SchemaConfiguration.SchedulerFenceCollation) &&
            priorInput.ParentSourceRevisionId == owner.Id && priorInput.SourceRootId == input.SourceRootId && priorInput.ContentSha256 == input.ContentSha256 &&
            owner.SuppressedAtUtc == null && owner.ContentSha256 == input.ContentSha256 && owner.SourceRootId == input.SourceRootId &&
            record.Revision == successor.ResultingPipelineRecordRevision && record.SourceRevisionId == input.Id && record.CompletionCriteriaMet && !record.IsDeleted &&
            record.ContentHash == input.ContentSha256 && publication.DocumentInputSourceRevisionId == input.Id &&
            publication.PipelineRecordId == record.Id && publication.PipelineRecordRevision == record.Revision && publication.SourceProcessorBranchId == branch.Id &&
            member.ChildSourceActivityId == successor.Id && member.Disposition == "completed" && member.ByteLength == input.ByteLength &&
            branch.State == (int)RetainedProcessorBranchState.Completed && branch.SourceRevisionId == owner.Id &&
            EF.Functions.Collate(branch.InputSha256, SchemaConfiguration.SchedulerFenceCollation) == EF.Functions.Collate(input.ContentSha256, SchemaConfiguration.SchedulerFenceCollation) &&
            EF.Functions.Collate(branch.ProcessorFingerprint, SchemaConfiguration.SchedulerFenceCollation) == EF.Functions.Collate(publication.ProcessorFingerprint, SchemaConfiguration.SchedulerFenceCollation) && branch.CompletedMemberCount == 1 &&
            (branch.ProcessorFingerprint == ImageDocumentInputProcessor.Capability.ProcessorFingerprint || branch.ProcessorFingerprint == PdfDocumentProcessor.Capability.ProcessorFingerprint) &&
            ownerActivity.SourceRevisionId == owner.Id &&
            EF.Functions.Collate(ownerActivity.InputFingerprint, SchemaConfiguration.SchedulerFenceCollation) == EF.Functions.Collate(owner.ContentSha256, SchemaConfiguration.SchedulerFenceCollation) &&
            EF.Functions.Collate(ownerActivity.ProcessorVersion, SchemaConfiguration.SchedulerFenceCollation) == EF.Functions.Collate(branch.ProcessorVersion, SchemaConfiguration.SchedulerFenceCollation) &&
            EF.Functions.Collate(ownerActivity.DescriptorFingerprint, SchemaConfiguration.SchedulerFenceCollation) ==
                EF.Functions.Collate(DocumentProcessingInput.DocumentRecoveryActivityPrefix + ownerActivity.Id.ToString().Replace("-", "").ToLower(), SchemaConfiguration.SchedulerFenceCollation) &&
            context.Jobs.Where(job => job.PipelineRecordId == record.Id && job.SourceRevision == record.Revision &&
                job.PublicState == (int)PublicJobState.Completed && job.Stage >= (int)PipelineStage.Extract && job.Stage <= (int)PipelineStage.Publish)
                .Select(job => job.Stage).Distinct().Count() == 5
        select new DocumentRecoveryResolution { PredecessorActivityId = prior.Id, RecoveryActivityId = ownerActivity.Id };

    private static IQueryable<ManualOrigin> ReadManualOrigins(FluxKnowledgeDbContext context) =>
        context.Database.SqlQueryRaw<ManualOrigin>(ReadManualOriginsSql);

    // The guarded recovery binding carries the single original manual
    // failure through any number of source returns. Re-check its actual
    // first relation and unchanged owner before dropping the current issue.
    private static readonly string ReadManualOriginsSql = $$"""
            SELECT recovery.Id AS RecoveryActivityId, failed.Id AS FailedActivityId
            FROM dbo.SourceActivities recovery
            CROSS APPLY (VALUES(CASE WHEN ISJSON(recovery.AttemptEvidenceJson) = 1 THEN recovery.AttemptEvidenceJson ELSE N'[]' END)) proof(Json)
            JOIN dbo.SourceActivities failed ON failed.Id = TRY_CONVERT(uniqueidentifier, JSON_VALUE(proof.Json, '$.binding.manualAncestor.failedActivityId'))
            JOIN dbo.SourceActivityRelations firstEdge ON firstEdge.PredecessorActivityId = failed.Id AND
                firstEdge.SuccessorActivityId = TRY_CONVERT(uniqueidentifier, JSON_VALUE(proof.Json, '$.binding.manualAncestor.firstSuccessorActivityId'))
            JOIN dbo.SourceActivities firstChild ON firstChild.Id = firstEdge.SuccessorActivityId
            JOIN dbo.SourceRevisions firstInput ON firstInput.Id = firstChild.SourceRevisionId
            JOIN dbo.SourceRevisions failedInput ON failedInput.Id = failed.SourceRevisionId
            JOIN dbo.Jobs failedJob ON failedJob.Id = TRY_CONVERT(uniqueidentifier, JSON_VALUE(proof.Json, '$.binding.manualAncestor.failedJobId'))
            WHERE JSON_VALUE(proof.Json, '$.binding.failureReason') = N'source-removed'
              AND firstEdge.RelationshipKind = N'{{DocumentProcessingInput.DocumentRecoveryChildRelationship}}'
              AND firstEdge.ReasonCode = N'{{DocumentProcessingInput.DocumentRecoveryVersion}}'
              AND failed.State = {{(int)SourceActivityState.FailedTerminal}}
              AND failed.Reason = JSON_VALUE(proof.Json, '$.binding.manualAncestor.failureReason')
              AND failedJob.Reason = failed.Reason AND failedJob.PublicState = {{(int)PublicJobState.Failed}}
              AND failedJob.Stage = {{(int)PipelineStage.Extract}} AND failedJob.Operation = N'{{PipelineOperations.ExtractDocument}}'
              AND failedJob.PipelineRecordId = failed.ResultingPipelineRecordId AND failedJob.SourceRevision = failed.ResultingPipelineRecordRevision
              AND firstChild.State = {{(int)SourceActivityState.CancelledSuperseded}} AND firstChild.Reason = N'source-removed'
              AND firstInput.OriginKind = 2 AND failedInput.OriginKind = 2 AND firstInput.SourceRootId = failedInput.SourceRootId
              AND firstInput.ParentSourceRevisionId = recovery.SourceRevisionId AND failedInput.ParentSourceRevisionId = recovery.SourceRevisionId
              AND failedInput.ContentSha256 COLLATE {{SchemaConfiguration.SchedulerFenceCollation}} = recovery.InputFingerprint
              AND firstInput.ContentSha256 COLLATE {{SchemaConfiguration.SchedulerFenceCollation}} = recovery.InputFingerprint
            """;

    private sealed class DocumentRecoveryResolution
    {
        public Guid PredecessorActivityId { get; init; }
        public Guid RecoveryActivityId { get; init; }
    }

    private sealed class ManualOrigin
    {
        public Guid RecoveryActivityId { get; init; }
        public Guid FailedActivityId { get; init; }
    }
}
