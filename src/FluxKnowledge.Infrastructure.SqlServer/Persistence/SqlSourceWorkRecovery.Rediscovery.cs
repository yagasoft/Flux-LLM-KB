using System.Data;
using System.Text.Json;
using FluxKnowledge.Application.Contracts;
using FluxKnowledge.Application.Documents;
using FluxKnowledge.Application.Gpu;
using FluxKnowledge.Application.Indexing;
using FluxKnowledge.Application.IntegrationV1;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Application.Workers;
using FluxKnowledge.Domain.Gpu;
using FluxKnowledge.Domain.Jobs;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Configurations;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using FluxKnowledge.Integrations.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence;

public sealed partial class SqlSourceWorkRecovery
{
    private const string Removed = "source-removed";
    private const int RediscoveryPageSize = 16;
    private static readonly TimeSpan RediscoveryFallbackInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RediscoveryRetryDelay = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions DiscoveryJson = new(JsonSerializerDefaults.Web);

    private async Task ResumeRediscoveredWorkAsync(CancellationToken token)
    {
        if (!await _progress.RediscoveryOwner.WaitAsync(0, token).ConfigureAwait(false)) return;
        var restored = false;
        try
        {
            var now = clock.GetUtcNow();
            if (now < _progress.RediscoveryRetryAt || admission.ReadAdmittedRoots().Count == 0) return;
            var sweep = _progress.ActiveRediscovery ??= _progress.StartRediscovery(now);
            if (sweep is null) return;

            await using var lookup = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
            var query = RediscoveryCandidates(lookup).Select(candidate => new { Id = candidate.Job.Id, RootId = candidate.Input.SourceRootId, Kind = RediscoveryKind.Job })
                .Concat(UnboundCandidates(lookup).Select(candidate => new { Id = candidate.Activity.Id, RootId = candidate.Input.SourceRootId, Kind = RediscoveryKind.Activity }))
                .Concat(PendingReturnCandidates(lookup).Select(candidate => new { candidate.Id, RootId = candidate.SourceRootId, Kind = RediscoveryKind.Source }));
            if (sweep.RootId is { } rootId)
                query = query.Where(candidate => candidate.RootId == rootId);
            if (sweep.After is { } after)
                query = query.Where(candidate => candidate.Id.CompareTo(after) > 0);
            var page = await query.TagWith("source-rediscovery-candidate-page").OrderBy(candidate => candidate.Id)
                .Take(RediscoveryPageSize).ToArrayAsync(token).ConfigureAwait(false);
            foreach (var item in page)
            {
                try
                {
                    restored |= await lookup.Database.CreateExecutionStrategy()
                        .ExecuteAsync(() => ResumeRediscoveredWorkOnceAsync(item.Id, item.Kind, token)).ConfigureAwait(false);
                }
                finally
                {
                    // Let later candidates progress after an individual failure. The
                    // failed row still has its durable proofs and is revisited on fallback.
                    if (!token.IsCancellationRequested) sweep.After = item.Id;
                }
            }
            if (page.Length == RediscoveryPageSize) return;
            if (sweep.RootId is null)
                _progress.NextRediscoveryFallback = clock.GetUtcNow() + RediscoveryFallbackInterval;
            _progress.ActiveRediscovery = null;
        }
        catch when (!token.IsCancellationRequested)
        {
            _progress.RediscoveryRetryAt = clock.GetUtcNow() + RediscoveryRetryDelay;
            throw;
        }
        finally
        {
            _progress.RediscoveryOwner.Release();
            if (restored)
            {
                outboxWake?.Notify();
                if (statusEvents is not null)
                    await statusEvents.PublishAsync(new StatusChanged(null, "sources", clock.GetUtcNow()), CancellationToken.None)
                        .ConfigureAwait(false);
            }
        }
    }

    private IQueryable<RediscoveredJob> RediscoveryCandidates(FluxKnowledgeDbContext db) =>
        from job in db.Jobs
        join record in SqlSourceWorkEligibility.Records(db, admission, includePending: false)
            on job.PipelineRecordId equals record.Id
        join input in db.SourceRevisions on record.SourceRevisionId equals input.Id
        join root in db.SourceRootConfigurations on input.SourceRootId equals root.Id
        where job.PublicState == (int)PublicJobState.Failed && job.Reason == Removed && job.ErrorDetails == null &&
              job.Stage >= (int)PipelineStage.Extract && job.Stage <= (int)PipelineStage.Publish &&
              job.LeaseOwner == null && job.LeaseExpiresAtUtc == null &&
              record.Revision == job.SourceRevision && record.CurrentStage == job.Stage && !record.CompletionCriteriaMet &&
              record.RepositoryRecoveryBindingJson == null && record.ContentHash == input.ContentSha256 &&
              (input.OriginKind != 0 || input.CurrentDiscoveryEvidenceJson != null) && root.State == (int)SourceRootState.Enabled &&
              root.CrawlMode == (int)SourceDiscoveryMode.Filesystem && !root.FollowLinks
        select new RediscoveredJob { Job = job, Record = record, Input = input, Root = root };

