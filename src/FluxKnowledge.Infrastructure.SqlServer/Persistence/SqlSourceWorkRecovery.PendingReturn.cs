using System.Text.Json;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Domain.Jobs;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence;

public sealed partial class SqlSourceWorkRecovery
{
    private static IQueryable<SourceRevisionEntity> PendingReturnCandidates(FluxKnowledgeDbContext db) =>
        // The general root index covers path membership. Return cleanup only needs the small suppressed set.
        db.SourceRevisions.FromSqlRaw("""
            SELECT * FROM [dbo].[SourceRevisions] WITH (INDEX([IX_SourceRevisions_SuppressedPhysical]))
            WHERE [OriginKind] = 0 AND [SuppressedAtUtc] IS NOT NULL
            """).Where(source =>
            source.SourceRoot.State == (int)SourceRootState.Enabled && !source.SourceRoot.FollowLinks &&
            source.SourceRoot.CrawlMode == (int)SourceDiscoveryMode.Filesystem &&
            source.CurrentDiscoveryEvidenceJson != null &&
            source.CurrentDiscoveryEvidenceJson.Contains("\"returnAwaitingCleanup\":true"));

    private async Task<Guid?> ReleasePendingReturnAsync(FluxKnowledgeDbContext db, IDbContextTransaction transaction,
        Guid sourceId, CancellationToken token)
    {
        var source = await PendingReturnCandidates(db).Include(row => row.SourceRoot).SingleOrDefaultAsync(row => row.Id == sourceId, token)
            .ConfigureAwait(false);
        if (source is null) return null;
        var root = source.SourceRoot;
        if (!admission.IsAdmitted(root.Id, root.ConfigurationRevision)) return null;
        var now = clock.GetUtcNow();
        var configuration = SqlSourceRemovalReconciler.Restore(root);
        var capture = await ReadCurrentCaptureAsync(db, root, configuration, source, token).ConfigureAwait(false);
        if (capture is not { ReturnAwaitingCleanup: true } || capture.ObservedAt <= source.SuppressedAtUtc || capture.ObservedAt > now) return null;
        var relative = Path.GetRelativePath(root.CanonicalPath, source.CanonicalPath);
        if (!await HasRetainedArtifactAsync(db, source, token).ConfigureAwait(false) ||
            await HasConflictingRediscoveryEvidenceAsync(db, source, relative, capture, token).ConfigureAwait(false) ||
            await HasOutstandingSourceExecutionAsync(db, source.Id, token).ConfigureAwait(false))
            return null;
        try
        {
            using var observation = observations.Open(configuration, relative);
            if (!MatchesCapture(observation.Observation, capture)) return null;
            source.SuppressedAtUtc = null;
            source.RetentionEvidenceJson = null;
            source.CurrentDiscoveryEvidenceJson = JsonSerializer.Serialize(
                capture with { ObservedAt = now, ReturnAwaitingCleanup = false }, DiscoveryJson);
            OperatorEventAppender.Add(db, OperatorEventDraft.SourceUpdated(root.Id, null, source.Id,
                $"source:{source.Id:N}", new { reason = "source-return-after-cleanup", revision = source.Revision }));
            await SqlPublishedPassageSelection.AdvanceVersionAsync(db, now, token, [new(3, root.Id)]).ConfigureAwait(false);
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            observation.ValidateCurrent();
            await transaction.CommitAsync(token).ConfigureAwait(false);
            return root.Id;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool MatchesCapture(SourceFileObservation current, PhysicalCapture capture) =>
        current.LinkCount == 1 && current.Identity == capture.StableSourceIdentity && current.ByteLength == capture.ByteLength &&
        current.LastWriteTicks == capture.LastWriteAtUtc.UtcDateTime.ToFileTimeUtc();

    internal static async Task<bool> HasOutstandingSourceExecutionAsync(FluxKnowledgeDbContext db, Guid physicalId, CancellationToken token)
    {
        var inputs = db.SourceRevisions.Where(input => input.Id == physicalId ||
            input.OriginKind != 0 && input.ParentSourceRevision != null && input.ParentSourceRevision.SourceRootId == input.SourceRootId &&
            (input.ParentSourceRevisionId == physicalId || input.OriginKind != 1 && input.ParentSourceRevision.OriginKind == 1 &&
             input.ParentSourceRevision.ParentSourceRevisionId == physicalId)).Select(input => input.Id);
        var unconfirmed = SqlRemovedSourceWork.UnconfirmedJobIds(db);
        return await db.Jobs.AnyAsync(job => job.PipelineRecord.SourceRevisionId != null &&
                inputs.Contains(job.PipelineRecord.SourceRevisionId.Value) && !job.PipelineRecord.IsDeleted &&
                !job.PipelineRecord.CompletionCriteriaMet && job.SourceRevision == job.PipelineRecord.Revision &&
                (job.PublicState == (int)PublicJobState.WorkerProcessing || job.PublicState == (int)PublicJobState.GpuProcessing ||
                 job.LeaseOwner != null || job.LeaseExpiresAtUtc != null ||
                 unconfirmed.Contains(job.Id) || db.OutboxMessages.Any(message => message.JobId == job.Id &&
                     message.DispatchedAtUtc == null && (message.LeaseOwner != null || message.LeaseExpiresAtUtc != null))),
            token).ConfigureAwait(false) ||
            await db.SourceProcessorBranches.AnyAsync(branch => inputs.Contains(branch.SourceRevisionId) &&
                branch.State == (int)RetainedProcessorBranchState.Running, token).ConfigureAwait(false);
    }
}
