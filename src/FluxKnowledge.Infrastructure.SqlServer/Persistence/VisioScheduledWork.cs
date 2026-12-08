using FluxKnowledge.Application.Documents;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using Microsoft.Data.SqlClient;
using System.Data;

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence;

internal sealed record VisioScheduledWork(
    DocumentReprocessRequest Request, Guid RootId, long RootConfigurationRevision, Guid BranchId,
    long BranchGeneration, Guid MemberId, Guid InputId, Guid ActivityId, byte[] ActivityGeneration,
    bool IsLinked, VisioScheduledDelivery? Delivery, bool DrainExpired = false);

internal sealed record VisioScheduledDelivery(Guid RecordId, long RecordRevision, Guid JobId, long JobLeaseGeneration,
    Guid DispatchId, long DispatchGeneration, long DispatchLeaseGeneration);

internal static class VisioScheduledClaimFence
{
    internal const string PrivateInputProofRequired = "visio-private-input-proof-required";

    internal static IQueryable<JobEntity> WithNativeCleanupProof(FluxKnowledgeDbContext context) =>
        context.Jobs.Where(job => job.ErrorDetails == null || job.ErrorDetails != PrivateInputProofRequired);

    internal static string HasNativeCleanupProof(string job) =>
        $"({job}.[ErrorDetails] IS NULL OR {job}.[ErrorDetails] <> N'{PrivateInputProofRequired}')";

    // Both durable leases use the selected activity generation and exact source binding under the publication fence.
    internal static string Predicate(string recordId) => $$"""
        AND EXISTS (
            SELECT 1 FROM [PipelineRecords] [record]
            INNER JOIN [SourceRevisions] [input] ON [record].[SourceRevisionId] = [input].[Id]
            INNER JOIN [SourceRevisions] [owner] ON [input].[ParentSourceRevisionId] = [owner].[Id]
            INNER JOIN [SourceRootConfigurations] [root] ON [owner].[SourceRootId] = [root].[Id]
            INNER JOIN [SourceProcessorBranches] [branch] ON [branch].[SourceRevisionId] = [owner].[Id]
            INNER JOIN [SourceProcessorBranchMembers] [member] ON [member].[BranchId] = [branch].[Id]
            INNER JOIN [SourceActivities] [activity] ON [member].[ChildSourceActivityId] = [activity].[Id]
            INNER JOIN [SourceActivities] [preparation] ON [branch].[SourceActivityId] = [preparation].[Id]
            WHERE [record].[Id] = {{recordId}} AND [record].[Id] = @selectedRecord AND [record].[Revision] = @selectedRecordRevision
              AND [record].[IsDeleted] = 0 AND [record].[CurrentStage] = @selectedExtract
              AND [record].[ContentHash] = @selectedHash AND [input].[Id] = @selectedInput
              AND [input].[ContentSha256] = @selectedHash AND [input].[SuppressedAtUtc] IS NULL
              AND [input].[Classification] = @selectedClassification AND [input].[Extension] = N'.vsdx' AND [input].[OriginKind] = 2
              AND [owner].[Id] = @selectedOwner AND [owner].[ContentSha256] = @selectedHash AND [owner].[OriginKind] = 0
              AND [owner].[Extension] = N'.vsdx' AND [owner].[SuppressedAtUtc] IS NULL
              AND [input].[SourceRootId] = [root].[Id] AND [root].[Id] = @selectedRoot
              AND [root].[ConfigurationRevision] = @selectedRootConfig AND [root].[State] = @sourceRootEnabled
              AND [branch].[Id] = @selectedBranch AND [branch].[InputSha256] = @selectedHash
              AND [branch].[LeaseGeneration] = @selectedBranchGeneration AND [branch].[State] = 2
              AND [branch].[ProcessorFingerprint] = @selectedParentFingerprint AND [branch].[ProcessorVersion] = @selectedParentVersion
              AND [member].[Id] = @selectedMember AND [member].[ChildSourceRevisionId] = @selectedInput AND [member].[Disposition] = N'completed'
              AND [activity].[Id] = @selectedActivity AND [activity].[SourceRevisionId] = @selectedInput
              AND [activity].[RowVersion] = @selectedActivityGeneration AND [activity].[State] IN (@selectedPending, @selectedRunning, @selectedRetry)
              AND [activity].[ActivityKind] = @selectedDocumentParsing AND [activity].[ExecutionClass] = @selectedInProcess
              AND [activity].[InputFingerprint] COLLATE Latin1_General_100_BIN2 = @selectedHash
              AND [activity].[ProcessorVersion] = @selectedChildVersion AND [activity].[DescriptorFingerprint] = @selectedChildFingerprint
              AND [activity].[ResultingPipelineRecordId] = [record].[Id] AND [activity].[ResultingPipelineRecordRevision] = [record].[Revision]
              AND [preparation].[SourceRevisionId] = [owner].[Id]
              AND ([preparation].[DescriptorFingerprint] <> @selectedGuidedFingerprint OR
                ([root].[FollowLinks] = 0 AND [root].[ConfigurationRevision] > 0 AND
                 [preparation].[InputFingerprint] COLLATE Latin1_General_100_BIN2 = @selectedHash AND EXISTS (
                    SELECT 1 FROM OPENJSON(CASE WHEN ISJSON([preparation].[AttemptEvidenceJson]) = 1 THEN [preparation].[AttemptEvidenceJson] END) [proof]
                    WHERE [proof].[key] = N'configurationRevision'
                    HAVING COUNT(*) = 1 AND MIN([proof].[type]) = 2 AND
                        MIN(TRY_CONVERT(bigint, [proof].[value])) = [root].[ConfigurationRevision])))
              AND NOT EXISTS (SELECT 1 FROM [DocumentPublications] [publication] WHERE [publication].[OwnerSourceRevisionId] = [owner].[Id]))
        """;