    private IQueryable<RediscoveredActivity> UnboundCandidates(FluxKnowledgeDbContext db) =>
        from activity in db.SourceActivities
        join input in SqlSourceWorkEligibility.Inputs(db, admission, includePending: false) on activity.SourceRevisionId equals input.Id
        join root in db.SourceRootConfigurations on input.SourceRootId equals root.Id
        where activity.ResultingPipelineRecordId == null && activity.ResultingPipelineRecordRevision == null &&
              activity.State == (int)SourceActivityState.CancelledSuperseded && activity.Reason == Removed &&
              activity.AttemptCount == 0 && activity.LastAttemptAtUtc == null &&
              activity.ExecutionClass == (int)ExecutionClass.InProcess &&
              (input.OriginKind != 0 || input.CurrentDiscoveryEvidenceJson != null) &&
              root.State == (int)SourceRootState.Enabled && root.CrawlMode == (int)SourceDiscoveryMode.Filesystem && !root.FollowLinks
        select new RediscoveredActivity { Activity = activity, Input = input, Root = root };

    private async Task<bool> ResumeRediscoveredWorkOnceAsync(Guid id, RediscoveryKind kind, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token).ConfigureAwait(false);
        await SqlPublishedPassageSelection.AcquireFenceAsync(db, token).ConfigureAwait(false);
        if (await db.IndexState.AnyAsync(state => state.Id == 1 && state.CorpusRebuildOperationId != null, token)
                .ConfigureAwait(false)) return false;
        if (kind == RediscoveryKind.Source)
        {
            var releasedRoot = await ReleasePendingReturnAsync(db, transaction, id, token).ConfigureAwait(false);
            if (releasedRoot is not { } rootId) return false;
            _progress.NotifyRediscovery(rootId);
            return true;
        }
        var candidate = kind == RediscoveryKind.Job
            ? await RediscoveryCandidates(db).SingleOrDefaultAsync(entry => entry.Job.Id == id, token).ConfigureAwait(false) : null;
        var activityCandidate = kind == RediscoveryKind.Activity
            ? await UnboundCandidates(db).SingleOrDefaultAsync(entry => entry.Activity.Id == id, token).ConfigureAwait(false) : null;
        if (candidate is null && activityCandidate is null) return false;
        var input = candidate?.Input ?? activityCandidate!.Input;
        var root = candidate?.Root ?? activityCandidate!.Root;
        var job = candidate?.Job;
        var record = candidate?.Record;
        var activities = record is null ? [activityCandidate!.Activity] : await db.SourceActivities.Where(activity =>
                activity.ResultingPipelineRecordId == record.Id && activity.ResultingPipelineRecordRevision == record.Revision)
            .Take(2).ToArrayAsync(token).ConfigureAwait(false);
        if (activities.Length != 1 || activities[0] is not { Reason: Removed, State: (int)SourceActivityState.CancelledSuperseded } activity ||
            activity.SourceRevisionId != input.Id || activity.InputFingerprint != input.ContentSha256 ||
            activity.ExecutionClass != (int)ExecutionClass.InProcess) return false;

        var preparation = record is null ? await ReadRetiredVisioPreparationAsync(db, input, activity, token).ConfigureAwait(false) : null;
        var source = preparation is not null ? input :
            await ReadCurrentPhysicalOwnerAsync(db, input, activity, record, token).ConfigureAwait(false);
        if (source is null) return false;

        var now = clock.GetUtcNow();
        var configuration = SqlSourceRemovalReconciler.Restore(root);
        var capture = await ReadCurrentCaptureAsync(db, root, configuration, source, token).ConfigureAwait(false);
        if (capture is null || capture.ObservedAt <= activity.UpdatedAtUtc || capture.ObservedAt > now) return false;
        var relative = Path.GetRelativePath(root.CanonicalPath, source.CanonicalPath);
        if (!await HasRetainedArtifactAsync(db, source, token).ConfigureAwait(false) ||
            input.Id != source.Id && !await HasRetainedArtifactAsync(db, input, token).ConfigureAwait(false) ||
            await HasConflictingRediscoveryEvidenceAsync(db, source, relative, capture, token).ConfigureAwait(false)) return false;

        if (candidate is { Job.Operation: PipelineOperations.ExtractDocument } &&
            await db.DocumentOcrRequests.AnyAsync(row => row.ParentJobId == candidate.Job.Id, token).ConfigureAwait(false))
            return await ResumeRediscoveredOcrAsync(db, transaction, candidate, source, configuration, relative, capture, now, token)
                .ConfigureAwait(false);

        var delivery = candidate is null ? null : await ReadContinuableDeliveryAsync(db, candidate, token).ConfigureAwait(false);
        var replacedUnstartedHandoff = false;
        if (candidate is not null && delivery is null && !capture.ReturnAwaitingCleanup)
        {
            delivery = await ReleaseRetiredUnstartedEmbedDeliveryAsync(db, transaction, candidate, now, token).ConfigureAwait(false);
            replacedUnstartedHandoff = delivery is not null;
        }
        if (candidate is not null && delivery is null || candidate is null &&
            await db.PipelineRecords.AnyAsync(row => row.SourceRevisionId == input.Id && !row.IsDeleted, token).ConfigureAwait(false))
            return false;

