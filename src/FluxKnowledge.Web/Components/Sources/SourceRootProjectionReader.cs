using System.Text.Json;
using FluxKnowledge.Application.Contracts;
using FluxKnowledge.Application.Gpu;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Application.Workers;
using FluxKnowledge.Domain.Jobs;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Domain.Outlook;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Configurations;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace FluxKnowledge.Web.Components.Sources;

public interface ISourceRootProjectionReader
{
    ValueTask<IReadOnlyList<SourceRootListProjection>> ReadRootsAsync(CancellationToken cancellationToken);
    ValueTask<SourceRootDetailProjection?> ReadRootAsync(Guid rootId, CancellationToken cancellationToken);
    ValueTask<SourceRootPreview> PreviewAsync(SourceRootDraft draft, CancellationToken cancellationToken);
}

/// <summary>Reads SQL-authoritative source state and previews only through the admitted local policy.</summary>
public sealed class SourceRootProjectionReader(
    IDbContextFactory<FluxKnowledgeDbContext> contextFactory,
    ISourceRootPathPolicy pathPolicy,
    ISourceFileEnumerator enumerator,
    ILocalSourceCapabilityHandlerRegistry handlers,
    ISourceWorkAdmission? sourceAdmission = null,
    IDeploymentValidationHold? deploymentValidationHold = null,
    TimeProvider? timeProvider = null) : ISourceRootProjectionReader
{
    internal async Task<JournalSourceRoot[]> ReadJournalRootsAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var roots = await (from root in context.SourceRootConfigurations.AsNoTracking()
            join scan in context.SourceRootScanStates.AsNoTracking() on root.Id equals scan.SourceRootId into scans
            from scan in scans.DefaultIfEmpty()
            orderby root.DisplayName, root.CanonicalPath, root.Id
            select new { root.Id, root.DisplayName, root.CanonicalPath, root.State, Volume = scan == null ? null : scan.VolumeIdentity })
            .ToArrayAsync(cancellationToken).ConfigureAwait(false);
        return roots.Select(root => new JournalSourceRoot(root.Id, root.DisplayName, root.CanonicalPath,
            ((SourceRootState)root.State).ToString(), root.Volume)).ToArray();
    }

    public async ValueTask<IReadOnlyList<SourceRootListProjection>> ReadRootsAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var roots = await context.SourceRootConfigurations.AsNoTracking()
            .OrderBy(root => root.DisplayName).ThenBy(root => root.CanonicalPath)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (roots.Count == 0)
        {
            return [];
        }

        var rootIds = roots.Select(root => root.Id).ToArray();
        // A scan manifest can contain the whole namespace. The list needs one
        // scalar per root, never every historical request and its large JSON.
        var lastFinishedByRoot = await context.SourceRootConfigurations.AsNoTracking()
            .Where(root => rootIds.Contains(root.Id))
            .Select(root => new
            {
                root.Id,
                Errors = context.SourceScanRequests.Where(request => request.SourceRootId == root.Id &&
                        request.RequestKind != SqlSourceVerificationStore.RequestKind &&
                        (request.State == (int)SourceScanRequestState.Completed || request.State == (int)SourceScanRequestState.Failed))
                    .OrderByDescending(request => request.RequestedAtUtc).ThenByDescending(request => request.Id)
                    .Select(request => (int?)request.ErrorFileCount).FirstOrDefault() ?? 0
            }).ToDictionaryAsync(value => value.Id, value => value.Errors, cancellationToken).ConfigureAwait(false);
        var summaries = await ReadStateSummariesAsync(context, rootIds, cancellationToken).ConfigureAwait(false);
        var deletions = await context.SourceDeletionOperations.AsNoTracking()
            .Where(operation => rootIds.Contains(operation.SourceRootId))
            .ToDictionaryAsync(operation => operation.SourceRootId, cancellationToken)
            .ConfigureAwait(false);

        return roots.Select(root =>
        {
            var operation = deletions.GetValueOrDefault(root.Id);
            return ToListProjection(root, lastFinishedByRoot.GetValueOrDefault(root.Id), summaries.GetValueOrDefault(root.Id) ?? SourceStateSummary.Empty) with
            {
                DeletionPhase = operation?.Phase,
                DeletionReason = operation?.ReasonCode,
                DeletionProgress = operation is null ? null : new SourceDeletionProgressProjection(
                    operation.Id, operation.State, operation.ResumePhase, operation.MembershipRowsDeleted, operation.LastProgressAtUtc)
            };
        }).ToArray();
    }

    public async ValueTask<SourceRootDetailProjection?> ReadRootAsync(Guid rootId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var source = await context.SourceRootConfigurations.AsNoTracking().Where(value => value.Id == rootId)
            .Select(value => new
            {
                Root = value,
                IsOutlook = context.OutlookCaptureProfiles.Any(profile => profile.SourceRootId == value.Id)
            })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (source is null)
        {
            return null;
        }
        var root = source.Root;

        var latestOrdinaryRequest = SqlNativeOperationStore.OrdinaryScanRequestsByRecency(context, rootId).AsNoTracking().Take(1);
        var scan = await (from request in latestOrdinaryRequest
            join job in context.SourceScanJobs.AsNoTracking() on request.Id equals job.SourceScanRequestId into jobs
            from job in jobs.DefaultIfEmpty()
            join outbox in context.SourceScanOutbox.AsNoTracking() on request.Id equals outbox.SourceScanRequestId into deliveries
            from outbox in deliveries.DefaultIfEmpty()
            select new { request.Id, request.State, request.RequestKind, request.RequestedBy, request.AuditEvidenceJson, Job = job, Outbox = outbox })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var isInterrupted = scan?.State == (int)SourceScanRequestState.Running &&
            (scan.Job?.LeaseExpiresAtUtc is not { } expiry || expiry <= now);
        SourceScanRecoveryProjection? scanRecovery = null;
        if (scan is not null && (scan.State == (int)SourceScanRequestState.Failed || isInterrupted))
        {
            var refusal = deploymentValidationHold?.IsHeld == true
                ? "deployment-validation-held"
                : SqlNativeOperationStore.ScanRetryRefusal(root, scan.State, scan.RequestKind, scan.RequestedBy, scan.AuditEvidenceJson,
                    scan.Job, scan.Outbox, now, sourceAdmission);
            scanRecovery = new(scan.Id, scan.Job?.Id, isInterrupted, refusal);
        }
        var lastFinishedRequest = await context.SourceScanRequests.AsNoTracking()
            .Where(value => value.SourceRootId == rootId && value.RequestKind != SqlSourceVerificationStore.RequestKind &&
                (value.State == (int)SourceScanRequestState.Completed || value.State == (int)SourceScanRequestState.Failed))
            .OrderByDescending(value => value.RequestedAtUtc).ThenByDescending(value => value.Id)
            .Select(value => new { value.DiscoveredFileCount, value.ErrorFileCount, value.AuditEvidenceJson })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var summary = (await ReadStateSummariesAsync(context, [rootId], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(rootId)
            ?? SourceStateSummary.Empty;
        var deletion = await context.SourceDeletionOperations.AsNoTracking()
            .SingleOrDefaultAsync(operation => operation.SourceRootId == rootId, cancellationToken)
            .ConfigureAwait(false);
        var revisions = await CurrentFileRevisions(context)
            .Where(revision => revision.SourceRootId == rootId)
            .Select(revision => new SourceRevisionRow(
                revision.Id,
                revision.CanonicalPath,
                revision.Classification,
                revision.Extension,
                revision.OriginKind,
                revision.SourceRootId,
                revision.StableSourceIdentity,
                revision.DiscoveredAtUtc,
                revision.OriginKind == 1 && revision.ParentSourceRevision != null &&
                    revision.ParentSourceRevision.SourceRootId == revision.SourceRootId
                    ? revision.ParentSourceRevision.CanonicalPath : null))
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);
        var publications = await (
                from publication in context.DocumentPublications.AsNoTracking()
                join owner in context.SourceRevisions.AsNoTracking() on publication.OwnerSourceRevisionId equals owner.Id
                join input in context.SourceRevisions.AsNoTracking() on publication.DocumentInputSourceRevisionId equals input.Id
                join branch in context.SourceProcessorBranches.AsNoTracking() on publication.SourceProcessorBranchId equals branch.Id
                join record in context.PipelineRecords.AsNoTracking() on publication.PipelineRecordId equals record.Id
                where input.SuppressedAtUtc == null && owner.SourceRootId == rootId && owner.SuppressedAtUtc == null
                    && record.Revision == publication.PipelineRecordRevision && record.CompletionCriteriaMet && !record.IsDeleted
                select new DocumentPublicationRow(
                    publication.OwnerSourceRevisionId,
                    publication.PipelineRecordId,
                    input.OriginKind,
                    branch.Id,
                    branch.CreatedAtUtc))
            .ToDictionaryAsync(publication => publication.OwnerSourceRevisionId, cancellationToken)
            .ConfigureAwait(false);
        var logicalStates = await ReadLogicalOwnerStatesAsync(context, [rootId], cancellationToken).ConfigureAwait(false);
        // The eligibility query returns unique activity IDs. A same-statement
        // left join preserves its exact proof without a correlated probe per row.
        var unadmittedLegacyText = SqlCurrentSourceActivities.UnadmittedLegacyTextIds(context)
            .Select(id => new {ActivityId=(Guid?)id});
        const long effectiveTextLimit = SourcePolicyDefaults.MaximumTextBytes;
        var activities = await (
                from activity in SqlCurrentSourceActivities.Query(context)
                join revision in context.SourceRevisions.AsNoTracking() on activity.SourceRevisionId equals revision.Id
                join assessmentValue in unadmittedLegacyText on (Guid?)activity.Id equals assessmentValue.ActivityId into assessmentValues
                from assessment in assessmentValues.DefaultIfEmpty()
                join artifactValue in context.SourceArtifacts.AsNoTracking() on revision.Id equals artifactValue.SourceRevisionId into artifactValues
                from artifact in artifactValues.DefaultIfEmpty()
                where revision.SourceRootId == rootId && revision.SuppressedAtUtc == null
                let needsAssessment = assessment.ActivityId != null
                let oversizedLegacyRefusal = revision.OriginKind == 0 && revision.ByteLength > effectiveTextLimit &&
                    activity.State == (int)SourceActivityState.DeferredPolicy && activity.Reason == "File extension is unknown to local source ingestion."
                select new SourceActivityRow(
                    activity.Id,
                    activity.SourceRevisionId,
                    activity.ActivityKind,
                    activity.ExecutionClass,
                    activity.ProcessorVersion,
                    activity.InputFingerprint,
                    needsAssessment ? (int)SourceActivityState.DeferredPolicy : activity.State,
                    oversizedLegacyRefusal || needsAssessment && revision.ByteLength > effectiveTextLimit
                        ? "File exceeds the effective UTF-8 text ingestion limit."
                        : needsAssessment ? RetainedDefaultPolicy.UnadmittedLegacyTextReason : activity.Reason,
                    activity.RequiredCapability,
                    activity.ResultingPipelineRecordId,
                    revision.SuppressedAtUtc,
                    revision.Classification,
                    revision.Extension,
                    revision.OriginKind,
                    revision.ContentSha256,
                    revision.ByteLength,
                    artifact == null ? null : artifact.ContentSha256,
                    artifact == null ? null : artifact.ByteLength,
                    artifact == null ? null : artifact.StoreRelativePath,
                    context.PipelineRecords.Any(record => record.Id == activity.ResultingPipelineRecordId &&
                        record.SourceRevisionId == revision.Id && record.CompletionCriteriaMet && !record.IsDeleted &&
                        (activity.ResultingPipelineRecordRevision == null || record.Revision == activity.ResultingPipelineRecordRevision))))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        var terminalBlockedBranches = await (
                from branch in context.SourceProcessorBranches.AsNoTracking()
                join activity in SqlCurrentSourceActivities.Query(context) on branch.SourceActivityId equals activity.Id
                join revision in context.SourceRevisions.AsNoTracking() on branch.SourceRevisionId equals revision.Id
                where revision.SourceRootId == rootId && revision.SuppressedAtUtc == null &&
                      branch.State == (int)RetainedProcessorBranchState.Blocked
                select new TerminalProcessorBranchRow(branch.Id, branch.SourceRevisionId, branch.LeaseGeneration))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var terminalBlockedBranchIds = terminalBlockedBranches.Select(branch => branch.Id).ToArray();
        var terminalAttempts = terminalBlockedBranchIds.Length == 0
            ? []
            : await context.SourceProcessorAttempts.AsNoTracking()
                .Where(attempt => terminalBlockedBranchIds.Contains(attempt.BranchId))
                .Select(attempt => new SourceProcessorAttemptRow(
                    attempt.BranchId,
                    attempt.LeaseGeneration,
                    attempt.StartedAtUtc,
                    attempt.FinishedAtUtc,
                    attempt.OutcomeCode))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        var terminalBlockedReasons = terminalBlockedBranches
            .Where(branch => !publications.ContainsKey(branch.SourceRevisionId))
            .Select(branch => new SourceActivityReasonProjection(
                "Blocked",
                terminalAttempts
                    .Where(attempt => attempt.BranchId == branch.Id)
                    .OrderByDescending(attempt => attempt.LeaseGeneration)
                    .ThenByDescending(attempt => attempt.FinishedAtUtc)
                    .ThenByDescending(attempt => attempt.StartedAtUtc)
                    .Select(attempt => attempt.OutcomeCode)
                    .FirstOrDefault(outcome => !string.IsNullOrWhiteSpace(outcome)) ?? "No reason recorded.",
                1));
        var reasons = activities
            .Where(activity => activity.OriginKind is not (2 or 3) && !publications.ContainsKey(activity.SourceRevisionId))
            .Where(activity => activity.State == (int)SourceActivityState.DeferredUnsupported ||
                activity.State == (int)SourceActivityState.DeferredPolicy ||
                activity.State == (int)SourceActivityState.FailedTerminal && !activity.PipelineCompleted)
            .Select(activity => new SourceActivityReasonProjection(
                ((SourceActivityState)activity.State).ToString(), DisplayReason(activity), 1))
            .Concat(terminalBlockedReasons)
            .GroupBy(activity => new { activity.State, activity.Reason })
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key.State).ThenBy(group => group.Key.Reason)
            .Take(20)
            .Select(group => new SourceActivityReasonProjection(group.Key.State, group.Key.Reason, group.Count()))
            .ToArray();
        var requiredCapabilities = activities
            .Where(activity => activity.OriginKind is not (2 or 3) && !publications.ContainsKey(activity.SourceRevisionId))
            .Where(activity => activity.State == (int)SourceActivityState.DeferredUnsupported &&
                !string.IsNullOrWhiteSpace(activity.RequiredCapability))
            .Select(activity => activity.RequiredCapability!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var runnableCapabilities = requiredCapabilities.Length == 0
            ? []
            : await context.SourceCapabilities.AsNoTracking()
                .Where(capability => capability.IsRunnable && capability.ExecutionClass == (int)ExecutionClass.InProcess)
                .Select(capability => new SourceCapabilityRow(
                    capability.Id, capability.ProcessorKind, capability.ProcessorVersion, capability.ProcessorFingerprint,
                    capability.AcceptedClassificationsJson, capability.OutputContract))
                .ToArrayAsync(cancellationToken)
                .ConfigureAwait(false);
        var replayActivities = activities
            .Where(activity => activity.OriginKind is not (2 or 3) && !publications.ContainsKey(activity.SourceRevisionId))
            .Where(activity => activity.State == (int)SourceActivityState.DeferredUnsupported &&
                activity.ExecutionClass == (int)ExecutionClass.DeferredCapability &&
                activity.ActivityKind == (int)SourceActivityKind.TextExtraction && activity.RequiredCapability is not null &&
                activity.ResultingPipelineRecordId is null && activity.SuppressedAtUtc is null &&
                string.Equals(activity.InputFingerprint, activity.ContentSha256, StringComparison.Ordinal) &&
                string.Equals(activity.Classification, "AcceptedUtf8Text", StringComparison.Ordinal) &&
                activity.ByteLength is >= 0 and <= SourcePolicyDefaults.MaximumTextBytes &&
                activity.ArtifactByteLength == activity.ByteLength &&
                string.Equals(activity.ArtifactContentSha256, activity.ContentSha256, StringComparison.Ordinal) &&
                string.Equals(activity.ArtifactStoreRelativePath, Path.Combine("sha256", activity.ContentSha256[..2], $"{activity.ContentSha256}.bin"), StringComparison.OrdinalIgnoreCase))
            .Select(activity => new
            {
                Activity = activity,
                Capabilities = runnableCapabilities.Where(capability =>
                    string.Equals(capability.ProcessorKind, activity.RequiredCapability, StringComparison.Ordinal) &&
                    string.Equals(capability.ProcessorVersion, activity.ProcessorVersion, StringComparison.Ordinal) &&
                    string.Equals(capability.AcceptedClassificationsJson, "[\"text/plain\"]", StringComparison.Ordinal) &&
                    string.Equals(capability.OutputContract, "pipeline:extract-utf8", StringComparison.Ordinal) &&
                    handlers.TryResolve(capability.Id, out var handler) &&
                    LocalSourceCapabilityHandlerRegistry.SameDescriptor(handler, new SourceCapabilityDescriptor(
                        capability.Id, capability.ProcessorKind, capability.ProcessorVersion, ExecutionClass.InProcess,
                        capability.ProcessorFingerprint, SourceActivityKind.TextExtraction, "AcceptedUtf8Text", capability.OutputContract))).ToArray()
            })
            .Where(value => value.Capabilities.Length == 1)
            .Select(value => new DeferredContentReplayRequest(
                value.Activity.Id,
                ActivityIdempotencyKey(value.Activity),
                value.Activity.RequiredCapability!,
                value.Capabilities[0].Id,
                value.Capabilities[0].ProcessorVersion,
                value.Capabilities[0].ProcessorFingerprint))
            .ToArray();
        var unconfirmedReasons = summary.Files.Where(file => file.Category == "Unconfirmed")
            .ToDictionary(file => file.SourceRevisionId, file => file.Reason);
        var files = ProjectFiles(root.CanonicalPath, revisions, activities, terminalBlockedBranches, terminalAttempts, publications,
            logicalStates, unconfirmedReasons);
        // Use the same current logical file projection as the table: derived OCR failures belong to
        // their source file, and completed/superseded work must not remain in current issue counts.
        var processingIssues = SourceIssuePresentation.GroupCurrentFiles(files);
        var editableScope = !source.IsOutlook && root.State != (int)SourceRootState.Deleting &&
            root.CrawlMode == (int)SourceDiscoveryMode.Filesystem
            ? new SourceScopeProjection(root.ConfigurationRevision,
                JsonSerializer.Deserialize<string[]>(root.IncludePatternsJson) ?? [],
                JsonSerializer.Deserialize<string[]>(root.ExcludePatternsJson) ?? [])
            : null;

        return new SourceRootDetailProjection(
            root.Id,
            root.DisplayName,
            root.CanonicalPath,
            ((SourceRootState)root.State).ToString(),
            scan is null ? "No scan requested" : ((SourceScanRequestState)scan.State).ToString(),
            root.LastScanCompletedAtUtc,
            lastFinishedRequest?.DiscoveredFileCount ?? 0,
            summary.Indexed,
            summary.Deferred,
            summary.Blocked,
            summary.Error,
            reasons,
            replayActivities)
        {
            LastScanIssueCount = lastFinishedRequest?.ErrorFileCount ?? 0,
            ScanIssues = SourceScanIssueSummary.FromAudit(lastFinishedRequest?.AuditEvidenceJson, lastFinishedRequest?.ErrorFileCount ?? 0),
            CurrentProcessingIssues = processingIssues,
            Files = files,
            EditableScope = editableScope,
            ScanRecovery = scanRecovery,
            DeletionPhase = deletion?.Phase,
            DeletionReason = deletion?.ReasonCode,
            DeletionProgress = deletion is null ? null : new SourceDeletionProgressProjection(
                deletion.Id, deletion.State, deletion.ResumePhase, deletion.MembershipRowsDeleted, deletion.LastProgressAtUtc)
        };
    }

    public async ValueTask<SourceRootPreview> PreviewAsync(SourceRootDraft draft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var request = ToCreateRequest(draft);
        var validation = pathPolicy.ValidateAndCanonicalise(request);
        var sourceRoot = SourceRootConfiguration.Restore(
            SourceRootId.New(),
            validation.CanonicalPath,
            request.DisplayName,
            request.Recursive,
            followLinks: false,
            request.MaximumFileBytes,
            request.IncludePatterns,
            request.ExcludePatterns,
            request.AllowedClassifications,
            SourcePolicyDefaults.MetadataReconciliationCadence, SourceRootState.Enabled, 1,
            physicalIdentityFingerprint: validation.PhysicalIdentity.IdentityFingerprint,
            requiresPhysicalIdentityValidation: true,
            discoveryMode: request.DiscoveryMode,
            repositoryIdentityFingerprint: validation.GitRepositoryIdentityFingerprint);
        var matched = 0;
        var planned = 0;
        var deferred = 0;
        var blocked = 0;
        var reasons = new List<string>();
        if (enumerator is not IBoundedSourceFileEnumerator bounded)
            throw new InvalidOperationException("Read-only Preview requires bounded source discovery.");
        await foreach (var file in bounded.PreviewAsync(sourceRoot, SourcePreviewLimits.Default, cancellationToken).ConfigureAwait(false))
        {
            matched++;
            if (file.Classification.IsAccepted)
            {
                planned++;
            }
            else if (file.Classification.Classification == SourceClassification.DeferredCapability)
            {
                deferred++;
            }
            else
            {
                blocked++;
            }

            if (!string.IsNullOrWhiteSpace(file.Classification.Reason))
            {
                reasons.Add(file.Classification.Reason);
            }
        }

        var evidence = enumerator.LastEvidence;
        reasons.AddRange(evidence.Select(item => item.Detail switch
        {
            "SourceContentNotAvailableLocally" => "Some content could not be read locally. No download was requested; check its local availability and the sync provider before rescanning.",
            "CloudDirectoryNamespaceIncomplete" => "A cloud folder has an incomplete local listing. Only materialised entries were inspected; the counts exclude other cloud items.",
            "PreviewByteLimit" => "The Preview read limit was reached, or a file was too large for the remaining sample budget.",
            "PreviewEntryLimit" or "PreviewFileLimit" => "Preview reached its sample limit. These counts are not workspace totals.",
            "PreviewTimeLimit" => "Preview reached its time limit. These counts are not workspace totals.",
            "SourceDirectoryDenied" or "SourcePathDenied" => "A source path was inaccessible or uses unsupported redirection; it was not traversed.",
            _ when item.Kind is "permission" or "security" or "identity" or "io" or "changed" => $"{item.Detail}: {SourceIssuePresentation.Guidance(item.Detail)}",
            _ => item.Detail
        }));
        return new SourceRootPreview(
            validation.CanonicalPath,
            matched,
            planned,
            deferred,
            blocked,
            evidence.Count(item => string.Equals(item.Kind, "permission", StringComparison.OrdinalIgnoreCase)),
            request.IncludePatterns.ToArray(),
            request.ExcludePatterns.ToArray(),
            reasons.Distinct(StringComparer.Ordinal).Take(20).ToArray())
        {
            IsPartial = evidence.Count != 0,
            UnavailableFileCount = evidence.Count(item => item.Kind == "unavailable")
        };
    }

    private static SourceRootListProjection ToListProjection(
        Infrastructure.SqlServer.Persistence.Entities.SourceRootConfigurationEntity root,
        int lastScanIssueCount,
        SourceStateSummary summary) =>
        new(
            root.Id,
            root.DisplayName,
            root.CanonicalPath,
            ((SourceRootState)root.State).ToString(),
            root.LastScanCompletedAtUtc,
            summary.Indexed,
            summary.Deferred,
            summary.Blocked,
            summary.Error)
        {
            LastScanIssueCount = lastScanIssueCount
        };

    internal static async ValueTask<IReadOnlyDictionary<Guid, SourceStateSummary>> ReadStateSummariesAsync(
        FluxKnowledgeDbContext context,
        IReadOnlyCollection<Guid> rootIds,
        CancellationToken cancellationToken)
    {
        if (rootIds.Count == 0)
        {
            return new Dictionary<Guid, SourceStateSummary>();
        }

        var currentFiles = CurrentFileRevisions(context).Where(revision => rootIds.Contains(revision.SourceRootId));
        var knownFiles = await currentFiles
            .Select(revision => new SourceRevisionRow(revision.Id, revision.CanonicalPath, revision.Classification,
                revision.Extension, revision.OriginKind, revision.SourceRootId, revision.StableSourceIdentity, revision.DiscoveredAtUtc,
                revision.OriginKind == 1 && revision.ParentSourceRevision != null ? revision.ParentSourceRevision.CanonicalPath : null))
            .ToArrayAsync(cancellationToken).ConfigureAwait(false);
        // Every summary/derived branch below joins this same current-owner set.
        // Empty roots need no branch plans; the overview still checks its fences.
        if (knownFiles.Length == 0) return new Dictionary<Guid, SourceStateSummary>();
        var unadmittedLegacyText = SqlCurrentSourceActivities.UnadmittedLegacyTextIds(context)
            .Select(id => new { ActivityId = (Guid?)id });
        var activityRows = await (
            from activity in SqlCurrentSourceActivities.QueryWithoutDocumentInputs(context)
            join revision in currentFiles on activity.SourceRevisionId equals revision.Id
            join assessmentValue in unadmittedLegacyText on (Guid?)activity.Id equals assessmentValue.ActivityId into assessmentValues
            from assessment in assessmentValues.DefaultIfEmpty()
            join branch in context.SourceProcessorBranches.AsNoTracking() on activity.Id equals branch.SourceActivityId into branches
            from branch in branches.DefaultIfEmpty()
            join publicationValue in context.DocumentPublications.AsNoTracking()
                .Where(value => context.SourceRevisions.Any(input => input.Id == value.DocumentInputSourceRevisionId && input.SuppressedAtUtc == null))
                on revision.Id equals publicationValue.OwnerSourceRevisionId into publicationValues
            from publication in publicationValues.DefaultIfEmpty()
            join recordValue in context.PipelineRecords.AsNoTracking() on activity.ResultingPipelineRecordId equals recordValue.Id into recordValues
            from record in recordValues.DefaultIfEmpty()
            // The unique (PipelineRecordId, SourceRevision, Stage) index permits at most
            // one Publish artifact. A nullable join avoids a correlated MAX/spool per row.
            join artifactValue in context.Artifacts.AsNoTracking().Where(artifact => artifact.Stage == (int)PipelineStage.Publish)
                on new { Id = (Guid?)record.Id, Revision = (long?)record.Revision }
                equals new { Id = (Guid?)artifactValue.PipelineRecordId, Revision = (long?)artifactValue.SourceRevision } into artifactValues
            from artifact in artifactValues.DefaultIfEmpty()
            select new
            {
                NeedsAssessment = assessment.ActivityId != null,
                IsLegacyRefusal = revision.OriginKind == 0 && activity.State == (int)SourceActivityState.DeferredPolicy &&
                    activity.Reason == "File extension is unknown to local source ingestion.",
                revision.ByteLength,
                Row = new SourceStateRow(
                revision.SourceRootId,
                activity.SourceRevisionId,
                activity.State,
                record != null && record.CompletionCriteriaMet && !record.IsDeleted &&
                    record.SourceRevisionId == revision.Id &&
                    (activity.ResultingPipelineRecordRevision == null || record.Revision == activity.ResultingPipelineRecordRevision)
                    ? activity.ResultingPipelineRecordId : null,
                branch == null ? null : branch.State,
                publication == null || !context.PipelineRecords.Any(published =>
                    published.Id == publication.PipelineRecordId && published.Revision == publication.PipelineRecordRevision &&
                    published.CompletionCriteriaMet && !published.IsDeleted) ? null : publication.PipelineRecordId,
                publication == null ? null : context.SourceRevisions
                    .Where(input => input.Id == publication.DocumentInputSourceRevisionId)
                    .Select(input => (int?)input.OriginKind).Single(),
                false,
                publication == null ? null : publication.SourceProcessorBranchId,
                null,
                publication != null && context.PipelineRecords.Any(published =>
                    published.Id == publication.PipelineRecordId && published.Revision == publication.PipelineRecordRevision &&
                    published.CompletionCriteriaMet && !published.IsDeleted)
                    ? publication.PublishedAtUtc
                    : record != null && record.CompletionCriteriaMet && !record.IsDeleted && record.SourceRevisionId == revision.Id &&
                        (activity.ResultingPipelineRecordRevision == null || record.Revision == activity.ResultingPipelineRecordRevision)
                        ? (DateTimeOffset?)artifact.CreatedAtUtc : null,
                activity.Reason,
                TranscriptPublished: revision.OriginKind == 0 && activity.ActivityKind == (int)SourceActivityKind.MediaTranscription &&
                    activity.ProcessorVersion == MediaTranscriptionDiscoveryOptions.ProcessorVersion &&
                    activity.DescriptorFingerprint == MediaTranscriptionDiscoveryOptions.DescriptorFingerprint &&
                    EF.Functions.Collate(activity.InputFingerprint, SchemaConfiguration.SchedulerFenceCollation) ==
                        EF.Functions.Collate(revision.ContentSha256, SchemaConfiguration.SchedulerFenceCollation) &&
                    record != null && record.SourceRevisionId == revision.Id && record.Revision == activity.ResultingPipelineRecordRevision &&
                    record.CompletionCriteriaMet && !record.IsDeleted && record.CurrentStage == (int)PipelineStage.Publish &&
                    artifact != null && context.Jobs.Any(job => job.PipelineRecordId == record.Id && job.SourceRevision == record.Revision &&
                        job.Stage == (int)PipelineStage.Extract && job.Operation == MediaTranscriptionGpuContracts.Operation &&
                        job.PublicState == (int)PublicJobState.Completed) &&
                    context.Jobs.Any(job => job.PipelineRecordId == record.Id && job.SourceRevision == record.Revision &&
                        job.Stage == (int)PipelineStage.Publish && job.Operation == PipelineOperations.Publish &&
                        job.PublicState == (int)PublicJobState.Completed))
            })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<SourceStateRow>(activityRows.Count);
        foreach (var value in activityRows)
        {
            var row = value.Row;
            const long limit = SourcePolicyDefaults.MaximumTextBytes;
            if (value.NeedsAssessment || value.IsLegacyRefusal && value.ByteLength > limit)
            {
                row = row with
                {
                    State = (int)SourceActivityState.DeferredPolicy,
                    Reason = value.ByteLength > limit ? "File exceeds the effective UTF-8 text ingestion limit."
                        : RetainedDefaultPolicy.UnadmittedLegacyTextReason
                };
            }
            rows.Add(row);
        }
        var logicalStates = await ReadLogicalOwnerStatesAsync(context, rootIds, cancellationToken).ConfigureAwait(false);
        foreach (var state in logicalStates.Values)
        {
            rows.Add(new SourceStateRow(
                state.SourceRootId,
                state.OwnerSourceRevisionId,
                state.Status == "Failed" ? (int)SourceActivityState.FailedTerminal :
                    state.Status == "Blocked" ? (int)SourceActivityState.DeferredPolicy :
                    state.Status == "Pending" ? (int)SourceActivityState.Pending : (int)SourceActivityState.Completed,
                null,
                null,
                state.PublishedPipelineRecordId,
                state.PublishedPipelineRecordId.HasValue ? 3 : null,
                true,
                state.BranchId,
                state.Status is "Completed" or "Skipped" ? "No extractable text" : null,
                PublishedAtUtc: state.PublishedAtUtc,
                Reason: state.Reason));
        }
        var unconfirmed = UnconfirmedRevisionIds(knownFiles);
        var inventoried = unconfirmed.Count == 0 ? [] : await (
            from entry in context.SourceInventoryEntries.AsNoTracking()
            join scan in context.SourceRootScanStates.AsNoTracking() on entry.SourceRootId equals scan.SourceRootId
            join root in context.SourceRootConfigurations.AsNoTracking() on entry.SourceRootId equals root.Id
            where entry.SourceRevisionId != null && unconfirmed.Contains(entry.SourceRevisionId.Value) &&
                rootIds.Contains(entry.SourceRootId) && !entry.IsDirectory && !entry.IsAncestor &&
                entry.LastVerifiedAtUtc != null && entry.BaselineEpoch == scan.BaselineEpoch
            select new { Id = entry.SourceRevisionId!.Value, entry.SourceRootId, entry.RelativePath, RootPath = root.CanonicalPath })
            .ToArrayAsync(cancellationToken).ConfigureAwait(false);
        var inventoryByRevision = inventoried.ToLookup(entry => entry.Id);
        var represented = rows.Select(row => row.SourceRevisionId).ToHashSet();
        rows.AddRange(knownFiles.Where(file => !represented.Contains(file.Id)).Select(file =>
        {
            var decoration = file.Classification == OutlookAttachmentDisposition.SignatureDecorationClassification;
            return new SourceStateRow(file.SourceRootId, file.Id,
                (int)(decoration ? SourceActivityState.Completed : SourceActivityState.Pending),
                null, null, null, null, false, TerminalOutcome: decoration ? "No extractable text" : null,
                Reason: decoration ? "Outlook signature image" : null);
        }));
        var statesByRevision = rows.GroupBy(row => row.SourceRevisionId).ToDictionary(g => g.Key, g => g.ToArray());
        var filesByRoot = knownFiles.GroupBy(FileBindingKey).Select(bindings =>
        {
            var provisional = bindings.Any(binding => unconfirmed.Contains(binding.Id));
            var currentBindings = provisional ? bindings.Where(binding => binding.OriginKind == 0 &&
                inventoryByRevision[binding.Id].Any(entry => entry.SourceRootId == binding.SourceRootId &&
                    string.Equals(Path.GetRelativePath(entry.RootPath, binding.CanonicalPath), entry.RelativePath,
                        StringComparison.OrdinalIgnoreCase))).Take(2).ToArray() : [];
            var inventoryConfirmed = currentBindings.Length == 1;
            var file = inventoryConfirmed ? currentBindings[0] : bindings.First();
            var stateRows = statesByRevision[file.Id];
            var state = ClassifyRevision(stateRows);
            var branch = logicalStates.TryGetValue(file.Id, out var logical) ? logical.BranchId
                : stateRows.Select(row => row.PublicationBranchId).FirstOrDefault(id => id != null);
            var category = provisional ? "Unconfirmed" : state switch
            {
                SourceRevisionProjectionState.Indexed => "Published",
                SourceRevisionProjectionState.Deferred => "Deferred",
                SourceRevisionProjectionState.Blocked => "Blocked",
                SourceRevisionProjectionState.Error => "Failed",
                SourceRevisionProjectionState.MetadataOnly => "MetadataOnly",
                SourceRevisionProjectionState.WithoutText => "NoText",
                _ => "Pending"
            };
            // A reason belongs to the same winning evidence as the outcome. In particular,
            // a selected pending successor with no reason must not inherit a predecessor error.
            var relevantReasons = stateRows.Where(row => state switch
                {
                    SourceRevisionProjectionState.Error => row.State == (int)SourceActivityState.FailedTerminal &&
                        (row.OverridesPublication || row.ResultingPipelineRecordId is null),
                    SourceRevisionProjectionState.Blocked => row.State == (int)SourceActivityState.DeferredPolicy ||
                        row.ProcessorBranchState == (int)RetainedProcessorBranchState.Blocked,
                    SourceRevisionProjectionState.Deferred => row.State == (int)SourceActivityState.DeferredUnsupported &&
                        (row.OverridesPublication || row.ResultingPipelineRecordId is null),
                    SourceRevisionProjectionState.Unresolved => row.State == (int)SourceActivityState.Pending,
                    _ => false
                }).Select(row => row.Reason).Where(reason => !string.IsNullOrWhiteSpace(reason))
                .Select(reason => reason!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var reason = provisional ? inventoryConfirmed && relevantReasons.Length > 0
                    ? string.Join("; ", relevantReasons) : "source-revision-binding-unconfirmed" : logical is not null ? logical.Reason
                : relevantReasons.Length > 0 ? string.Join("; ", relevantReasons) : null;
            return new SourceLogicalFileState(file.SourceRootId, file.Id, file.CanonicalPath, file.ArchivePath,
                category, reason, provisional ? null : branch, stateRows.Max(row => row.PublishedAtUtc), file.Classification)
            {
                RevisionDetails = provisional ? (bindings.Any(binding => binding.Id != file.Id &&
                        statesByRevision[binding.Id].Any(row => row.PublishedPipelineRecordId != null))
                    ? "More than one revision is recorded for this source binding. Another revision has a publication."
                    : "More than one revision is recorded for this source binding.") : null,
                MetadataIndexed = !provisional && (logical?.PublishedPipelineRecordId != null ||
                    stateRows.Any(row => row.PublishedPipelineRecordId != null && row.PublishedOriginKind == 3)),
                RecordedReasons = provisional ? [] : logical?.Reason is { } logicalReason ? [logicalReason] : relevantReasons
            };
        }).GroupBy(file => file.SourceRootId).ToDictionary(group => group.Key, group => group.ToArray());
        return rows.GroupBy(row => row.SourceRootId).ToDictionary(
            group => group.Key,
            group =>
            {
                var files = filesByRoot[group.Key];
                var selectedBranches = group.GroupBy(row => row.SourceRevisionId)
                    .Select(owner => logicalStates.TryGetValue(owner.Key, out var logical)
                        ? logical.BranchId : owner.Select(row => row.PublicationBranchId).FirstOrDefault(id => id != null))
                    .Where(id => id != null).Select(id => id!.Value).Distinct().ToArray();
                return new SourceStateSummary(
                    files.Count(file => file.Category == "Published"),
                    files.Count(file => file.Category == "Deferred"),
                    files.Count(file => file.Category == "Blocked"),
                    files.Count(file => file.Category == "Failed"))
                {
                    Known = files.Length,
                    Provisional = files.Count(file => file.Category == "Unconfirmed"),
                    Pending = files.Count(file => file.Category == "Pending"),
                    MetadataOnly = files.Count(file => file.Category == "MetadataOnly"),
                    WithoutText = files.Count(file => file.Category == "NoText"),
                    LastDiscoveryAtUtc = knownFiles.Where(file => file.SourceRootId == group.Key).Max(file => (DateTimeOffset?)file.DiscoveredAtUtc),
                    LastProgressAtUtc = files.Where(file => file.Category is "Published" or "MetadataOnly")
                        .Max(file => file.PublishedAtUtc),
                    SelectedBranches = selectedBranches,
                    Files = files
                };
            });
    }

    private static SourceRevisionProjectionState ClassifyRevision(IReadOnlyCollection<SourceStateRow> rows)
    {
        if (rows.Any(row => row.TranscriptPublished))
            return SourceRevisionProjectionState.Indexed;
        if (rows.Any(row => row.OverridesPublication && row.State == (int)SourceActivityState.FailedTerminal))
            return SourceRevisionProjectionState.Error;
        if (rows.Any(row => row.OverridesPublication && row.State == (int)SourceActivityState.DeferredPolicy))
            return SourceRevisionProjectionState.Blocked;
        if (rows.Any(row => row.OverridesPublication && row.State == (int)SourceActivityState.DeferredUnsupported))
            return SourceRevisionProjectionState.Deferred;
        if (rows.Any(row => row.OverridesPublication && row.State == (int)SourceActivityState.Pending))
            return SourceRevisionProjectionState.Unresolved;
        if (rows.Any(row => row.OverridesPublication && row.TerminalOutcome == "No extractable text"))
            return SourceRevisionProjectionState.WithoutText;
        if (rows.Any(row => row.PublishedPipelineRecordId is not null && row.PublishedOriginKind == 2))
            return SourceRevisionProjectionState.Indexed;
        if (rows.Any(row => row.OverridesPublication && row.PublishedPipelineRecordId.HasValue && row.PublishedOriginKind == 3))
            return SourceRevisionProjectionState.MetadataOnly;
        if (rows.Any(row => row.State == (int)SourceActivityState.FailedTerminal && row.ResultingPipelineRecordId is null))
            return SourceRevisionProjectionState.Error;
        if (rows.Any(row => row.ProcessorBranchState == (int)RetainedProcessorBranchState.Blocked ||
                            row.State == (int)SourceActivityState.DeferredPolicy)) return SourceRevisionProjectionState.Blocked;
        if (rows.Any(row => row.State == (int)SourceActivityState.DeferredUnsupported && row.ResultingPipelineRecordId is null))
            return SourceRevisionProjectionState.Deferred;
        if (rows.Any(row => row.TerminalOutcome == "No extractable text")) return SourceRevisionProjectionState.WithoutText;
        if (rows.Any(row => row.PublishedPipelineRecordId != null && row.PublishedOriginKind == 3)) return SourceRevisionProjectionState.MetadataOnly;
        if (rows.Any(row => row.State is (int)SourceActivityState.Completed or (int)SourceActivityState.FailedTerminal &&
                            row.ResultingPipelineRecordId is not null))
            return SourceRevisionProjectionState.Indexed;
        return SourceRevisionProjectionState.Unresolved;
    }

    // Suppression is authoritative. Multiple unsuppressed bindings remain provisional:
    // a higher revision number does not prove the winner when content reverts during a scan.
    private static IQueryable<SourceRevisionEntity> CurrentFileRevisions(FluxKnowledgeDbContext context) =>
        context.SourceRevisions.AsNoTracking().Where(revision => revision.SuppressedAtUtc == null &&
            revision.OriginKind != 2 && revision.OriginKind != 3 &&
            (revision.OriginKind == 0 || !context.SourceRevisions.Any(owner =>
                owner.Id == revision.ParentSourceRevisionId && owner.SuppressedAtUtc != null)));

    private static (Guid Root, string Path) FileBindingKey(SourceRevisionRow revision) =>
        (revision.SourceRootId, revision.OriginKind == 0 ? revision.CanonicalPath.ToUpperInvariant() : revision.CanonicalPath);

    private static HashSet<Guid> UnconfirmedRevisionIds(IReadOnlyList<SourceRevisionRow> revisions) =>
        revisions.GroupBy(FileBindingKey).Where(group => group.Count() > 1).SelectMany(group => group.Select(file => file.Id))
            .Concat(revisions.GroupBy(file => (file.SourceRootId, file.StableSourceIdentity)).Where(group => group.Count() > 1)
                .SelectMany(group => group.Select(file => file.Id))).ToHashSet();

    private static SourceRootCreateRequest ToCreateRequest(SourceRootDraft draft) =>
        new(
            draft.FullPath,
            string.IsNullOrWhiteSpace(draft.DisplayName) ? "Local source root" : draft.DisplayName,
            draft.Recursive,
            draft.IncludePatterns,
            draft.ExcludePatterns,
            FollowLinks: false,
            draft.MaximumFileBytes,
            draft.IndexSourceText ? ["text/plain", "text/x-source-code"] : ["text/plain"],
            SourcePolicyDefaults.MetadataReconciliationCadence,
            string.IsNullOrWhiteSpace(draft.RequestedBy) ? "local-operator" : draft.RequestedBy, DiscoveryMode: draft.DiscoveryMode);

    private static IReadOnlyList<SourceFileProjection> ProjectFiles(
        string rootCanonicalPath,
        IReadOnlyList<SourceRevisionRow> revisions,
        IReadOnlyList<SourceActivityRow> activities,
        IReadOnlyList<TerminalProcessorBranchRow> terminalBlockedBranches,
        IReadOnlyList<SourceProcessorAttemptRow> terminalAttempts,
        IReadOnlyDictionary<Guid, DocumentPublicationRow> publications,
        IReadOnlyDictionary<Guid, LogicalOwnerStateRow> logicalStates,
        IReadOnlyDictionary<Guid, string?> unconfirmedReasons)
    {
        var unconfirmed = UnconfirmedRevisionIds(revisions);
        return revisions.Where(revision => revision.OriginKind is not (2 or 3)).GroupBy(FileBindingKey).Select(bindings =>
        {
            var revision = bindings.First();
            SourceFileProjection ProjectFile(string fileName, string relativePath, string classification,
                string status, string? reason, Guid? recordId)
            {
                var isArchiveMember = revision.OriginKind == 1;
                var opaque = isArchiveMember && ArchiveMemberIdentity.IsOpaqueLocator(revision.CanonicalPath);
                return new SourceFileProjection(opaque ? "Retained archive member" : fileName,
                    opaque ? revision.ArchivePath ?? "Retained archive member" : relativePath,
                    classification, status, reason, recordId)
                {
                    ArchiveMemberPath = isArchiveMember ? revision.CanonicalPath : null,
                    ArchivePath = isArchiveMember ? revision.ArchivePath : null
                };
            }

            if (unconfirmed.Contains(revision.Id))
            {
                var path = RelativePath(rootCanonicalPath, revision.CanonicalPath);
                return ProjectFile(Path.GetFileName(path), path, revision.Classification, "Unconfirmed",
                    bindings.Select(binding => unconfirmedReasons.GetValueOrDefault(binding.Id)).FirstOrDefault(reason => reason != null)
                        ?? "source-revision-binding-unconfirmed", null);
            }
            logicalStates.TryGetValue(revision.Id, out var logicalState);
            if (publications.TryGetValue(revision.Id, out var publication))
            {
                var publishedRelativePath = RelativePath(rootCanonicalPath, revision.CanonicalPath);
                if (logicalState is not null)
                {
                    return ProjectFile(
                        Path.GetFileName(publishedRelativePath),
                        publishedRelativePath,
                        PublishedDocumentClassification(revision.Extension, revision.Classification),
                        logicalState.Status,
                        logicalState.Reason,
                        logicalState.PublishedPipelineRecordId.HasValue ? null : publication.PipelineRecordId);
                }
                return ProjectFile(
                    Path.GetFileName(publishedRelativePath),
                    publishedRelativePath,
                    PublishedDocumentClassification(revision.Extension, revision.Classification),
                    publication.InputOriginKind == 3 ? "Metadata indexed" : "Indexed",
                    publication.InputOriginKind == 3 ? "media-metadata-only" : null,
                    publication.PipelineRecordId);
            }
            if (logicalState is not null)
            {
                var logicalRelativePath = RelativePath(rootCanonicalPath, revision.CanonicalPath);
                return ProjectFile(
                    Path.GetFileName(logicalRelativePath),
                    logicalRelativePath,
                    revision.Classification,
                    logicalState.Status,
                    logicalState.Reason,
                    null);
            }
            if (revision.Classification == OutlookAttachmentDisposition.SignatureDecorationClassification)
            {
                var path = RelativePath(rootCanonicalPath, revision.CanonicalPath);
                return ProjectFile(Path.GetFileName(path), path, revision.Classification, "Skipped", "Outlook signature image", null);
            }

            var revisionActivities = activities.Where(activity => activity.SourceRevisionId == revision.Id).ToArray();
            var revisionBranches = terminalBlockedBranches.Where(branch => branch.SourceRevisionId == revision.Id).ToArray();
            var state = ClassifyRevision(revisionActivities, revisionBranches.Length > 0);
            var relativePath = RelativePath(rootCanonicalPath, revision.CanonicalPath);
            return ProjectFile(
                Path.GetFileName(relativePath),
                relativePath,
                revision.Classification,
                DisplayStatus(state),
                DisplayFileReason(state, revisionActivities, revisionBranches, terminalAttempts),
                state == SourceRevisionProjectionState.Indexed
                    ? revisionActivities
                        .Where(activity => activity.PipelineCompleted && activity.ResultingPipelineRecordId is not null)
                        .Select(activity => activity.ResultingPipelineRecordId)
                        .FirstOrDefault()
                    : null);
        })
        .OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase)
        .ToArray();
    }

    private static async ValueTask<IReadOnlyDictionary<Guid, LogicalOwnerStateRow>> ReadLogicalOwnerStatesAsync(
        FluxKnowledgeDbContext context,
        IReadOnlyCollection<Guid> rootIds,
        CancellationToken cancellationToken)
    {
        if (rootIds.Count == 0)
        {
            return new Dictionary<Guid, LogicalOwnerStateRow>();
        }

        var currentOwners = CurrentFileRevisions(context).Where(owner => rootIds.Contains(owner.SourceRootId));
        // Both queries bind the activity to the current owner revision. Manual
        // recovery evidence belongs only to document inputs, excluded above.
        var ownerActivities = SqlCurrentSourceActivities.QueryWithoutDocumentInputs(context);
        var noContent = await (
                from branch in context.SourceProcessorBranches.AsNoTracking()
                join owner in currentOwners on branch.SourceRevisionId equals owner.Id
                join ownerActivity in ownerActivities on branch.SourceActivityId equals ownerActivity.Id
                join member in context.SourceProcessorBranchMembers.AsNoTracking() on branch.Id equals member.BranchId
                where rootIds.Contains(owner.SourceRootId) && owner.SuppressedAtUtc == null &&
                      branch.State == (int)RetainedProcessorBranchState.Completed && branch.CompletedMemberCount == 0 &&
                      (branch.ProcessorVersion == OoxmlStructuralTextProcessor.Capability.ProcessorVersion && branch.ProcessorFingerprint == OoxmlStructuralTextProcessor.Capability.ProcessorFingerprint || branch.ProcessorVersion == OoxmlStructuralTextProcessor.PreviousProcessorVersion && branch.ProcessorFingerprint == OoxmlStructuralTextProcessor.PreviousProcessorFingerprint || branch.ProcessorVersion == OoxmlStructuralTextProcessor.Version3ProcessorVersion && branch.ProcessorFingerprint == OoxmlStructuralTextProcessor.Version3ProcessorFingerprint || branch.ProcessorVersion == OoxmlStructuralTextProcessor.LegacyProcessorVersion && branch.ProcessorFingerprint == OoxmlStructuralTextProcessor.LegacyProcessorFingerprint) &&
                      ownerActivity.SourceRevisionId == owner.Id &&
                      EF.Functions.Collate(ownerActivity.InputFingerprint, SchemaConfiguration.SchedulerFenceCollation) ==
                          EF.Functions.Collate(branch.InputSha256, SchemaConfiguration.SchedulerFenceCollation) &&
                      EF.Functions.Collate(ownerActivity.ProcessorVersion, SchemaConfiguration.SchedulerFenceCollation) ==
                          EF.Functions.Collate(branch.ProcessorVersion, SchemaConfiguration.SchedulerFenceCollation) &&
                      EF.Functions.Collate(ownerActivity.DescriptorFingerprint, SchemaConfiguration.SchedulerFenceCollation) ==
                          EF.Functions.Collate(branch.ProcessorFingerprint, SchemaConfiguration.SchedulerFenceCollation) &&
                      member.Disposition == "skipped" && member.ReasonCode == "office-document-no-extractable-text" &&
                      context.SourceProcessorBranchMembers.Count(other => other.BranchId == branch.Id) == 1
                select new LogicalOwnerStateRow(
                    owner.SourceRootId, owner.Id, branch.Id, branch.CreatedAtUtc, 2,
                    "Completed", "office-document-no-extractable-text"))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var decorativeImages = await (
                from branch in context.SourceProcessorBranches.AsNoTracking()
                join owner in currentOwners on branch.SourceRevisionId equals owner.Id
                join member in context.SourceProcessorBranchMembers.AsNoTracking() on branch.Id equals member.BranchId
                join child in context.SourceRevisions.AsNoTracking() on member.ChildSourceRevisionId equals child.Id into children
                from child in children.DefaultIfEmpty()
                where branch.State == (int)RetainedProcessorBranchState.Completed &&
                      (branch.ProcessorFingerprint == MediaMetadataRetainedProcessor.Capability.ProcessorFingerprint ||
                       branch.ProcessorFingerprint == ImageDocumentInputProcessor.Capability.ProcessorFingerprint) &&
                      (branch.CompletedMemberCount == 0 && member.Disposition == "skipped" &&
                       member.ReasonCode == OutlookDecorativeImage.Reason ||
                       branch.CompletedMemberCount == 1 && member.Disposition == "completed" && child != null &&
                       child.ParentSourceRevisionId == owner.Id && child.SourceRootId == owner.SourceRootId &&
                       (child.OriginKind == 3 && branch.ProcessorFingerprint == MediaMetadataRetainedProcessor.Capability.ProcessorFingerprint ||
                        child.OriginKind == 2 && branch.ProcessorFingerprint == ImageDocumentInputProcessor.Capability.ProcessorFingerprint) &&
                       child.SuppressedAtUtc != null && child.RetentionEvidenceJson == OutlookDecorativeImage.RetentionEvidence)
                select new LogicalOwnerStateRow(owner.SourceRootId, owner.Id, branch.Id, branch.CreatedAtUtc,
                    branch.ProcessorFingerprint == ImageDocumentInputProcessor.Capability.ProcessorFingerprint ? 2 : 1,
                    "Skipped", "Decorative Outlook image"))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var childJobs = await (
                from branch in context.SourceProcessorBranches.AsNoTracking()
                join owner in currentOwners on branch.SourceRevisionId equals owner.Id
                join member in context.SourceProcessorBranchMembers.AsNoTracking() on branch.Id equals member.BranchId
                join child in context.SourceRevisions.AsNoTracking() on member.ChildSourceRevisionId equals child.Id
                join childActivity in context.SourceActivities.AsNoTracking() on member.ChildSourceActivityId equals childActivity.Id
                join job in context.Jobs.AsNoTracking() on new
                {
                    Id = childActivity.ResultingPipelineRecordId!.Value,
                    Revision = childActivity.ResultingPipelineRecordRevision!.Value
                } equals new { Id = job.PipelineRecordId, Revision = job.SourceRevision }
                where rootIds.Contains(owner.SourceRootId) && owner.SuppressedAtUtc == null && child.SuppressedAtUtc == null &&
                      branch.State == (int)RetainedProcessorBranchState.Completed && member.Disposition == "completed" &&
                      child.ParentSourceRevisionId == owner.Id && child.OriginKind >= 2 && child.OriginKind <= 3 &&
                      childActivity.SourceRevisionId == child.Id && childActivity.ResultingPipelineRecordId != null &&
                      childActivity.ResultingPipelineRecordRevision != null
                select new LogicalChildJobRow(
                    owner.SourceRootId, owner.Id, branch.Id, branch.CreatedAtUtc,
                    child.OriginKind == 3 ? 1 : 2, job.PublicState, job.Reason))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        // JSON metadata completes the ordinary publish stage without a document selector.
        // Only project completion if the owner, retained output and publish generation still agree.
        var publishedMetadata = await (
                from branch in context.SourceProcessorBranches.AsNoTracking()
                join owner in currentOwners on branch.SourceRevisionId equals owner.Id
                join ownerActivity in context.SourceActivities.AsNoTracking() on branch.SourceActivityId equals ownerActivity.Id
                join member in context.SourceProcessorBranchMembers.AsNoTracking() on branch.Id equals member.BranchId
                join child in context.SourceRevisions.AsNoTracking() on member.ChildSourceRevisionId equals child.Id
                join childActivity in context.SourceActivities.AsNoTracking() on member.ChildSourceActivityId equals childActivity.Id
                join record in context.PipelineRecords.AsNoTracking() on childActivity.ResultingPipelineRecordId equals (Guid?)record.Id
                join artifact in context.Artifacts.AsNoTracking() on new { Id = record.Id, record.Revision }
                    equals new { Id = artifact.PipelineRecordId, Revision = artifact.SourceRevision }
                where branch.State == (int)RetainedProcessorBranchState.Completed && branch.CompletedMemberCount == 1 &&
                      (branch.ProcessorVersion == MediaMetadataRetainedProcessor.Capability.ProcessorVersion &&
                       branch.ProcessorFingerprint == MediaMetadataRetainedProcessor.Capability.ProcessorFingerprint ||
                       branch.ProcessorVersion == MediaMetadataRetainedProcessor.LegacyProcessorVersion &&
                       branch.ProcessorFingerprint == MediaMetadataRetainedProcessor.LegacyProcessorFingerprint) &&
                      ownerActivity.SourceRevisionId == owner.Id &&
                      ownerActivity.State != (int)SourceActivityState.CancelledSuperseded &&
                      EF.Functions.Collate(owner.ContentSha256, SchemaConfiguration.SchedulerFenceCollation) ==
                          EF.Functions.Collate(branch.InputSha256, SchemaConfiguration.SchedulerFenceCollation) &&
                      EF.Functions.Collate(ownerActivity.InputFingerprint, SchemaConfiguration.SchedulerFenceCollation) ==
                          EF.Functions.Collate(branch.InputSha256, SchemaConfiguration.SchedulerFenceCollation) &&
                      EF.Functions.Collate(ownerActivity.ProcessorVersion, SchemaConfiguration.SchedulerFenceCollation) ==
                          EF.Functions.Collate(branch.ProcessorVersion, SchemaConfiguration.SchedulerFenceCollation) &&
                      EF.Functions.Collate(ownerActivity.DescriptorFingerprint, SchemaConfiguration.SchedulerFenceCollation) ==
                          EF.Functions.Collate(branch.ProcessorFingerprint, SchemaConfiguration.SchedulerFenceCollation) &&
                      member.Disposition == "completed" && member.ByteLength == child.ByteLength &&
                      context.SourceProcessorBranchMembers.Count(other => other.BranchId == branch.Id) == 1 &&
                      child.ParentSourceRevisionId == owner.Id && child.SourceRootId == owner.SourceRootId &&
                      child.OriginKind == 3 && child.Extension == ".json" && child.Classification == "AcceptedUtf8Text" &&
                      child.SuppressedAtUtc == null && childActivity.SourceRevisionId == child.Id &&
                      childActivity.State == (int)SourceActivityState.Completed &&
                      EF.Functions.Collate(childActivity.InputFingerprint, SchemaConfiguration.SchedulerFenceCollation) ==
                          EF.Functions.Collate(child.ContentSha256, SchemaConfiguration.SchedulerFenceCollation) &&
                      record.SourceRevisionId == child.Id && record.Revision == childActivity.ResultingPipelineRecordRevision &&
                      EF.Functions.Collate(record.ContentHash, SchemaConfiguration.SchedulerFenceCollation) ==
                          EF.Functions.Collate(child.ContentSha256, SchemaConfiguration.SchedulerFenceCollation) &&
                      !record.IsDeleted && record.CompletionCriteriaMet && record.CurrentStage == (int)PipelineStage.Publish &&
                      artifact.Stage == (int)PipelineStage.Publish &&
                      context.SourceArtifacts.Any(retained => retained.SourceRevisionId == child.Id && retained.ByteLength == child.ByteLength &&
                          EF.Functions.Collate(retained.ContentSha256, SchemaConfiguration.SchedulerFenceCollation) ==
                              EF.Functions.Collate(child.ContentSha256, SchemaConfiguration.SchedulerFenceCollation)) &&
                      context.Jobs.Any(job => job.PipelineRecordId == record.Id && job.SourceRevision == record.Revision &&
                          job.Stage == (int)PipelineStage.Publish && job.Operation == PipelineOperations.Publish &&
                          job.PublicState == (int)PublicJobState.Completed)
                select new LogicalOwnerStateRow(owner.SourceRootId, owner.Id, branch.Id, branch.CreatedAtUtc,
                    1, "Metadata indexed", "media-metadata-only", record.Id, artifact.CreatedAtUtc))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var publishedMetadataBranches = publishedMetadata.Select(value => value.BranchId).ToHashSet();

        var incompleteBranches = await (
                from branch in context.SourceProcessorBranches.AsNoTracking()
                join owner in currentOwners on branch.SourceRevisionId equals owner.Id
                join ownerActivity in ownerActivities on branch.SourceActivityId equals ownerActivity.Id
                where rootIds.Contains(owner.SourceRootId) && owner.SuppressedAtUtc == null &&
                      (branch.State != (int)RetainedProcessorBranchState.Completed ||
                       ((branch.ProcessorVersion == MediaMetadataRetainedProcessor.Capability.ProcessorVersion &&
                         branch.ProcessorFingerprint == MediaMetadataRetainedProcessor.Capability.ProcessorFingerprint ||
                         branch.ProcessorVersion == MediaMetadataRetainedProcessor.LegacyProcessorVersion &&
                         branch.ProcessorFingerprint == MediaMetadataRetainedProcessor.LegacyProcessorFingerprint) &&
                        ownerActivity.State != (int)SourceActivityState.CancelledSuperseded &&
                        EF.Functions.Collate(branch.InputSha256, SchemaConfiguration.SchedulerFenceCollation) ==
                            EF.Functions.Collate(owner.ContentSha256, SchemaConfiguration.SchedulerFenceCollation)) ||
                       branch.ProcessorVersion == ZipArchiveRetainedProcessor.Capability.ProcessorVersion && branch.ProcessorFingerprint == ZipArchiveRetainedProcessor.Capability.ProcessorFingerprint ||
                       branch.ProcessorVersion == ZipArchiveRetainedProcessor.LegacyProcessorVersion && branch.ProcessorFingerprint == ZipArchiveRetainedProcessor.LegacyProcessorFingerprint ||
                       branch.ProcessorVersion == TarArchiveRetainedProcessor.Capability.ProcessorVersion && branch.ProcessorFingerprint == TarArchiveRetainedProcessor.Capability.ProcessorFingerprint ||
                       branch.ProcessorVersion == TarArchiveRetainedProcessor.LegacyProcessorVersion && branch.ProcessorFingerprint == TarArchiveRetainedProcessor.LegacyProcessorFingerprint) &&
                      ownerActivity.SourceRevisionId == owner.Id &&
                      EF.Functions.Collate(ownerActivity.InputFingerprint, SchemaConfiguration.SchedulerFenceCollation) ==
                          EF.Functions.Collate(branch.InputSha256, SchemaConfiguration.SchedulerFenceCollation) &&
                      EF.Functions.Collate(ownerActivity.ProcessorVersion, SchemaConfiguration.SchedulerFenceCollation) ==
                          EF.Functions.Collate(branch.ProcessorVersion, SchemaConfiguration.SchedulerFenceCollation) &&
                      EF.Functions.Collate(ownerActivity.DescriptorFingerprint, SchemaConfiguration.SchedulerFenceCollation) ==
                          EF.Functions.Collate(branch.ProcessorFingerprint, SchemaConfiguration.SchedulerFenceCollation) &&
                      (((branch.ProcessorVersion == OoxmlStructuralTextProcessor.Capability.ProcessorVersion && branch.ProcessorFingerprint == OoxmlStructuralTextProcessor.Capability.ProcessorFingerprint || branch.ProcessorVersion == OoxmlStructuralTextProcessor.PreviousProcessorVersion && branch.ProcessorFingerprint == OoxmlStructuralTextProcessor.PreviousProcessorFingerprint || branch.ProcessorVersion == OoxmlStructuralTextProcessor.Version3ProcessorVersion && branch.ProcessorFingerprint == OoxmlStructuralTextProcessor.Version3ProcessorFingerprint || branch.ProcessorVersion == OoxmlStructuralTextProcessor.LegacyProcessorVersion && branch.ProcessorFingerprint == OoxmlStructuralTextProcessor.LegacyProcessorFingerprint)) ||
                       (branch.ProcessorVersion == VisioDocumentInputProcessor.Capability.ProcessorVersion &&
                        branch.ProcessorFingerprint == VisioDocumentInputProcessor.Capability.ProcessorFingerprint) ||
                       (branch.ProcessorVersion == PdfDocumentProcessor.Capability.ProcessorVersion &&
                        branch.ProcessorFingerprint == PdfDocumentProcessor.Capability.ProcessorFingerprint) ||
                       (branch.ProcessorVersion == ImageDocumentInputProcessor.Capability.ProcessorVersion &&
                        branch.ProcessorFingerprint == ImageDocumentInputProcessor.Capability.ProcessorFingerprint) ||
                       ((branch.ProcessorVersion == MediaMetadataRetainedProcessor.Capability.ProcessorVersion && branch.ProcessorFingerprint == MediaMetadataRetainedProcessor.Capability.ProcessorFingerprint || branch.ProcessorVersion == MediaMetadataRetainedProcessor.LegacyProcessorVersion && branch.ProcessorFingerprint == MediaMetadataRetainedProcessor.LegacyProcessorFingerprint)) ||
                       (branch.ProcessorVersion == ZipArchiveRetainedProcessor.Capability.ProcessorVersion && branch.ProcessorFingerprint == ZipArchiveRetainedProcessor.Capability.ProcessorFingerprint) ||
                       (branch.ProcessorVersion == ZipArchiveRetainedProcessor.LegacyProcessorVersion && branch.ProcessorFingerprint == ZipArchiveRetainedProcessor.LegacyProcessorFingerprint) ||
                       (branch.ProcessorVersion == TarArchiveRetainedProcessor.Capability.ProcessorVersion && branch.ProcessorFingerprint == TarArchiveRetainedProcessor.Capability.ProcessorFingerprint) ||
                       (branch.ProcessorVersion == TarArchiveRetainedProcessor.LegacyProcessorVersion && branch.ProcessorFingerprint == TarArchiveRetainedProcessor.LegacyProcessorFingerprint))
                select new LogicalBranchExecutionRow(
                    owner.SourceRootId,
                    owner.Id,
                    branch.Id,
                    branch.CreatedAtUtc,
                    (branch.ProcessorFingerprint == MediaMetadataRetainedProcessor.Capability.ProcessorFingerprint || branch.ProcessorFingerprint == MediaMetadataRetainedProcessor.LegacyProcessorFingerprint) ? 1 : 2,
                    branch.State,
                    branch.LeaseGeneration))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var incompleteBranchIds = incompleteBranches.Where(value => value.State == (int)RetainedProcessorBranchState.Blocked)
            .Select(value => value.BranchId).ToArray();
        var incompleteAttempts = incompleteBranchIds.Length == 0
            ? []
            : await context.SourceProcessorAttempts.AsNoTracking()
                .Where(attempt => incompleteBranchIds.Contains(attempt.BranchId))
                .Select(attempt => new SourceProcessorAttemptRow(
                    attempt.BranchId,
                    attempt.LeaseGeneration,
                    attempt.StartedAtUtc,
                    attempt.FinishedAtUtc,
                    attempt.OutcomeCode))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        // A newer metadata branch holds the file at Pending until its own output publishes.
        var incompleteStates = incompleteBranches
            .Where(branch => !publishedMetadataBranches.Contains(branch.BranchId))
            .Select(branch => new LogicalOwnerStateRow(
                branch.SourceRootId,
                branch.OwnerSourceRevisionId,
                branch.BranchId,
                branch.BranchCreatedAtUtc,
                branch.Priority,
                branch.State == (int)RetainedProcessorBranchState.Completed && branch.Priority == 2 ? "Completed" :
                    branch.State == (int)RetainedProcessorBranchState.Blocked ? "Blocked" : "Pending",
                branch.State == (int)RetainedProcessorBranchState.Completed && branch.Priority == 2 ? "archive-expansion-completed-members-counted-separately" :
                branch.State == (int)RetainedProcessorBranchState.Blocked
                    ? incompleteAttempts
                        .Where(attempt => attempt.BranchId == branch.BranchId)
                        .OrderByDescending(attempt => attempt.LeaseGeneration)
                        .ThenByDescending(attempt => attempt.FinishedAtUtc)
                        .ThenByDescending(attempt => attempt.StartedAtUtc)
                        .Select(attempt => attempt.OutcomeCode)
                        .FirstOrDefault(outcome => !string.IsNullOrWhiteSpace(outcome)) ?? "processor-branch-blocked"
                    : null));

        var candidates = noContent.Concat(decorativeImages).Concat(childJobs
                .GroupBy(value => new
                {
                    value.SourceRootId,
                    value.OwnerSourceRevisionId,
                    value.BranchId,
                    value.BranchCreatedAtUtc,
                    value.Priority
                })
                .Select(group => group.Any(value => value.JobState == (int)PublicJobState.Failed)
                    ? new LogicalOwnerStateRow(
                        group.Key.SourceRootId, group.Key.OwnerSourceRevisionId, group.Key.BranchId,
                        group.Key.BranchCreatedAtUtc, group.Key.Priority, "Failed",
                        group.Where(value => value.JobState == (int)PublicJobState.Failed)
                            .Select(value => value.Reason).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "pipeline-failed")
                    : group.Any(value => value.JobState != (int)PublicJobState.Completed)
                        ? new LogicalOwnerStateRow(
                            group.Key.SourceRootId, group.Key.OwnerSourceRevisionId, group.Key.BranchId,
                            group.Key.BranchCreatedAtUtc, group.Key.Priority, "Pending", null)
                        : null)
                .Where(static value => value is not null)
                .Select(static value => value!))
            .Concat(incompleteStates)
            .Concat(publishedMetadata)
            .GroupBy(value => value.OwnerSourceRevisionId)
            .Select(group => group.OrderByDescending(value => value.Priority)
                .ThenByDescending(value => value.BranchCreatedAtUtc)
                .ThenByDescending(value => value.BranchId.ToString("N"), StringComparer.Ordinal)
                .First())
            .ToArray();

        var publicationBranches = await (
                from publication in context.DocumentPublications.AsNoTracking()
                join branch in context.SourceProcessorBranches.AsNoTracking() on publication.SourceProcessorBranchId equals branch.Id
                join input in context.SourceRevisions.AsNoTracking() on publication.DocumentInputSourceRevisionId equals input.Id
                where input.SuppressedAtUtc == null &&
                      candidates.Select(value => value.OwnerSourceRevisionId).Contains(publication.OwnerSourceRevisionId)
                select new PublicationBranchRow(
                    publication.OwnerSourceRevisionId, branch.Id, branch.CreatedAtUtc, input.OriginKind == 3 ? 1 : 2))
            .ToDictionaryAsync(value => value.OwnerSourceRevisionId, cancellationToken).ConfigureAwait(false);

        return candidates
            .Where(candidate => !publicationBranches.TryGetValue(candidate.OwnerSourceRevisionId, out var publication) ||
                candidate.Priority > publication.Priority ||
                candidate.Priority == publication.Priority &&
                (candidate.BranchCreatedAtUtc > publication.BranchCreatedAtUtc ||
                 candidate.BranchCreatedAtUtc == publication.BranchCreatedAtUtc &&
                 string.CompareOrdinal(candidate.BranchId.ToString("N"), publication.BranchId.ToString("N")) > 0))
            .ToDictionary(value => value.OwnerSourceRevisionId);
    }

    private static string PublishedDocumentClassification(string extension, string fallback) => extension.ToLowerInvariant() switch
    {
        ".vsdx" => "VsdxDocumentContainer",
        ".pdf" => "PdfDocumentContainer",
        ".jpg" or ".jpeg" or ".png" => "ImageDocumentContainer",
        _ => fallback
    };

    private static SourceRevisionProjectionState ClassifyRevision(
        IReadOnlyCollection<SourceActivityRow> activities,
        bool hasBlockedProcessorBranch) =>
        ClassifyRevision(activities.Select(activity => new SourceStateRow(
            Guid.Empty,
            activity.SourceRevisionId,
            activity.State,
            activity.PipelineCompleted ? activity.ResultingPipelineRecordId : null,
            hasBlockedProcessorBranch ? (int)RetainedProcessorBranchState.Blocked : null,
            null,
            null,
            false)).ToArray());

    private static string DisplayStatus(SourceRevisionProjectionState state) => state switch
    {
        SourceRevisionProjectionState.Indexed => "Indexed",
        SourceRevisionProjectionState.Deferred => "Deferred",
        SourceRevisionProjectionState.Blocked => "Blocked",
        SourceRevisionProjectionState.Error => "Failed",
        _ => "Pending"
    };

    private static string? DisplayFileReason(
        SourceRevisionProjectionState state,
        IReadOnlyList<SourceActivityRow> activities,
        IReadOnlyList<TerminalProcessorBranchRow> branches,
        IReadOnlyList<SourceProcessorAttemptRow> attempts) => state switch
    {
        SourceRevisionProjectionState.Error => activities
            .Where(activity => activity.State == (int)SourceActivityState.FailedTerminal && !activity.PipelineCompleted)
            .Select(DisplayReason)
            .FirstOrDefault(),
        SourceRevisionProjectionState.Blocked => activities
            .Where(activity => activity.State == (int)SourceActivityState.DeferredPolicy)
            .Select(DisplayReason)
            .FirstOrDefault() ?? BranchReason(branches, attempts),
        SourceRevisionProjectionState.Deferred => activities
            .Where(activity => activity.State == (int)SourceActivityState.DeferredUnsupported && activity.ResultingPipelineRecordId is null)
            .Select(DisplayReason)
            .FirstOrDefault(),
        _ => null
    };

    private static string? BranchReason(
        IReadOnlyList<TerminalProcessorBranchRow> branches,
        IReadOnlyList<SourceProcessorAttemptRow> attempts) => branches
        .Select(branch => attempts
            .Where(attempt => attempt.BranchId == branch.Id)
            .OrderByDescending(attempt => attempt.LeaseGeneration)
            .ThenByDescending(attempt => attempt.FinishedAtUtc)
            .ThenByDescending(attempt => attempt.StartedAtUtc)
            .Select(attempt => attempt.OutcomeCode)
            .FirstOrDefault(outcome => !string.IsNullOrWhiteSpace(outcome)))
        .FirstOrDefault(reason => !string.IsNullOrWhiteSpace(reason));

    private static string RelativePath(string rootCanonicalPath, string canonicalPath)
    {
        var root = rootCanonicalPath.TrimEnd('\\', '/');
        if (canonicalPath.Length > root.Length &&
            canonicalPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
            canonicalPath[root.Length] is '\\' or '/')
        {
            return canonicalPath[(root.Length + 1)..];
        }

        return Path.GetFileName(canonicalPath);
    }

    private static string ActivityIdempotencyKey(SourceActivityRow activity) =>
        SourceActivity.Restore(
            new SourceActivityId(activity.Id),
            new SourceRevisionId(activity.SourceRevisionId),
            (SourceActivityKind)activity.ActivityKind,
            (ExecutionClass)activity.ExecutionClass,
            activity.ProcessorVersion,
            activity.InputFingerprint,
            activity.RequiredCapability,
            (SourceActivityState)activity.State,
            activity.Reason).IdempotencyKey;

    private static string DisplayReason(SourceActivityRow activity) =>
        string.Equals(activity.Reason, "Binary signature requires a capability that is not registered.", StringComparison.Ordinal) &&
        string.Equals(activity.Extension, ".pdf", StringComparison.OrdinalIgnoreCase)
            ? "pdf-parser-unavailable"
            : string.IsNullOrWhiteSpace(activity.Reason) ? "No reason recorded." : activity.Reason;

    private sealed record SourceActivityRow(
        Guid Id,
        Guid SourceRevisionId,
        int ActivityKind,
        int ExecutionClass,
        string ProcessorVersion,
        string InputFingerprint,
        int State,
        string? Reason,
        string? RequiredCapability,
        Guid? ResultingPipelineRecordId,
        DateTimeOffset? SuppressedAtUtc,
        string Classification,
        string Extension,
        int OriginKind,
        string ContentSha256,
        long ByteLength,
        string? ArtifactContentSha256,
        long? ArtifactByteLength,
        string? ArtifactStoreRelativePath,
        bool PipelineCompleted);

    private sealed record SourceRevisionRow(Guid Id, string CanonicalPath, string Classification, string Extension, int OriginKind,
        Guid SourceRootId, string StableSourceIdentity, DateTimeOffset DiscoveredAtUtc, string? ArchivePath = null);

    private sealed record DocumentPublicationRow(
        Guid OwnerSourceRevisionId,
        Guid PipelineRecordId,
        int InputOriginKind,
        Guid BranchId,
        DateTimeOffset BranchCreatedAtUtc);

    private sealed record LogicalOwnerStateRow(
        Guid SourceRootId,
        Guid OwnerSourceRevisionId,
        Guid BranchId,
        DateTimeOffset BranchCreatedAtUtc,
        int Priority,
        string Status,
        string? Reason,
        Guid? PublishedPipelineRecordId = null,
        DateTimeOffset? PublishedAtUtc = null);

    private sealed record LogicalChildJobRow(
        Guid SourceRootId,
        Guid OwnerSourceRevisionId,
        Guid BranchId,
        DateTimeOffset BranchCreatedAtUtc,
        int Priority,
        int JobState,
        string? Reason);

    private sealed record LogicalBranchExecutionRow(
        Guid SourceRootId,
        Guid OwnerSourceRevisionId,
        Guid BranchId,
        DateTimeOffset BranchCreatedAtUtc,
        int Priority,
        int State,
        long LeaseGeneration);

    private sealed record PublicationBranchRow(
        Guid OwnerSourceRevisionId,
        Guid BranchId,
        DateTimeOffset BranchCreatedAtUtc,
        int Priority);

    private sealed record SourceCapabilityRow(
        Guid Id,
        string ProcessorKind,
        string ProcessorVersion,
        string ProcessorFingerprint,
        string AcceptedClassificationsJson,
        string OutputContract);

    private sealed record TerminalProcessorBranchRow(Guid Id, Guid SourceRevisionId, long LeaseGeneration);

    private sealed record SourceProcessorAttemptRow(
        Guid BranchId,
        long LeaseGeneration,
        DateTimeOffset StartedAtUtc,
        DateTimeOffset? FinishedAtUtc,
        string? OutcomeCode);

    private sealed record SourceStateRow(
        Guid SourceRootId,
        Guid SourceRevisionId,
        int State,
        Guid? ResultingPipelineRecordId,
        int? ProcessorBranchState,
        Guid? PublishedPipelineRecordId,
        int? PublishedOriginKind,
        bool OverridesPublication,
        Guid? PublicationBranchId = null,
        string? TerminalOutcome = null,
        DateTimeOffset? PublishedAtUtc = null,
        string? Reason = null,
        bool TranscriptPublished = false);

    private enum SourceRevisionProjectionState
    {
        Unresolved,
        Indexed,
        Deferred,
        Blocked,
        Error,
        MetadataOnly,
        WithoutText
    }

    internal sealed record SourceStateSummary(int Indexed, int Deferred, int Blocked, int Error)
    {
        public int Known { get; init; }
        public int Pending { get; init; }
        public int Provisional { get; init; }
        public int MetadataOnly { get; init; }
        public int WithoutText { get; init; }
        public DateTimeOffset? LastDiscoveryAtUtc { get; init; }
        public DateTimeOffset? LastProgressAtUtc { get; init; }
        public IReadOnlyList<Guid> SelectedBranches { get; init; } = [];
        public IReadOnlyList<SourceLogicalFileState> Files { get; init; } = [];
        public static SourceStateSummary Empty { get; } = new(0, 0, 0, 0);
    }
}

internal sealed record SourceLogicalFileState(Guid SourceRootId, Guid SourceRevisionId, string FullPath,
    string? ArchivePath, string Category, string? Reason, Guid? SelectedBranchId, DateTimeOffset? PublishedAtUtc,
    string Classification = "")
{
    internal string? RevisionDetails { get; init; }
    internal IReadOnlyList<string> RecordedReasons { get; init; } = [];
    internal bool MetadataIndexed { get; init; }
}