    internal static void AddParameters(SqlCommand command, VisioScheduledWork work)
    {
        var delivery = work.Delivery!;
        void Add(string name, SqlDbType type, object value) => command.Parameters.Add(name, type).Value = value;
        Add("@selectedOwner", SqlDbType.UniqueIdentifier, work.Request.SourceRevisionId.Value);
        Add("@selectedRoot", SqlDbType.UniqueIdentifier, work.RootId);
        Add("@selectedRootConfig", SqlDbType.BigInt, work.RootConfigurationRevision);
        Add("@selectedBranch", SqlDbType.UniqueIdentifier, work.BranchId);
        Add("@selectedBranchGeneration", SqlDbType.BigInt, work.BranchGeneration);
        Add("@selectedMember", SqlDbType.UniqueIdentifier, work.MemberId);
        Add("@selectedInput", SqlDbType.UniqueIdentifier, work.InputId);
        Add("@selectedActivity", SqlDbType.UniqueIdentifier, work.ActivityId);
        Add("@selectedActivityGeneration", SqlDbType.Binary, work.ActivityGeneration);
        Add("@selectedRecord", SqlDbType.UniqueIdentifier, delivery.RecordId);
        Add("@selectedRecordRevision", SqlDbType.BigInt, delivery.RecordRevision);
        Add("@selectedJob", SqlDbType.UniqueIdentifier, delivery.JobId);
        Add("@selectedJobGeneration", SqlDbType.BigInt, delivery.JobLeaseGeneration);
        Add("@selectedDispatch", SqlDbType.UniqueIdentifier, delivery.DispatchId);
        Add("@selectedDispatchGeneration", SqlDbType.BigInt, delivery.DispatchGeneration);
        Add("@selectedDispatchLeaseGeneration", SqlDbType.BigInt, delivery.DispatchLeaseGeneration);
        Add("@selectedHash", SqlDbType.VarChar, work.Request.ExpectedInputSha256);
        Add("@selectedClassification", SqlDbType.NVarChar, DocumentProcessingInput.VisioClassification);
        Add("@selectedParentFingerprint", SqlDbType.NVarChar, DocumentProcessingInput.Visio.ParentProcessorFingerprint);
        Add("@selectedParentVersion", SqlDbType.NVarChar, DocumentProcessingInput.Visio.ParentProcessorVersion);
        Add("@selectedChildFingerprint", SqlDbType.NVarChar, DocumentProcessingInput.VisioProcessorFingerprint);
        Add("@selectedChildVersion", SqlDbType.NVarChar, DocumentProcessingInput.VisioProcessorVersion);
        Add("@selectedGuidedFingerprint", SqlDbType.NVarChar, SqlGuidedRetainedBinding.Fingerprint);
        Add("@selectedExtract", SqlDbType.Int, (int)PipelineStage.Extract);
        Add("@selectedPending", SqlDbType.Int, (int)SourceActivityState.Pending);
        Add("@selectedRunning", SqlDbType.Int, (int)SourceActivityState.Running);
        Add("@selectedRetry", SqlDbType.Int, (int)SourceActivityState.FailedRetryable);
        Add("@selectedDocumentParsing", SqlDbType.Int, (int)SourceActivityKind.DocumentParsing);
        Add("@selectedInProcess", SqlDbType.Int, (int)ExecutionClass.InProcess);
    }
}