        // The source handle supplies identity, size and write time without
        // reading any content bytes.
        try
        {
            using var observation = observations.Open(configuration, relative);
            if (!MatchesCapture(observation.Observation, capture)) return false;
            RediscoveryCheckpoint? checkpoint = null;
            if (job is not null && delivery is not null)
            {
                var prefix = await ReadVerifiedCheckpointPrefixAsync(db, candidate!, delivery, token).ConfigureAwait(false);
                if (prefix.Count < delivery.DispatchGeneration || replacedUnstartedHandoff)
                {
                    if (!await CreateCheckpointSuccessorAsync(db, transaction, candidate!, activity, prefix,
                            capture, now, token, replacedUnstartedHandoff).ConfigureAwait(false)) return false;
                    observation.ValidateCurrent();
                    await transaction.CommitAsync(token).ConfigureAwait(false);
                    return true;
                }
                if (await db.Artifacts.AnyAsync(row => row.PipelineRecordId == record!.Id && row.SourceRevision == record.Revision &&
                    row.Stage >= job.Stage, token).ConfigureAwait(false)) return false;
                var embeddingReceipt = job.Stage == (int)PipelineStage.Publish ? prefix[^1] : null;
                checkpoint = await ValidateIndexCheckpointAsync(db, candidate!, embeddingReceipt, token).ConfigureAwait(false);
                if (checkpoint is null) return false;
                if (checkpoint.IsDamaged)
                {
                    var canonicalPrefix = prefix.Take((int)PipelineStage.Embed - (int)PipelineStage.Extract).ToArray();
                    if (!await CreateCheckpointSuccessorAsync(db, transaction, candidate!, activity, canonicalPrefix,
                            capture, now, token).ConfigureAwait(false)) return false;
                    observation.ValidateCurrent();
                    await transaction.CommitAsync(token).ConfigureAwait(false);
                    return true;
                }
                if (job.AttemptCount > 0)
                {
                    job.LeaseGeneration++;
                    delivery.LeaseGeneration++;
                }
                job.PublicState = (int)PublicJobState.WorkerQueued;
                job.Reason = null;
                job.DueAtUtc = now;
                delivery.DueAtUtc = now;
            }
            if (preparation is not null)
            {
                preparation.State = (int)RetainedProcessorBranchState.Pending;
                preparation.UpdatedAtUtc = now;
            }
            activity.State = (int)SourceActivityState.Pending;
            activity.Reason = null;
            activity.UpdatedAtUtc = now;
            var eventType = job?.Stage == (int)PipelineStage.Extract && job.Operation == PipelineOperations.ExtractUtf8
                ? "pipeline.rediscovered_extraction_queued" : "pipeline.rediscovered_work_queued";
            var recoveryEvent = OperatorEventAppender.Create(new OperatorEventDraft(eventType, "pipeline",
                "information", "source-reconciliation", now, PipelineRecordId: record?.Id,
                SourceRootId: root.Id, SourceRevisionId: source.Id, SourceActivityId: activity.Id,
                Details: new { stage = job?.Stage }));
            if (checkpoint?.SettledEmbeddingJobId is { } embeddingJobId)
            {
                // The publication fence consumes these exact generated identities.
                // Store the typed proof instead of the public event detail subset.
                recoveryEvent.DetailsJson = JsonSerializer.Serialize(new
                {
                    jobId = job!.Id, deliveryId = delivery!.Id, stage = job.Stage, embeddingJobId,
                    derivedInput = checkpoint.DerivedInput, requireSettledGpuPublicationProof = true,
                    capture.ScanRequestId, capture.LeaseGeneration
                }, DiscoveryJson);
            }
            db.AuditEvents.Add(recoveryEvent);
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            observation.ValidateCurrent();
            await transaction.CommitAsync(token).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<PhysicalCapture?> ReadCurrentCaptureAsync(FluxKnowledgeDbContext db, SourceRootConfigurationEntity root,
        SourceRootConfiguration configuration, SourceRevisionEntity source, CancellationToken token)
    {
        var capture = ReadCapture(source.CurrentDiscoveryEvidenceJson);
        if (capture is null || capture.Kind != "verified-physical-capture" || capture.SourceRevisionId != source.Id ||
            capture.ConfigurationRevision != root.ConfigurationRevision || configuration.PhysicalIdentityFingerprint is null ||
            capture.RootIdentityFingerprint != configuration.PhysicalIdentityFingerprint || capture.ScanRequestId == Guid.Empty ||
            capture.LeaseGeneration <= 0 ||
            capture.ContentSha256 != source.ContentSha256 || capture.ByteLength != source.ByteLength ||
            capture.StableSourceIdentity is not { Length: > 0 } || capture.LastWriteAtUtc <= DateTimeOffset.FromFileTime(0) ||
            source.ByteLength < 0 || source.ByteLength > configuration.MaximumFileBytes ||
            !SqlDocumentInputRecovery.IsInScope(root, source) ||
            !MatchesCurrentClassification(configuration, source) ||
            !await db.SourceScanJobs.AnyAsync(scan => scan.SourceScanRequestId == capture.ScanRequestId &&
                scan.LeaseGeneration == capture.LeaseGeneration && scan.SourceScanRequest.SourceRootId == root.Id, token).ConfigureAwait(false))
            return null;
        return capture;
    }

    internal static async Task<bool> HasCurrentPhysicalRecoveryCaptureAsync(FluxKnowledgeDbContext db,
        SourceRootConfigurationEntity root, SourceRevisionEntity owner, CancellationToken token)
    {
        if (root.State != (int)SourceRootState.Enabled || root.CrawlMode != (int)SourceDiscoveryMode.Filesystem || root.FollowLinks ||
            owner.OriginKind != 0 || owner.SourceRootId != root.Id || owner.SuppressedAtUtc is not null) return false;
        var capture = await ReadCurrentCaptureAsync(db, root, SqlSourceRemovalReconciler.Restore(root), owner, token).ConfigureAwait(false);
        return capture is { ReturnAwaitingCleanup: false } &&
            !await HasConflictingRediscoveryEvidenceAsync(db, owner, Path.GetRelativePath(root.CanonicalPath, owner.CanonicalPath), capture, token)
                .ConfigureAwait(false);
    }

    private static async Task<SourceProcessorBranchEntity?> ReadRetiredVisioPreparationAsync(FluxKnowledgeDbContext db,
        SourceRevisionEntity input, SourceActivityEntity activity, CancellationToken token)
    {
        var descriptor = VisioDocumentInputProcessor.Capability;
        if (input.OriginKind != 0 || input.Classification != nameof(SourceClassification.DeferredCapability) ||
            !input.Extension.Equals(".vsdx", StringComparison.OrdinalIgnoreCase) ||
            activity.ActivityKind != (int)descriptor.AcceptedActivityKind || activity.ProcessorVersion != descriptor.ProcessorVersion ||
            activity.DescriptorFingerprint != descriptor.ProcessorFingerprint || activity.RequiredCapability is not null)
            return null;
        var branch = await db.SourceProcessorBranches.SingleOrDefaultAsync(branch => branch.SourceActivityId == activity.Id &&
            branch.SourceRevisionId == input.Id && branch.InputSha256 == input.ContentSha256 &&
            branch.ProcessorVersion == descriptor.ProcessorVersion && branch.ProcessorFingerprint == descriptor.ProcessorFingerprint &&
            branch.State == (int)RetainedProcessorBranchState.Blocked && branch.LeaseOwner == null && branch.LeaseExpiresAtUtc == null &&
            branch.AttemptCount >= 0 && branch.AttemptCount < int.MaxValue && branch.LeaseGeneration == branch.AttemptCount &&
            branch.CompletionReceiptFingerprint == null && branch.CompletedMemberCount == 0 &&
            !db.SourceProcessorBranchMembers.Any(member => member.BranchId == branch.Id), token).ConfigureAwait(false);
        if (branch is null) return null;
        var attempts = db.SourceProcessorAttempts.AsNoTracking().Where(attempt => attempt.BranchId == branch.Id);
        if (await attempts.CountAsync(token).ConfigureAwait(false) != branch.AttemptCount ||
            await attempts.AnyAsync(attempt => attempt.LeaseGeneration <= 0 || attempt.LeaseGeneration > branch.LeaseGeneration ||
                attempt.FinishedAtUtc == null || attempt.FinishedAtUtc < attempt.StartedAtUtc, token).ConfigureAwait(false))
            return null;
        // The preparation only validates retained input and builds a child.
        // Its exact retired attempt remains as history, and the next claim
        // issues a higher generation before it can publish any child. A second
        // removal before that claim can update the branch without a new attempt.
        return branch.AttemptCount == 0 || await attempts.AnyAsync(attempt => attempt.LeaseGeneration == branch.LeaseGeneration &&
            attempt.FinishedAtUtc <= branch.UpdatedAtUtc && attempt.OutcomeCode == Removed &&
            attempt.EvidenceJson == null, token).ConfigureAwait(false) ? branch : null;
    }

    private static async Task<SourceRevisionEntity?> ReadCurrentPhysicalOwnerAsync(FluxKnowledgeDbContext db,
        SourceRevisionEntity input, SourceActivityEntity activity, PipelineRecordEntity? record, CancellationToken token)
    {
        if (input.OriginKind == 0)
            return input.Classification == nameof(SourceClassification.AcceptedUtf8Text) &&
                activity.ActivityKind == (int)SourceActivityKind.TextExtraction &&
                activity.ProcessorVersion == SourceScanWorker.TextProcessorVersion && activity.RequiredCapability is null &&
                activity.DescriptorFingerprint == SourceActivityEntity.LegacyDescriptorFingerprint ? input : null;
        if (record is not null)
        {
            try
            {
                var binding = await SqlRetainedPublicationBinding.ReadAsync(db, record, token).ConfigureAwait(false);
                return binding is not null && binding.ChildActivity.Id == activity.Id &&
                    binding.Owner is { OriginKind: 0, SuppressedAtUtc: null } ? binding.Owner : null;
            }
            catch (InvalidOperationException exception) when (exception.Message is
                "The document publication has no exact completed retained-processor binding." or
                "document-recovery-binding-stale" or "document-publication-source-unavailable")
            {
                return null;
            }
        }
        // Reuse the companion's document input contract even though this child
        // has not yet been offered to the registration queue.
        var owners = await (from binding in SqlRetainedTextRegistrationStore.ReadVisioBranchInputs(db)
                            join owner in db.SourceRevisions on binding.OwnerId equals owner.Id
                            where binding.InputId == input.Id && binding.Activity.Id == activity.Id &&
                                owner.SuppressedAtUtc == null && owner.OriginKind == 0 && owner.SourceRootId == input.SourceRootId &&
                                owner.ContentSha256 == binding.ContentHash
                            select owner).Take(2).ToArrayAsync(token).ConfigureAwait(false);
        return owners.Length == 1 &&
            await SqlDocumentInputRecovery.InputBindingIsCurrentAsync(db, input.Id, activity.Id, token).ConfigureAwait(false)
            ? owners[0] : null;
    }

    private static bool MatchesCurrentClassification(SourceRootConfiguration root, SourceRevisionEntity source) =>
        source.Classification == nameof(SourceClassification.DeferredCapability) ||
        source.Classification == nameof(SourceClassification.AcceptedUtf8Text) && source.ByteLength <= SourcePolicyDefaults.MaximumTextBytes &&
        (root.AllowedClassifications.Count == 0 || root.AllowedClassifications.Contains("text/plain", StringComparer.OrdinalIgnoreCase));

    private static async Task<bool> HasRetainedArtifactAsync(FluxKnowledgeDbContext db, SourceRevisionEntity source, CancellationToken token)
    {
        var artifact = await db.SourceArtifacts.AsNoTracking().SingleOrDefaultAsync(row => row.SourceRevisionId == source.Id, token)
            .ConfigureAwait(false);
        var hash = source.ContentSha256;
        return artifact is not null && hash.Length == 64 && artifact.ContentSha256 == hash && artifact.ByteLength == source.ByteLength &&
            artifact.ChecksumVerifiedAtUtc != default && artifact.ReferenceCount > 0 &&
            string.Equals(artifact.StoreRelativePath, Path.Combine("sha256", hash[..2], $"{hash}.bin"), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> HasConflictingRediscoveryEvidenceAsync(FluxKnowledgeDbContext db, SourceRevisionEntity source,
        string relative, PhysicalCapture capture, CancellationToken token)
    {
        var scope = relative.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        return await db.SourceRevisions.AnyAsync(revision => revision.SourceRootId == source.SourceRootId && revision.Id != source.Id &&
                revision.OriginKind == 0 && revision.SuppressedAtUtc == null &&
                (revision.StableSourceIdentity == source.StableSourceIdentity ||
                 revision.StableSourceIdentity == capture.StableSourceIdentity ||
                 EF.Functions.Collate(revision.CanonicalPath, "Latin1_General_100_CI_AS") == source.CanonicalPath), token).ConfigureAwait(false) ||
            await db.SourcePendingChanges.AnyAsync(pending => pending.SourceRootId == source.SourceRootId && pending.ReasonFlags != 0 &&
                (pending.RelativePath == "." && (pending.ReasonFlags != SourcePendingReasons.NamespaceMetadata ||
                    pending.Generation > capture.PendingGeneration || pending.FirstObservedAtUtc > capture.ObservedAt) ||
                 EF.Functions.Collate(pending.RelativePath.Replace("/", "\\"), "Latin1_General_100_CI_AS") == scope ||
                 pending.IsSubtree && EF.Functions.Collate(scope, "Latin1_General_100_CI_AS")
                    .StartsWith(EF.Functions.Collate(pending.RelativePath.Replace("/", "\\"), "Latin1_General_100_CI_AS") + "\\")),
                token).ConfigureAwait(false);
    }

    private static async Task<OutboxMessageEntity?> ReadContinuableDeliveryAsync(FluxKnowledgeDbContext db,
        RediscoveredJob candidate, CancellationToken token)
    {
        var job = candidate.Job;
        var record = candidate.Record;
        var deliveries = await db.OutboxMessages.Where(delivery => delivery.JobId == job.Id ||
                delivery.PipelineRecordId == record.Id && delivery.SourceRevision == record.Revision && delivery.DispatchedAtUtc == null)
            .Take(2).ToArrayAsync(token).ConfigureAwait(false);
        if (deliveries.Length != 1 || deliveries[0] is not { DispatchedAtUtc: null, CompletedArtifactId: null,
                LeaseOwner: null, LeaseExpiresAtUtc: null } delivery || delivery.JobId != job.Id ||
            delivery.PipelineRecordId != record.Id || delivery.SourceRevision != record.Revision ||
            delivery.Stage != job.Stage || delivery.Operation != job.Operation || string.IsNullOrWhiteSpace(delivery.IdempotencyKey) ||
            delivery.DispatchGeneration != job.Stage - (int)PipelineStage.Extract ||
            job.LeaseGeneration == long.MaxValue || delivery.LeaseGeneration == long.MaxValue ||
            ExpectedOperation(job.Stage, candidate.Input.OriginKind == 0, candidate.Input.Extension) != job.Operation ||
            await db.Jobs.AnyAsync(other => other.PipelineRecordId == record.Id && other.SourceRevision == record.Revision && other.Id != job.Id &&
                (other.Stage >= job.Stage || other.PublicState != (int)PublicJobState.Completed || other.LeaseOwner != null || other.LeaseExpiresAtUtc != null),
                token).ConfigureAwait(false) ||
            await db.CorpusRebuildSupersededJobs.AnyAsync(row => row.JobId == job.Id, token).ConfigureAwait(false) ||
            await SqlRemovedSourceWork.UnconfirmedJobIds(db).AnyAsync(other => other == job.Id, token).ConfigureAwait(false))
            return null;

        var attempts = db.JobAttempts.AsNoTracking().Where(row => row.JobId == job.Id);
        if (job.AttemptCount < 0 || job.LeaseGeneration < job.AttemptCount || delivery.LeaseGeneration < job.AttemptCount ||
            await attempts.AnyAsync(row => job.AttemptCount == 0 || row.CompletedAtUtc == null || row.LeaseGeneration > job.LeaseGeneration ||
                row.AttemptNumber > job.AttemptCount, token).ConfigureAwait(false) ||
            // Dispatch can be claimed and exactly released without ever acquiring a job lease.
            job.AttemptCount == 0 && job.LeaseGeneration != 0)
            return null;

        return delivery;
    }

    private static string? ExpectedOperation(int stage, bool physical, string extension) => (PipelineStage)stage switch
    {
        PipelineStage.Extract when physical => PipelineOperations.ExtractUtf8,
        PipelineStage.Extract when string.Equals(extension, ".vsdx", StringComparison.OrdinalIgnoreCase) => PipelineOperations.ExtractVisio,
        PipelineStage.Extract when string.Equals(extension, ".txt", StringComparison.OrdinalIgnoreCase) => PipelineOperations.ExtractUtf8,
        PipelineStage.Extract => PipelineOperations.ExtractDocument,
        PipelineStage.Normalise => PipelineOperations.NormaliseText,
        PipelineStage.CanonicalIndex => PipelineOperations.CanonicalIndex,
        PipelineStage.Embed => PipelineOperations.Embed,
        PipelineStage.Publish => PipelineOperations.Publish,
        _ => null
    };

    private async Task<OutboxMessageEntity?> ReleaseRetiredUnstartedEmbedDeliveryAsync(FluxKnowledgeDbContext db,
        IDbContextTransaction transaction, RediscoveredJob candidate, DateTimeOffset now, CancellationToken token)
    {
        var job = candidate.Job;
        if (embeddingRuntime is null || candidate.Input.OriginKind != 0 ||
            job.Stage != (int)PipelineStage.Embed || job.Operation != PipelineOperations.Embed ||
            job.AttemptCount <= 0) return null;

        var deliveries = await db.OutboxMessages.Where(row => row.JobId == job.Id).Take(2).ToArrayAsync(token).ConfigureAwait(false);
        if (deliveries.Length != 1 || deliveries[0] is not { LeaseOwner: { } owner, LeaseExpiresAtUtc: { } expires,
                DispatchedAtUtc: null, CompletedArtifactId: null } delivery || string.IsNullOrWhiteSpace(owner) || expires > now ||
            delivery.LeaseGeneration != job.LeaseGeneration || delivery.PipelineRecordId != job.PipelineRecordId ||
            delivery.SourceRevision != job.SourceRevision || delivery.Stage != job.Stage || delivery.Operation != job.Operation)
            return null;

        await SqlGpuSchedulerStore.AcquireMutationLockAsync(db, transaction.GetDbTransaction(), token).ConfigureAwait(false);
        var tasks = await db.GpuMiniTasks.AsNoTracking().Where(row => row.ParentJobId == job.Id).Take(2).ToArrayAsync(token).ConfigureAwait(false);
        if (tasks.Length != 1 || tasks[0] is not { ExecutionState: (int)GpuMiniTaskExecutionState.Cancelled,
                AdmissionGeneration: 0, BatchId: null, InteractiveExecutorInstanceId: null,
                InteractiveOwnerProcessId: null, InteractiveOwnerStartedAtUtc: null, InteractiveOwnerMachineFingerprint: null } task ||
            task.SourceRevision != job.SourceRevision || task.HandoffLeaseOwner != owner ||
            task.CreatedAtUtc < delivery.CreatedAtUtc || task.CreatedAtUtc > expires ||
            task.PriorityLane != (int)GpuPriorityLane.DocumentIndexing || task.ModelRuntimeKey != embeddingRuntime.RuntimeKey ||
            task.SettingsFingerprint != embeddingRuntime.SettingsFingerprint || task.IdempotencyKey != $"embedding-gpu:{task.Id:N}")
            return null;

        var requests = await db.EmbeddingGpuRequests.AsNoTracking().Where(row => row.ParentJobId == job.Id)
            .Take(2).ToArrayAsync(token).ConfigureAwait(false);
        if (requests.Length != 1 || requests[0].MiniTaskId != task.Id || requests[0].ResidentDetachmentDispatchId is not null ||
            requests[0].CreatedAtUtc > task.CreatedAtUtc) return null;
        var index = await db.IndexState.AsNoTracking().SingleAsync(row => row.Id == 1, token).ConfigureAwait(false);
        var draft = await db.IndexGenerations.AsNoTracking().SingleOrDefaultAsync(row => row.EmbeddingJobId == job.Id, token).ConfigureAwait(false);
        if (draft is null || draft.Id == index.ActiveIndexGenerationId || draft.VectorCount != 0 ||
            await db.Vectors.AnyAsync(row => row.IndexGenerationId == draft.Id, token).ConfigureAwait(false) ||
            await db.Artifacts.AnyAsync(row => row.PipelineRecordId == job.PipelineRecordId && row.SourceRevision == job.SourceRevision &&
                row.Stage >= job.Stage, token).ConfigureAwait(false)) return null;
        try
        {
            SqlEmbeddingCheckpointStore.ValidateDraft(draft, job.Id, embeddingRuntime.Profile, index.CorpusEpoch);
            await SqlEmbeddingRetry.ValidateUnstartedHandoffAsync(db, job, draft, embeddingRuntime, requests[0], token,
                retiredUnadmittedTaskId: task.Id).ConfigureAwait(false);
        }
        catch (NativeOperationException) { return null; }
        catch (InvalidOperationException exception) when (exception.Message.StartsWith("embedding-checkpoint-", StringComparison.Ordinal))
        { return null; }

        // The task never reached an executor. Release only its expired logical lease.
        // The caller commits this together with the fenced successor, including its audit.
        delivery.LeaseOwner = null;
        delivery.LeaseExpiresAtUtc = null;
        await db.SaveChangesAsync(token).ConfigureAwait(false);
        return await ReadContinuableDeliveryAsync(db, candidate, token).ConfigureAwait(false);
    }

    private sealed record RediscoveryCheckpoint(Guid? SettledEmbeddingJobId = null,
        SqlExplicitGpuRecovery.DerivedInputBinding? DerivedInput = null, bool IsDamaged = false);

    private async Task<RediscoveryCheckpoint?> ValidateIndexCheckpointAsync(FluxKnowledgeDbContext db,
        RediscoveredJob candidate, VerifiedCheckpointArtifact? embeddingReceipt, CancellationToken token)
    {
        var job = candidate.Job;
        if (job.Stage < (int)PipelineStage.Embed) return new();
        var state = await db.IndexState.AsNoTracking().SingleAsync(row => row.Id == 1, token).ConfigureAwait(false);
        var embedJob = job;
        IndexGenerationEntity? generation;
        if (job.Stage == (int)PipelineStage.Publish)
        {
            if (embeddingReceipt is null || !Guid.TryParseExact(embeddingReceipt.Artifact.SearchText, "D", out var id))
                return new(IsDamaged: true);
            generation = await db.IndexGenerations.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, token).ConfigureAwait(false);
            if (generation is null) return new(IsDamaged: true);
            embedJob = await db.Jobs.AsNoTracking().SingleAsync(row => row.Id == embeddingReceipt.JobId, token).ConfigureAwait(false);
        }
        else
        {
            generation = await db.IndexGenerations.AsNoTracking().SingleOrDefaultAsync(row => row.EmbeddingJobId == job.Id, token).ConfigureAwait(false);
            if (generation is null)
                return await db.EmbeddingGpuRequests.AnyAsync(row => row.ParentJobId == job.Id, token).ConfigureAwait(false) ? null : new();
        }
        try
        {
            if (generation.EmbeddingJobId is not null)
            {
                SqlEmbeddingCheckpointStore.ValidateDraft(generation, embedJob.Id,
                    embeddingRuntime?.Profile ?? new(generation.ModelFingerprint, generation.Dimensions), state.CorpusEpoch);
                if (embeddingReceipt is null)
                    await SqlEmbeddingCheckpointStore.ValidateStoredVectorsAsync(db, generation, job.PipelineRecordId, job.SourceRevision, token).ConfigureAwait(false);
            }
            else if (generation.RetiredAtUtc is not null || generation.IndexPath.Length != 0 || generation.ValidatedAtUtc is not null ||
                generation.Dimensions is < 1 or > 4096 || generation.MetadataChecksum != EmbedDraftDefaults.MetadataChecksum ||
                generation.CorpusEpoch is { } epoch && epoch != state.CorpusEpoch)
                return new(IsDamaged: true);
            if (embeddingReceipt is not null)
            {
                var checksum = await SqlEmbeddingCheckpointStore.ReadCheckpointChecksumAsync(db, generation, job.PipelineRecordId,
                    job.SourceRevision, requireComplete: true, token, allowLegacySearchInput: generation.EmbeddingJobId is null).ConfigureAwait(false);
                if (checksum != embeddingReceipt.Artifact.ContentHash) return new(IsDamaged: true);
                if (generation is { VectorCount: 0, EmbeddingJobId: null })
                {
                    var origins = await SqlPipelineStore.EmptyDraftOrigins(db, generation.Id).Take(2).ToArrayAsync(token).ConfigureAwait(false);
                    if (origins.Length != 1 || origins[0] != job.PipelineRecordId) return new(IsDamaged: true);
                }
            }
            var native = db.EmbeddingGpuRequests.AsNoTracking().Where(row => row.ParentJobId == embedJob.Id);
            if (!await native.AnyAsync(token).ConfigureAwait(false)) return new();
            if (embeddingRuntime is null || generation.EmbeddingJobId != embedJob.Id) return null;
            var requiresReplayProof = await native.AnyAsync(row => row.ResultDigest == null, token).ConfigureAwait(false);
            SqlExplicitGpuRecovery.DerivedInputBinding? derivedInput = null;
            if (requiresReplayProof)
            {
                if (candidate.Input.OriginKind == 0)
                {
                    if (!await SqlExplicitGpuRecovery.HasCurrentInputAsync(db, candidate.Input.Id, token).ConfigureAwait(false)) return null;
                }
                else
                {
                    derivedInput = await SqlExplicitGpuRecovery.ReadCurrentDerivedBindingAsync(db, candidate.Input, candidate.Record, token)
                        .ConfigureAwait(false);
                    if (derivedInput is null) return null;
                }
            }
            // The scheduler proof asserts the exact original task, slot, batch,
            // result evidence and confirmed cleanup. Keep request history and let
            // the ordinary worker resume the digest-bound group within its budget.
            await SqlGpuSchedulerStore.AcquireMutationLockAsync(db, db.Database.CurrentTransaction!.GetDbTransaction(), token).ConfigureAwait(false);
            _ = await SqlEmbeddingRetry.ReadSettledGpuBindingAsync(db, embedJob, generation, embeddingRuntime, token,
                repositoryRecovery: requiresReplayProof, allowUnresolvedGroup: job.Stage == (int)PipelineStage.Embed,
                allowUnstartedHandoff: job.Stage == (int)PipelineStage.Embed, reuseCheckpointValidation: true,
                issueCheckpointValidation: true).ConfigureAwait(false);
            return new(requiresReplayProof ? embedJob.Id : null, derivedInput);
        }
        catch (NativeOperationException) { return null; }
        catch (InvalidOperationException exception) when (exception.Message.StartsWith("embedding-checkpoint-", StringComparison.Ordinal))
        {
            return new(IsDamaged: true);
        }
    }

    internal static async Task<IReadOnlySet<Guid>> ReadOwnersRequiringCaptureAsync(FluxKnowledgeDbContext db,
        SourceRootConfiguration root, CancellationToken token)
    {
        // A scan refreshes only exact retired inputs with missing or older
        // return proof. Ordinary catalogue entries still use metadata reuse.
        var rows = await (from activity in db.SourceActivities.AsNoTracking()
            join input in db.SourceRevisions.AsNoTracking() on activity.SourceRevisionId equals input.Id
            let physicalId = input.OriginKind == 0 ? (Guid?)input.Id :
                input.ParentSourceRevision!.OriginKind == 0 ? input.ParentSourceRevisionId : input.ParentSourceRevision.ParentSourceRevisionId
            join physical in db.SourceRevisions.AsNoTracking() on physicalId equals physical.Id
            where input.SourceRootId == root.Id.Value && physical.SourceRootId == input.SourceRootId &&
                physical.OriginKind == 0 && physical.SuppressedAtUtc == null && input.SuppressedAtUtc == null &&
                activity.ExecutionClass == (int)ExecutionClass.InProcess &&
                activity.State == (int)SourceActivityState.CancelledSuperseded && activity.Reason == Removed &&
                (activity.ResultingPipelineRecordId == null ||
                 db.Jobs.Any(job => job.PipelineRecordId == activity.ResultingPipelineRecordId &&
                    job.PipelineRecord.SourceRevisionId == input.Id && !job.PipelineRecord.IsDeleted &&
                    !job.PipelineRecord.CompletionCriteriaMet && job.PipelineRecord.RepositoryRecoveryBindingJson == null &&
                    job.PipelineRecord.CurrentStage == job.Stage && job.PipelineRecord.Revision == job.SourceRevision &&
                    job.SourceRevision == activity.ResultingPipelineRecordRevision && job.PublicState == (int)PublicJobState.Failed &&
                    job.Reason == Removed && job.LeaseOwner == null && job.LeaseExpiresAtUtc == null))
            select new { physical.Id, Evidence = physical.CurrentDiscoveryEvidenceJson, activity.UpdatedAtUtc })
            .ToArrayAsync(token).ConfigureAwait(false);
        var pending = await PendingReturnCandidates(db).AsNoTracking().Where(source => source.SourceRootId == root.Id.Value)
            .Select(source => new { source.Id, Evidence = source.CurrentDiscoveryEvidenceJson, UpdatedAtUtc = source.SuppressedAtUtc!.Value })
            .ToArrayAsync(token).ConfigureAwait(false);
        var replayingOwners = SqlExplicitGpuRecovery.PendingDerivedOwnerIds(db, root.Id.Value);
        var replaying = await db.SourceRevisions.AsNoTracking().Where(source => replayingOwners.Contains(source.Id))
            .Select(source => new { source.Id, Evidence = source.CurrentDiscoveryEvidenceJson })
            .ToArrayAsync(token).ConfigureAwait(false);
        var candidates = rows.Concat(pending).Concat(replaying.Select(owner => new { owner.Id, owner.Evidence, UpdatedAtUtc = DateTimeOffset.MinValue }))
            .Select(row => new { Row = row, Capture = ReadCapture(row.Evidence) }).ToArray();
        var scanIds = candidates.Where(candidate => candidate.Capture is not null)
            .Select(candidate => candidate.Capture!.ScanRequestId).Distinct().ToArray();
        var currentGenerations = scanIds.Length == 0 ? new Dictionary<Guid, long>() : await db.SourceScanJobs.AsNoTracking()
            .Where(scan => scanIds.Contains(scan.SourceScanRequestId) && scan.SourceScanRequest.SourceRootId == root.Id.Value)
            .ToDictionaryAsync(scan => scan.SourceScanRequestId, scan => scan.LeaseGeneration, token).ConfigureAwait(false);
        return candidates.Where(candidate =>
                candidate.Capture is not { Kind: "verified-physical-capture" } capture ||
                capture.SourceRevisionId != candidate.Row.Id || capture.ConfigurationRevision != root.ConfigurationRevision ||
                capture.ObservedAt <= candidate.Row.UpdatedAtUtc || !currentGenerations.TryGetValue(capture.ScanRequestId, out var generation) ||
                capture.LeaseGeneration != generation)
            .Select(candidate => candidate.Row.Id).ToHashSet();
    }

    private static PhysicalCapture? ReadCapture(string? evidence)
    {
        if (evidence is null) return null;
        try { return JsonSerializer.Deserialize<PhysicalCapture>(evidence, DiscoveryJson); }
        catch (JsonException) { return null; }
    }

    internal static long ReadPendingCaptureGeneration(string? evidence) => ReadCapture(evidence)?.PendingGeneration ?? 0;

    private enum RediscoveryKind { Job, Activity, Source }

    private sealed class RediscoveredJob
    {
        public required JobEntity Job { get; init; }
        public required PipelineRecordEntity Record { get; init; }
        public required SourceRevisionEntity Input { get; init; }
        public required SourceRootConfigurationEntity Root { get; init; }
    }
    private sealed class RediscoveredActivity
    {
        public required SourceActivityEntity Activity { get; init; }
        public required SourceRevisionEntity Input { get; init; }
        public required SourceRootConfigurationEntity Root { get; init; }
    }
    private sealed record PhysicalCapture(string Kind, Guid SourceRevisionId, long ConfigurationRevision, Guid ScanRequestId,
        long LeaseGeneration, string RootIdentityFingerprint, string StableSourceIdentity, string ContentSha256,
        long ByteLength, DateTimeOffset LastWriteAtUtc, DateTimeOffset ObservedAt, long PendingGeneration, bool ReturnAwaitingCleanup);
}
