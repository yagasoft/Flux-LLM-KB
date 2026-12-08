using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluxKnowledge.Application.Contracts;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Gpu;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Configurations;
using FluxKnowledge.Integrations.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence;

public sealed partial class SqlSourceScanStore(
    IDbContextFactory<FluxKnowledgeDbContext> contextFactory,
    TimeProvider timeProvider, EmbeddingGpuRuntime? embeddingRuntime = null,
    ILogger<SqlSourceScanStore>? logger = null, SourceJournalOptions? sourceJournalOptions = null, SqlSourceWorkRecoveryProgress? recoveryProgress = null) : ISourceScanStore, ISourceScanControlStore
{
    private const string SourceArtifactStoreCapability = "source-artifact-store";
    private const string SourceProcessorVersion = "phase-3a-v1";
    private static readonly string WithdrawnDiscoveryEvidence = SqlRepositoryWorkRecovery.Withdraw();
    public ValueTask<SourceRevisionId> ConvergeRevisionAndArtifactAsync(
        SourceRootConfiguration sourceRoot,
        SourceDiscoveredFile file,
        SourceArtifactReceipt receipt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (!ReceiptMatchesFile(receipt, file))
        {
            throw new InvalidOperationException("The retained artifact receipt does not match the discovered source bytes.");
        }

        return new ValueTask<SourceRevisionId>(ConvergeRevisionAndArtifactCoreAsync(sourceRoot, file, receipt, cancellationToken));
    }

    public ValueTask<SourceRetentionConvergence> ConvergeBlockedRevisionAsync(
        SourceRootConfiguration sourceRoot,
        SourceDiscoveredFile file,
        string reason,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new ValueTask<SourceRetentionConvergence>(ExecuteConvergenceAsync(sourceRoot, file, null, reason, cancellationToken));
    }

    private async Task<SourceRevisionId> ConvergeRevisionAndArtifactCoreAsync(
        SourceRootConfiguration sourceRoot,
        SourceDiscoveredFile file,
        SourceArtifactReceipt receipt,
        CancellationToken cancellationToken) =>
        (await ExecuteConvergenceAsync(sourceRoot, file, receipt, null, cancellationToken).ConfigureAwait(false)).SourceRevisionId;

    private async Task<SourceRetentionConvergence> ExecuteConvergenceAsync(
        SourceRootConfiguration sourceRoot,
        SourceDiscoveredFile file,
        SourceArtifactReceipt? receipt,
        string? blockedReason,
        CancellationToken cancellationToken)
    {
        return await SourceConvergenceRetryPolicy.ExecuteAsync(async (_, attemptCancellationToken) =>
        {
            await using var strategyContext = await contextFactory.CreateDbContextAsync(attemptCancellationToken).ConfigureAwait(false);
            var strategy = strategyContext.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(() => ConvergeOnceAsync(sourceRoot, file, receipt, blockedReason, attemptCancellationToken)).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SourceRetentionConvergence> ConvergeOnceAsync(
        SourceRootConfiguration sourceRoot,
        SourceDiscoveredFile file,
        SourceArtifactReceipt? receipt,
        string? blockedReason,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);

        await SqlPublishedPassageSelection.AcquireFenceAsync(context, cancellationToken).ConfigureAwait(false);
        // Publication, root, owned scan (when present), stable identity, all hashes
        // at the exact path, then artifact. Keep this order with deletion and replay.
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT [Id] FROM [SourceRootConfigurations] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {sourceRoot.Id.Value};",
            cancellationToken).ConfigureAwait(false);
        string? admittedGitRepositoryIdentity = null;
        SourceRootConfigurationEntity? currentGitRoot = null;
        SourceRootConfigurationEntity? currentPhysicalRoot = null;
        var capture = receipt?.PublicationLease as ISourceCaptureLease;
        var authoritativePhysicalCapture = false;
        if (sourceRoot.DiscoveryMode == SourceDiscoveryMode.Filesystem && file.ScanOwnership is not null && file.SourcePath is not null)
        {
            currentPhysicalRoot = await context.SourceRootConfigurations.SingleAsync(value => value.Id == sourceRoot.Id.Value, cancellationToken).ConfigureAwait(false);
            await ValidateOwnedPhysicalScanAsync(context, currentPhysicalRoot, sourceRoot, file, cancellationToken).ConfigureAwait(false);
            if (capture is not null)
            {
                if (!ReferenceEquals(capture.Snapshot, file)) throw new InvalidDataException("The live capture belongs to a different source snapshot.");
                capture.ValidateCurrent();
                authoritativePhysicalCapture = !currentPhysicalRoot.FollowLinks && capture.HasSingleLink;
            }
        }
        if (sourceRoot.DiscoveryMode == SourceDiscoveryMode.GitTracked)
        {
            var currentRoot = await context.SourceRootConfigurations.SingleAsync(value => value.Id == sourceRoot.Id.Value, cancellationToken).ConfigureAwait(false);
            currentGitRoot = currentRoot;
            admittedGitRepositoryIdentity = ParseGitAdmissionIdentity(currentRoot.HealthEvidenceJson);
            if (currentRoot.State != (int)SourceRootState.Enabled || currentRoot.CrawlMode != (int)SourceDiscoveryMode.GitTracked ||
                currentRoot.ConfigurationRevision != sourceRoot.ConfigurationRevision || file.GitInventory is null ||
                file.GitInventory.RepositoryIdentity != admittedGitRepositoryIdentity || file.ScanOwnership is null ||
                !await OwnsRootScanAsync(context, sourceRoot.Id.Value, file.ScanOwnership, timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("Git source configuration or inventory admission is stale.");
        }
        var revisions = await context.SourceRevisions
            .FromSqlInterpolated($"SELECT * FROM [SourceRevisions] WITH (UPDLOCK, HOLDLOCK, INDEX([IX_SourceRevisions_SourceRootId_StableSourceIdentity_Revision])) WHERE [SourceRootId] = {sourceRoot.Id.Value} AND [StableSourceIdentity] = {file.StableSourceIdentity}")
            .OrderByDescending(value => value.Revision)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var pathOwners = await context.SourceRevisions
            .FromSqlInterpolated($"SELECT * FROM [SourceRevisions] WITH (UPDLOCK, HOLDLOCK, INDEX([IX_SourceRevisions_SourceRootId_CanonicalPathFingerprint_ContentSha256])) WHERE [SourceRootId] = {sourceRoot.Id.Value} AND [CanonicalPathFingerprint] = CONVERT(char(64), HASHBYTES('SHA2_256', {file.CanonicalPath}), 2)")
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var exactOwners = pathOwners.Where(value => value.ContentSha256 == file.ContentSha256 &&
            string.Equals(value.CanonicalPath, file.CanonicalPath, StringComparison.Ordinal)).ToList();
        SourceRevisionEntity? revision = null;
        var adoptedPhysicalOwner = false;
        if (exactOwners.Any(value => !string.Equals(value.StableSourceIdentity, file.StableSourceIdentity, StringComparison.Ordinal)))
        {
            // An atomic save can replace the physical file without changing its bytes.
            // Preserve the immutable logical owner; a live owned capture proves the
            // current physical binding, which is recorded separately below.
            adoptedPhysicalOwner = authoritativePhysicalCapture && exactOwners.Count == 1 &&
                exactOwners[0].OriginKind == 0 && exactOwners[0].ByteLength == file.ByteLength;
            var retainedGitOwner = sourceRoot.DiscoveryMode == SourceDiscoveryMode.GitTracked && exactOwners.Count == 1 &&
                IsRetainedGitOwner(exactOwners[0], file.ByteLength, admittedGitRepositoryIdentity);
            if (!adoptedPhysicalOwner && !retainedGitOwner)
                throw new InvalidOperationException("A canonical source path and content hash are already owned by another stable source identity.");
            revision = exactOwners[0];
        }

        revision ??= revisions.FirstOrDefault(value =>
            string.Equals(value.ContentSha256, file.ContentSha256, StringComparison.Ordinal) &&
            string.Equals(value.CanonicalPath, file.CanonicalPath, StringComparison.Ordinal));
        var eventType = "source.unchanged";
        var selectionChanged = false;
        var returnedAfterRemoval = authoritativePhysicalCapture && revision is not null &&
            (revision.SuppressedAtUtc is not null || revision.CurrentDiscoveryEvidenceJson == WithdrawnDiscoveryEvidence) &&
            revision.Classification == file.Classification.Classification.ToString();
        var returnAwaitingCleanup = returnedAfterRemoval && revision!.SuppressedAtUtc is not null &&
            await SqlSourceWorkRecovery.HasOutstandingSourceExecutionAsync(context, revision.Id, cancellationToken).ConfigureAwait(false);
        var selectionScopes = new List<IndexAffectedScope>();
        if (revision is null)
        {
            var latest = revisions.FirstOrDefault();
            revision = new SourceRevisionEntity
            {
                Id = Guid.NewGuid(), SourceRootId = sourceRoot.Id.Value, StableSourceIdentity = file.StableSourceIdentity,
                Revision = latest is null ? 1 : latest.Revision + 1, ContentSha256 = file.ContentSha256,
                CanonicalPath = file.CanonicalPath, ParentSourceRevisionId = latest?.Id,
                Classification = file.Classification.Classification.ToString(), Extension = Path.GetExtension(file.CanonicalPath),
                ByteLength = file.ByteLength, FileLastWriteAtUtc = file.LastWriteAtUtc, DiscoveredAtUtc = timeProvider.GetUtcNow(),
                DiscoveryEvidenceJson = JsonSerializer.Serialize(new { relativePath = file.RelativePath, stableIdentity = file.StableSourceIdentity, gitInventory = file.GitInventory })
            };
            context.SourceRevisions.Add(revision);
            eventType = revisions.Count == 0 ? "source.added" : "source.updated";
        }
        else if (revision.SuppressedAtUtc is not null && currentGitRoot is null && receipt is not null &&
            !returnAwaitingCleanup && (returnedAfterRemoval || currentPhysicalRoot is null && sourceRoot.PhysicalIdentityFingerprint is null))
        {
            selectionChanged = true;
            selectionScopes.Add(new(3, revision.SourceRootId));
            revision.SuppressedAtUtc = null;
            revision.RetentionEvidenceJson = null;
            eventType = "source.updated";
        }

        if (authoritativePhysicalCapture && revision.OriginKind != 0)
            throw new InvalidDataException("A physical capture cannot adopt a derived source identity.");

        var artifacts = await context.SourceArtifacts
            .FromSqlInterpolated($"SELECT * FROM [SourceArtifacts] WITH (UPDLOCK, HOLDLOCK, INDEX([IX_SourceArtifacts_SourceRevisionId])) WHERE [SourceRevisionId] = {revision.Id}")
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var artifact = artifacts.SingleOrDefault();
        if (receipt is not null)
        {
            if (artifact is not null &&
                (!string.Equals(artifact.ContentSha256, receipt.ContentSha256, StringComparison.Ordinal) ||
                 !string.Equals(artifact.StoreRelativePath, receipt.StoreRelativePath, StringComparison.Ordinal) ||
                 artifact.ByteLength != receipt.ByteLength))
            {
                throw new InvalidOperationException("A source revision already references different immutable artifact bytes.");
            }

            if (artifact is null)
            {
                context.SourceArtifacts.Add(new SourceArtifactEntity
                {
                    Id = receipt.SourceArtifactId.Value,
                    SourceRevisionId = revision.Id,
                    ContentSha256 = receipt.ContentSha256,
                    StoreRelativePath = receipt.StoreRelativePath,
                    ByteLength = receipt.ByteLength,
                    ChecksumVerifiedAtUtc = timeProvider.GetUtcNow(),
                    ReferenceCount = 1
                });
            }

            MarkRetentionRecovered(revision, timeProvider.GetUtcNow());
            await CancelSupersededArtifactRetentionActivitiesAsync(context, revision.Id, file.ContentSha256, cancellationToken).ConfigureAwait(false);
        }
        else if (artifact is null && MarkRetentionBlocked(revision, blockedReason ?? "artifact-retention-failed"))
        {
            OperatorEventAppender.Add(context, new OperatorEventDraft(
                "source.retention_blocked", "source", "warning", "source-reconciliation", timeProvider.GetUtcNow(),
                SourceRootId: sourceRoot.Id.Value, SourceRevisionId: revision.Id, CorrelationId: $"source:{revision.Id:N}",
                Details: new { reasonCode = "artifact-retention-failed" }));
        }

        if (currentGitRoot is not null && receipt is not null)
            revision.CurrentDiscoveryEvidenceJson = SqlRepositoryWorkRecovery.Observe(currentGitRoot, revision,
                artifact?.Id ?? receipt.SourceArtifactId.Value, file, timeProvider.GetUtcNow());

        if (authoritativePhysicalCapture)
        {
            var superseded = revisions.Concat(pathOwners).DistinctBy(value => value.Id)
                .Where(value => value.Id != revision.Id && value.OriginKind == 0 && value.SuppressedAtUtc is null &&
                    (value.StableSourceIdentity == file.StableSourceIdentity ||
                     string.Equals(value.CanonicalPath, file.CanonicalPath, StringComparison.Ordinal))).ToArray();
            // Only an actual supersession needs this wider ambiguity check. Ordinary
            // new/unchanged files keep indexed identity/path lookups, avoiding a root
            // path scan for every file in a large workspace.
            if ((superseded.Length > 0 || adoptedPhysicalOwner) && await context.SourceRevisions.AnyAsync(value =>
                    value.SourceRootId == sourceRoot.Id.Value && value.OriginKind == 0 && value.SuppressedAtUtc == null &&
                    value.StableSourceIdentity != file.StableSourceIdentity &&
                    EF.Functions.Collate(value.CanonicalPath, "Latin1_General_100_CI_AS") == file.CanonicalPath &&
                    EF.Functions.Collate(value.CanonicalPath, SchemaConfiguration.SchedulerFenceCollation) != file.CanonicalPath,
                    cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("Conflicting physical path casing requires reconciliation before supersession.");
            var observedAt = timeProvider.GetUtcNow();
            foreach (var previous in superseded)
            {
                previous.SuppressedAtUtc = observedAt;
                previous.RetainUntilUtc = observedAt.AddDays(30);
                previous.CurrentDiscoveryEvidenceJson = SqlRepositoryWorkRecovery.Withdraw();
                previous.RetentionEvidenceJson = JsonSerializer.Serialize(new
                { reason = "superseded-by-verified-physical-capture", successorSourceRevisionId = revision.Id });
                selectionChanged = true;
                selectionScopes.Add(new(3, previous.SourceRootId));
                OperatorEventAppender.Add(context, OperatorEventDraft.SourceRemoved(sourceRoot.Id.Value, previous.Id,
                    $"source:{previous.Id:N}", new { revision = previous.Revision, reason = "superseded-by-verified-physical-capture" }));
            }
            // Broad metadata uncertainty that existed before a verified return
            // is not evidence against that particular file. Preserve its
            // generation on later captures and never cover a newer signal.
            var pendingGeneration = SqlSourceWorkRecovery.ReadPendingCaptureGeneration(revision.CurrentDiscoveryEvidenceJson);
            if (returnedAfterRemoval)
                pendingGeneration = await context.SourcePendingChanges.Where(row => row.SourceRootId == sourceRoot.Id.Value &&
                        row.RelativePath == "." && row.ReasonFlags == SourcePendingReasons.NamespaceMetadata)
                    .Select(row => (long?)row.Generation).MaxAsync(cancellationToken).ConfigureAwait(false) ?? 0;
            revision.CurrentDiscoveryEvidenceJson = JsonSerializer.Serialize(new
            {
                kind = "verified-physical-capture", sourceRevisionId = revision.Id,
                configurationRevision = currentPhysicalRoot!.ConfigurationRevision,
                scanRequestId = file.ScanOwnership!.RequestId.Value, leaseGeneration = file.ScanOwnership.Lease.Generation,
                rootIdentityFingerprint = file.SourcePath!.RootIdentityFingerprint, file.StableSourceIdentity,
                file.ContentSha256, file.ByteLength, file.LastWriteAtUtc, observedAt, pendingGeneration, returnAwaitingCleanup
            });
        }

        if (eventType != "source.unchanged")
        {
            var correlationId = $"source:{revision.Id:N}";
            OperatorEventAppender.Add(context, eventType == "source.added"
                ? OperatorEventDraft.SourceAdded(sourceRoot.Id.Value, null, revision.Id, correlationId, new { revision = revision.Revision, classification = revision.Classification })
                : OperatorEventDraft.SourceUpdated(sourceRoot.Id.Value, null, revision.Id, correlationId, new { revision = revision.Revision, classification = revision.Classification }));
        }
        if (selectionChanged)
            await SqlPublishedPassageSelection.AdvanceVersionAsync(context, timeProvider.GetUtcNow(), cancellationToken, selectionScopes).ConfigureAwait(false);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        if (currentPhysicalRoot is not null)
        {
            await ValidateOwnedPhysicalScanAsync(context, currentPhysicalRoot, sourceRoot, file, cancellationToken).ConfigureAwait(false);
            if (authoritativePhysicalCapture)
            {
                capture!.ValidateCurrent();
                if (!capture.HasSingleLink) throw new SourceSnapshotChangedException("The physical capture gained another file link before commit.");
            }
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (returnedAfterRemoval) recoveryProgress?.NotifyRediscovery(sourceRoot.Id.Value);
        return new SourceRetentionConvergence(new SourceRevisionId(revision.Id), receipt is null && artifact is null);
    }

    private static bool ReceiptMatchesFile(SourceArtifactReceipt receipt, SourceDiscoveredFile file) =>
        receipt.ByteLength == file.ByteLength &&
        string.Equals(receipt.ContentSha256, file.ContentSha256, StringComparison.Ordinal);

    private async Task ValidateOwnedPhysicalScanAsync(FluxKnowledgeDbContext context, SourceRootConfigurationEntity current,
        SourceRootConfiguration expected, SourceDiscoveredFile file, CancellationToken token)
    {
        var binding = file.SourcePath!;
        var admittedIdentity = ParseAdmissionIdentityFingerprint(current.HealthEvidenceJson);
        var prefix = Path.TrimEndingDirectorySeparator(current.CanonicalPath) + Path.DirectorySeparatorChar;
        var relative = Path.GetRelativePath(current.CanonicalPath, file.CanonicalPath);
        if (current.State != (int)SourceRootState.Enabled || current.CrawlMode != (int)SourceDiscoveryMode.Filesystem || current.FollowLinks != expected.FollowLinks ||
            current.ConfigurationRevision != expected.ConfigurationRevision || admittedIdentity is null ||
            expected.PhysicalIdentityFingerprint != admittedIdentity || binding.RootIdentityFingerprint != admittedIdentity ||
            !string.Equals(current.CanonicalPath, expected.CanonicalPath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(binding.RootPath, current.CanonicalPath, StringComparison.OrdinalIgnoreCase) ||
            !file.CanonicalPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(relative, file.RelativePath, StringComparison.Ordinal) ||
            (!current.Recursive && relative.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0) ||
            !LocalSourceEnumerator.MatchesPolicy(relative, DeserializeRules(current.IncludePatternsJson), DeserializeRules(current.ExcludePatternsJson)) ||
            !await OwnsRootScanAsync(context, current.Id, file.ScanOwnership!, timeProvider.GetUtcNow(), token).ConfigureAwait(false))
            throw new InvalidDataException("Filesystem source configuration, scope or scan ownership is stale.");
    }

    private static bool IsRetainedGitOwner(SourceRevisionEntity revision, long byteLength, string? repositoryIdentity)
    {
        if (revision.OriginKind != 0 || revision.ByteLength != byteLength || repositoryIdentity is null) return false;
        try
        {
            using var evidence = JsonDocument.Parse(revision.DiscoveryEvidenceJson ?? "{}");
            if (!evidence.RootElement.TryGetProperty("gitInventory", out var inventory)) return false;
            var retained = inventory.Deserialize<GitInventoryEvidence>();
            return retained is not null && retained.RepositoryIdentity == repositoryIdentity &&
                retained.Generation is not null && IsValidFingerprint(retained.Generation);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException) { return false; }
    }

    private static bool MarkRetentionBlocked(SourceRevisionEntity revision, string reason)
    {
        var evidence = ParseRetentionEvidence(revision.RetentionEvidenceJson);
        if (string.Equals(evidence["artifactRetention"]?.GetValue<string>(), "failed", StringComparison.Ordinal))
        {
            return false;
        }

        evidence["artifactRetention"] = "failed";
        evidence["reasonCode"] = reason[..Math.Min(reason.Length, 128)];
        revision.RetentionEvidenceJson = evidence.ToJsonString();
        return true;
    }

    private static void MarkRetentionRecovered(SourceRevisionEntity revision, DateTimeOffset recoveredAtUtc)
    {
        if (string.IsNullOrWhiteSpace(revision.RetentionEvidenceJson))
        {
            return;
        }

        var evidence = ParseRetentionEvidence(revision.RetentionEvidenceJson);
        if (!string.Equals(evidence["artifactRetention"]?.GetValue<string>(), "failed", StringComparison.Ordinal))
        {
            return;
        }

        var history = evidence["artifactRetentionHistory"] as JsonArray ?? [];
        if (history.Count == 0)
        {
            history.Add(new JsonObject
            {
                ["status"] = "failed",
                ["reasonCode"] = evidence["reasonCode"]?.DeepClone()
            });
        }
        evidence["artifactRetentionHistory"] = history;
        evidence["artifactRetention"] = "recovered";
        evidence["recoveredAtUtc"] = recoveredAtUtc;
        revision.RetentionEvidenceJson = evidence.ToJsonString();
    }

    private async Task CancelSupersededArtifactRetentionActivitiesAsync(
        FluxKnowledgeDbContext context,
        Guid sourceRevisionId,
        string contentSha256,
        CancellationToken cancellationToken)
    {
        var activities = await context.SourceActivities
            .Where(activity => activity.SourceRevisionId == sourceRevisionId &&
                activity.ActivityKind == (int)SourceActivityKind.DocumentParsing &&
                activity.ProcessorVersion == SourceProcessorVersion &&
                activity.InputFingerprint == contentSha256 &&
                activity.RequiredCapability == SourceArtifactStoreCapability &&
                activity.State == (int)SourceActivityState.DeferredPolicy)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        foreach (var activity in activities)
        {
            activity.State = (int)SourceActivityState.CancelledSuperseded;
            activity.UpdatedAtUtc = now;
        }
    }

    private static JsonObject ParseRetentionEvidence(string? evidenceJson)
    {
        try
        {
            return JsonNode.Parse(evidenceJson ?? "{}") as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    public async ValueTask SuppressUnseenAsync(
        SourceRootId sourceRootId,
        IReadOnlySet<SourceRevisionId> convergedRevisionIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sourceRootId);
        ArgumentNullException.ThrowIfNull(convergedRevisionIds);
        await using var executionContext = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = executionContext.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(() => SuppressUnseenOnceAsync(sourceRootId, convergedRevisionIds, cancellationToken)).ConfigureAwait(false);
    }

    public async ValueTask<bool> SuppressUnseenAuthoritativelyAsync(
        SourceRootConfiguration root, SourceScanRequest request, GitInventoryEvidence inventory,
        IReadOnlySet<SourceRevisionId> convergedRevisionIds, CancellationToken cancellationToken)
    {
        if (request.Lease is null || request.SourceRootId != root.Id || root.DiscoveryMode != SourceDiscoveryMode.GitTracked ||
            inventory.RepositoryIdentity != root.RepositoryIdentityFingerprint || !IsValidFingerprint(inventory.Generation)) return false;
        await using var executionContext = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = executionContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(() => SuppressUnseenOnceAsync(root.Id, convergedRevisionIds, cancellationToken,
            root, request, inventory)).ConfigureAwait(false);
    }

    private async Task<bool> SuppressUnseenOnceAsync(
        SourceRootId sourceRootId,
        IReadOnlySet<SourceRevisionId> convergedRevisionIds,
        CancellationToken cancellationToken, SourceRootConfiguration? expectedRoot = null,
        SourceScanRequest? request = null, GitInventoryEvidence? inventory = null)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await context.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);
        await SqlPublishedPassageSelection.AcquireFenceAsync(context, cancellationToken).ConfigureAwait(false);
        // This follows the reconciliation publication-fence/root lock order so a suppression pass cannot
        // observe a partially converged rename or historic-path restoration.
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT [Id] FROM [SourceRootConfigurations] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {sourceRootId.Value};",
            cancellationToken).ConfigureAwait(false);
        var root = await context.SourceRootConfigurations.SingleAsync(value => value.Id == sourceRootId.Value, cancellationToken).ConfigureAwait(false);
        if (root.CrawlMode != (int)SourceDiscoveryMode.Filesystem)
        {
            if (root.CrawlMode != (int)SourceDiscoveryMode.GitTracked || expectedRoot is null || request?.Lease is not { } lease || inventory is null ||
                root.State != (int)SourceRootState.Enabled || root.ConfigurationRevision != expectedRoot.ConfigurationRevision ||
                inventory.RepositoryIdentity != ParseGitAdmissionIdentity(root.HealthEvidenceJson)) return false;
            if (!await OwnsRootScanAsync(context, root.Id, new(request.Id, lease), timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false)) return false;
        }
        var active = await context.SourceRevisions
            .FromSqlInterpolated($"SELECT * FROM [SourceRevisions] WITH (UPDLOCK, HOLDLOCK) WHERE [SourceRootId] = {sourceRootId.Value} AND [OriginKind] = 0")
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        var suppressionChanged = false;
        var suppressionScopes = new List<IndexAffectedScope>();
        foreach (var revision in active)
        {
            if (convergedRevisionIds.Contains(new SourceRevisionId(revision.Id)))
            {
                if (inventory is not null && request is not null)
                {
                    var proof = SqlRepositoryWorkRecovery.ReadObservation(revision.CurrentDiscoveryEvidenceJson);
                    var artifact = await context.SourceArtifacts.SingleOrDefaultAsync(value => value.SourceRevisionId == revision.Id, cancellationToken);
                    if (proof is { Version: 1, Authoritative: false } && proof.SourceId == revision.Id &&
                        proof.ScanRequestId == request.Id.Value && proof.LeaseGeneration == request.Lease!.Generation &&
                        proof.ConfigurationRevision == root.ConfigurationRevision && proof.Policy == SqlRepositoryWorkRecovery.Policy(root) &&
                        proof.Repository == inventory.RepositoryIdentity && proof.Inventory == inventory.Generation &&
                        artifact is not null && artifact.Id == proof.ArtifactId && artifact.ContentSha256 == proof.Hash &&
                        artifact.ByteLength == proof.Bytes && proof.Hash == revision.ContentSha256 && proof.Bytes == revision.ByteLength &&
                        artifact.ChecksumVerifiedAtUtc != default && artifact.ReferenceCount > 0 &&
                        (revision.Classification != "AcceptedUtf8Text" || proof.EligibleText) &&
                        !(revision.SuppressedAtUtc != null && revision.RetainUntilUtc <= now) &&
                        await context.SourceScanRequests.AnyAsync(value => value.Id == request.Id.Value && value.ErrorFileCount == 0, cancellationToken))
                    {
                        revision.CurrentDiscoveryEvidenceJson = SqlRepositoryWorkRecovery.Authorize(proof, SqlRepositoryWorkRecovery.RequiresRecovery(revision));
                        if (revision.SuppressedAtUtc is not null)
                        {
                            revision.SuppressedAtUtc = null;
                            revision.RetentionEvidenceJson = null;
                            suppressionChanged = true;
                            suppressionScopes.Add(new(3, revision.SourceRootId));
                            OperatorEventAppender.Add(context, OperatorEventDraft.SourceUpdated(root.Id, null, revision.Id,
                                $"source:{revision.Id:N}", new { revision = revision.Revision, reason = "authoritative-rediscovery" }));
                        }
                    }
                }
                continue;
            }

            revision.CurrentDiscoveryEvidenceJson = SqlRepositoryWorkRecovery.Withdraw();
            if (revision.SuppressedAtUtc is not null) continue;

            revision.SuppressedAtUtc = now;
            suppressionChanged = true;
            suppressionScopes.Add(new(3, revision.SourceRootId));
            revision.RetainUntilUtc = now.AddDays(30);
            revision.RetentionEvidenceJson = "{\"reason\":\"unseen-during-authoritative-scan\"}";
            OperatorEventAppender.Add(context, OperatorEventDraft.SourceRemoved(
                sourceRootId.Value,
                revision.Id,
                $"source:{revision.Id:N}",
                new { revision = revision.Revision, reason = "unseen-during-authoritative-scan" }));
        }

        if (suppressionChanged)
            await SqlPublishedPassageSelection.AdvanceVersionAsync(context, now, cancellationToken, suppressionScopes).ConfigureAwait(false);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        if (inventory is not null)
            await SqlRepositoryWorkRecovery.ReconcileAsync(context, root.Id, now, embeddingRuntime, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async ValueTask RecordEnumerationEvidenceAsync(
        SourceScanRequestId sourceScanRequestId,
        IReadOnlyList<SourceEnumerationEvidence> evidence,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var request = await context.SourceScanRequests.Include(value => value.SourceRoot).SingleAsync(value => value.Id == sourceScanRequestId.Value, cancellationToken).ConfigureAwait(false);
        request.ErrorFileCount = evidence.Count;
        request.AuditEvidenceJson = MergeEvidence(request.AuditEvidenceJson, evidence);
        request.SourceRoot.HealthEvidenceJson = MergeEvidence(request.SourceRoot.HealthEvidenceJson, evidence);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<ClaimedSourceScan?> ClaimNextReleasedAsync(
        string leaseOwner,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        var allowVerification = sourceJournalOptions?.Enabled == true && SourcePolicyDefaults.ChecksumVerificationEnabled;
        await using var executionContext = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = executionContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        await LockControlRangesAsync(context, cancellationToken).ConfigureAwait(false);
        await CreateDueRecurringRequestsAsync(context, nowUtc, cancellationToken).ConfigureAwait(false);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var eligibleJobs = context.SourceScanJobs
            .Include(value => value.SourceScanRequest).ThenInclude(value => value.SourceRoot)
            .Where(value => (value.State == (int)SourceScanJobState.Pending ||
                    (value.State == (int)SourceScanJobState.Running && value.LeaseExpiresAtUtc <= nowUtc)) &&
                value.DueAtUtc <= nowUtc &&
                value.SourceScanRequest.IsReleased &&
                (value.SourceScanRequest.RequestKind != SqlSourceVerificationStore.RequestKind || allowVerification) &&
                value.SourceScanRequest.SourceRoot.State == (int)SourceRootState.Enabled &&
                value.SourceScanRequest.SourceRoot.ReconciliationCadenceSeconds == SourcePolicyDefaults.MetadataReconciliationSeconds &&
                !context.SourceScanJobs.Any(other => other.Id != value.Id &&
                        other.SourceScanRequest.SourceRootId == value.SourceScanRequest.SourceRootId &&
                        other.State == (int)SourceScanJobState.Running && other.LeaseExpiresAtUtc > nowUtc) &&
                (value.LeaseExpiresAtUtc == null || value.LeaseExpiresAtUtc <= nowUtc))
            .OrderBy(value => value.SourceScanRequest.RequestKind == SqlSourceVerificationStore.RequestKind)
            .ThenBy(value => value.DueAtUtc).ThenBy(value => value.Id);
        SourceScanJobEntity? candidate;
        while ((candidate = await eligibleJobs.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false)) is not null &&
               candidate.SourceScanRequest.RequestKind == SqlSourceIncrementalState.EarlyReconciliationRequestKind)
        {
            var earlyRoot = candidate.SourceScanRequest.SourceRoot;
            var earlyState = await context.SourceRootScanStates.SingleOrDefaultAsync(x => x.SourceRootId == earlyRoot.Id, cancellationToken).ConfigureAwait(false);
            var current = sourceJournalOptions is { Enabled: true } && earlyState is not null &&
                earlyState.EarlyReconciliationRequestId == candidate.SourceScanRequestId &&
                SqlSourceIncrementalState.MatchesEarlyReconciliationConfiguration(earlyRoot, earlyState.PolicyFingerprint) &&
                sourceJournalOptions.ApprovedVolumes.Contains(earlyState.VolumeIdentity, StringComparer.OrdinalIgnoreCase);
            if (current && candidate.AttemptCount < SqlSourceIncrementalState.EarlyReconciliationMaximumAttempts) break;
            candidate.State = (int)SourceScanJobState.Failed;
            candidate.SourceScanRequest.State = (int)SourceScanRequestState.Failed;
            candidate.Reason = current ? "SourceEarlyReconciliationLeaseAttemptsExhausted" : "SourceEarlyReconciliationSuperseded";
            candidate.LeaseOwner = null;
            candidate.LeaseExpiresAtUtc = null;
            candidate.UpdatedAtUtc = nowUtc;
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await CreateDueRecurringRequestsAsync(context, nowUtc, cancellationToken).ConfigureAwait(false);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        if (candidate is null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        var physicalIdentityFingerprint = ParseAdmissionIdentityFingerprint(candidate.SourceScanRequest.SourceRoot.HealthEvidenceJson);
        candidate.State = (int)SourceScanJobState.Running;
        candidate.SourceScanRequest.State = (int)SourceScanRequestState.Running;
        candidate.LeaseOwner = leaseOwner;
        candidate.LeaseExpiresAtUtc = nowUtc.Add(leaseDuration);
        candidate.LeaseGeneration++;
        candidate.AttemptCount++;
        candidate.UpdatedAtUtc = nowUtc;
        if (candidate.SourceScanRequest.RequestKind != SqlSourceVerificationStore.RequestKind)
            candidate.SourceScanRequest.SourceRoot.LastScanStartedAtUtc = nowUtc;
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        var root = candidate.SourceScanRequest.SourceRoot;
        return new ClaimedSourceScan(
            candidate.Id,
            leaseOwner,
            candidate.LeaseGeneration,
            SourceRootConfiguration.Restore(
                new SourceRootId(root.Id), root.CanonicalPath, root.DisplayName, root.Recursive, root.FollowLinks, root.MaximumFileBytes,
                DeserializeRules(root.IncludePatternsJson), DeserializeRules(root.ExcludePatternsJson),
                DeserializeRules(root.AllowedClassificationsJson), TimeSpan.FromSeconds(root.ReconciliationCadenceSeconds),
                (SourceRootState)root.State, root.ConfigurationRevision,
                physicalIdentityFingerprint: physicalIdentityFingerprint,
                requiresPhysicalIdentityValidation: true, discoveryMode: (SourceDiscoveryMode)root.CrawlMode, repositoryIdentityFingerprint: ParseGitAdmissionIdentity(root.HealthEvidenceJson)),
            SourceScanRequest.Restore(
                new SourceScanRequestId(candidate.SourceScanRequest.Id), new SourceRootId(root.Id),
                candidate.SourceScanRequest.RequestedBy, candidate.SourceScanRequest.RequestedAtUtc,
                (SourceScanRequestState)candidate.SourceScanRequest.State, candidate.SourceScanRequest.ReleasedAtUtc ?? nowUtc,
                new SourceScanLease(candidate.Id, leaseOwner, candidate.LeaseGeneration),
                candidate.SourceScanRequest.RequestKind == SqlSourceVerificationStore.RequestKind, candidate.SourceScanRequest.VerificationRunId));
        }).ConfigureAwait(false);
    }

    public async ValueTask<bool> RenewLeaseAsync(ClaimedSourceScan claim, TimeSpan leaseDuration, CancellationToken cancellationToken)
    {
        if (leaseDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(leaseDuration));
        await using var executionContext = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await executionContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
            var root = await context.SourceRootConfigurations.FromSqlInterpolated(
                $"SELECT * FROM [SourceRootConfigurations] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {claim.SourceRoot.Id.Value}")
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            var now = timeProvider.GetUtcNow();
            if (root is null || root.State != (int)SourceRootState.Enabled || root.CrawlMode != (int)claim.SourceRoot.DiscoveryMode ||
                root.CrawlMode is not ((int)SourceDiscoveryMode.Filesystem) and not ((int)SourceDiscoveryMode.GitTracked) ||
                root.ConfigurationRevision != claim.SourceRoot.ConfigurationRevision ||
                !await OwnsRootScanAsync(context, root.Id, new(claim.ScanRequest.Id,
                    new(claim.ControlJobId, claim.LeaseOwner, claim.LeaseGeneration)), now, cancellationToken).ConfigureAwait(false)) return false;
            var job = await context.SourceScanJobs.SingleAsync(value => value.Id == claim.ControlJobId, cancellationToken).ConfigureAwait(false);
            job.LeaseExpiresAtUtc = now.Add(leaseDuration); job.UpdatedAtUtc = now;
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
    }

    public async ValueTask CompleteAsync(
        ClaimedSourceScan claim,
        SourceScanResult result,
        string? failureReason,
        CancellationToken cancellationToken)
    {
        await using var executionContext = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = executionContext.Database.CreateExecutionStrategy();
        var cleanup = await strategy.ExecuteAsync(async () =>
        {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        var root = await context.SourceRootConfigurations.FromSqlInterpolated(
            $"SELECT * FROM [SourceRootConfigurations] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {claim.SourceRoot.Id.Value}")
            .SingleAsync(cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        var request = await context.SourceScanRequests.SingleAsync(value => value.Id == claim.ScanRequest.Id.Value, cancellationToken).ConfigureAwait(false);
        var verification = request.RequestKind == SqlSourceVerificationStore.RequestKind;
        if (verification && (result.IsCompleteInventory || result.CompletesReconciliation || !claim.ScanRequest.IsVerification ||
            request.VerificationRunId is null || request.VerificationRunId != claim.ScanRequest.VerificationRunId ||
            root.State != (int)SourceRootState.Enabled || root.ConfigurationRevision != claim.SourceRoot.ConfigurationRevision ||
            root.CrawlMode != (int)claim.SourceRoot.DiscoveryMode ||
            !await OwnsRootScanAsync(context, root.Id, new(claim.ScanRequest.Id,
                new(claim.ControlJobId, claim.LeaseOwner, claim.LeaseGeneration)), now, cancellationToken).ConfigureAwait(false)))
            throw new InvalidOperationException("SourceVerificationCompletionAuthorityInvalid");
        if (claim.SourceRoot.DiscoveryMode == SourceDiscoveryMode.GitTracked &&
            (root.State != (int)SourceRootState.Enabled || root.CrawlMode != (int)SourceDiscoveryMode.GitTracked ||
             root.ConfigurationRevision != claim.SourceRoot.ConfigurationRevision ||
             !await OwnsRootScanAsync(context, root.Id, new(claim.ScanRequest.Id,
                 new(claim.ControlJobId, claim.LeaseOwner, claim.LeaseGeneration)), now, cancellationToken).ConfigureAwait(false)))
        {
            throw new InvalidOperationException("The Git source scan completion no longer owns current root authority.");
        }
        var job = await context.SourceScanJobs.SingleAsync(value => value.Id == claim.ControlJobId, cancellationToken).ConfigureAwait(false);
        if (job.State != (int)SourceScanJobState.Running || job.LeaseGeneration != claim.LeaseGeneration ||
            job.SourceScanRequestId != claim.ScanRequest.Id.Value || !string.Equals(job.LeaseOwner, claim.LeaseOwner, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The source scan control lease is no longer owned by this worker.");
        }
        // Filesystem completion keeps its existing acceptance rules. Deleting old
        // diagnostics needs the stronger, fresh authority used for source mutations.
        var cleanupUntil = !verification && result.IsCompleteInventory && failureReason is null && root.State == (int)SourceRootState.Enabled &&
            root.ConfigurationRevision == claim.SourceRoot.ConfigurationRevision && root.CrawlMode == (int)claim.SourceRoot.DiscoveryMode &&
            await OwnsRootScanAsync(context, root.Id, new(claim.ScanRequest.Id,
                new(claim.ControlJobId, claim.LeaseOwner, claim.LeaseGeneration)), now, cancellationToken).ConfigureAwait(false)
            ? job.LeaseExpiresAtUtc : null;
        var exhausted = failureReason is not null && request.RequestKind == SqlSourceIncrementalState.EarlyReconciliationRequestKind &&
            job.AttemptCount >= SqlSourceIncrementalState.EarlyReconciliationMaximumAttempts;
        job.State = failureReason is null ? (int)SourceScanJobState.Completed :
            exhausted ? (int)SourceScanJobState.Failed : (int)SourceScanJobState.Pending;
        job.Reason = failureReason;
        job.LeaseOwner = null;
        job.LeaseExpiresAtUtc = null;
        job.UpdatedAtUtc = now;
        request.State = failureReason is null ? (int)SourceScanRequestState.Completed :
            exhausted ? (int)SourceScanRequestState.Failed : (int)SourceScanRequestState.Released;
        if (!verification)
        {
            request.DiscoveredFileCount = result.DiscoveredCount;
            request.IndexedFileCount = result.IndexedCount;
            request.DeferredFileCount = result.DeferredCount;
            request.BlockedFileCount = result.BlockedCount;
            if (failureReason is null && (result.IsCompleteInventory || result.CompletesReconciliation))
                root.LastScanCompletedAtUtc = now;
            if (result.IsCompleteInventory)
                root.LastScanEvidenceJson = JsonSerializer.Serialize(new { result.DiscoveredCount, result.IndexedCount, result.DeferredCount, result.BlockedCount, failureReason });
            root.UpdatedAtUtc = now;
        }
        if (failureReason is not null && !exhausted)
        {
            job.DueAtUtc = now.AddMinutes(1);
        }
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return cleanupUntil is { } expires ? new IssueCleanupAuthority(now, expires) : null;
        }).ConfigureAwait(false);
        if (cleanup is not null)
        {
            // Include context creation, strategy entry and disposal in the optional
            // cleanup boundary. None may turn a committed completion into a retry.
            try { await TryCompactResolvedIssuesAsync(claim, cleanup, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger?.LogDebug("Resolved issue cleanup reached its deadline after source scan {ScanRequestId} completed.", claim.ScanRequest.Id.Value);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger?.LogWarning(exception, "Resolved issue cleanup did not confirm completion for source scan {ScanRequestId}; the completed scan is preserved.", claim.ScanRequest.Id.Value);
            }
        }
    }

    private async Task CreateDueRecurringRequestsAsync(
        FluxKnowledgeDbContext context,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var allowedVolumes = sourceJournalOptions is { Enabled: true } ? sourceJournalOptions.ApprovedVolumes : [];
        var followUpCutoff = nowUtc.AddMinutes(-SqlSourceIncrementalState.ReconciliationCooldownMinutes);
        var due = await (from root in context.SourceRootConfigurations
            join state in context.SourceRootScanStates on root.Id equals state.SourceRootId into states
            from state in states.DefaultIfEmpty()
            where root.State == (int)SourceRootState.Enabled
            let weeklyAnchor = state.WeeklyReconciliationAnchorAtUtc ?? state.LastReconciliationAtUtc ?? root.LastScanCompletedAtUtc
            let weekly = weeklyAnchor == null || weeklyAnchor.Value.AddSeconds(root.ReconciliationCadenceSeconds) <= nowUtc
            let ancestor = root.ReconciliationCadenceSeconds == SourcePolicyDefaults.MetadataReconciliationSeconds &&
                state.AncestorReconciliationDueAtUtc <= nowUtc
            let early = root.ReconciliationCadenceSeconds == SourcePolicyDefaults.MetadataReconciliationSeconds &&
                state.EarlyReconciliationRequestId == null && state.EarlyReconciliationDueAtUtc <= nowUtc &&
                !state.RecoveryRequired && (state.Mode == "Journal" || state.Mode == "JournalPartial") &&
                allowedVolumes.Contains(state.VolumeIdentity)
            let followUp = root.ReconciliationCadenceSeconds == SourcePolicyDefaults.MetadataReconciliationSeconds &&
                state.EarlyReconciliationRequestId != null && state.WeeklyReconciliationAnchorAtUtc != null &&
                state.Mode == "JournalPartial" && !state.NamespaceComplete && !state.RecoveryRequired &&
                state.UnresolvedThroughUsn <= state.CoveredUsn && state.LastNamespaceCoverageAtUtc == state.LastReconciliationAtUtc &&
                state.LastNamespaceCoverageAtUtc <= followUpCutoff && state.LastNamespaceCoverageGeneration == state.NamespaceGeneration &&
                allowedVolumes.Contains(state.VolumeIdentity)
            where weekly || ancestor || early || followUp
            select new { Root = root, state.PolicyFingerprint, Weekly = weekly, Ancestor = ancestor, Early = early, FollowUp = followUp })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var item in due)
        {
            var root = item.Root;
            var early = !item.Weekly && !item.Ancestor;
            var currentEarly = item.Early && SqlSourceIncrementalState.MatchesEarlyReconciliationConfiguration(root, item.PolicyFingerprint);
            if (early && !currentEarly && !item.FollowUp) continue;
            var hasActive = await context.SourceScanRequests.AnyAsync(request => request.SourceRootId == root.Id && request.RequestKind != SqlSourceVerificationStore.RequestKind &&
                (request.State == (int)SourceScanRequestState.Held ||
                    request.State == (int)SourceScanRequestState.Released ||
                    request.State == (int)SourceScanRequestState.Running),
                cancellationToken).ConfigureAwait(false);
            if (hasActive)
            {
                continue;
            }

            var state = currentEarly || early
                ? await context.SourceRootScanStates.SingleAsync(x => x.SourceRootId == root.Id, cancellationToken).ConfigureAwait(false)
                : null;
            var followUp = early && !currentEarly &&
                await SqlSourceIncrementalState.ReadEarlyFollowUpDueAsync(context, root, state!, cancellationToken).ConfigureAwait(false) <= nowUtc;
            if (early && !followUp && (!currentEarly ||
                !await SqlSourceIncrementalState.HasEarlyRequestBudgetAsync(context, root, state!, cancellationToken).ConfigureAwait(false)))
                continue;

            var requestId = Guid.NewGuid();
            // A concurrent weekly or ancestor sweep covers the same scope and
            // consumes the opportunity even if the gap survives its completion.
            if (currentEarly || followUp) state!.EarlyReconciliationRequestId = requestId;
            context.SourceScanRequests.Add(new SourceScanRequestEntity
            {
                Id = requestId,
                SourceRootId = root.Id,
                RequestKind = early ? SqlSourceIncrementalState.EarlyReconciliationRequestKind : 1,
                RequestedBy = early ? "early-reconciliation" : "reconciliation",
                RequestedAtUtc = nowUtc,
                IsReleased = true,
                ReleasedAtUtc = nowUtc,
                State = (int)SourceScanRequestState.Released
            });
            context.SourceScanJobs.Add(new SourceScanJobEntity
            {
                Id = Guid.NewGuid(),
                SourceScanRequestId = requestId,
                State = (int)SourceScanJobState.Pending,
                DueAtUtc = nowUtc,
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            });
            context.SourceScanOutbox.Add(new SourceScanOutboxEntity
            {
                Id = Guid.NewGuid(),
                SourceScanRequestId = requestId,
                Operation = "source.scan",
                IdempotencyKey = $"source-scan:{requestId:N}",
                DueAtUtc = nowUtc,
                CreatedAtUtc = nowUtc
            });
        }
    }

    internal static async Task LockControlRangesAsync(
        FluxKnowledgeDbContext context,
        CancellationToken cancellationToken, bool includeAllRoots = false)
    {
        if (includeAllRoots)
            await context.Database.ExecuteSqlRawAsync(
                "SELECT [Id] FROM [SourceRootConfigurations] WITH (UPDLOCK, HOLDLOCK) ORDER BY [Id];", cancellationToken).ConfigureAwait(false);
        // Preserve the ordinary claim query; stopped maintenance first extends its
        // root fence to paused/deleting roots before taking the same control ranges.
        await context.Database.ExecuteSqlRawAsync(
            """
            SELECT [Id]
            FROM [SourceRootConfigurations] WITH (UPDLOCK, HOLDLOCK)
            WHERE [State] = 0
            ORDER BY [Id];

            SELECT [Id]
            FROM [SourceScanRequests] WITH (UPDLOCK, HOLDLOCK)
            ORDER BY [SourceRootId], [Id];

            SELECT [Id]
            FROM [SourceScanJobs] WITH (UPDLOCK, HOLDLOCK)
            ORDER BY [SourceScanRequestId], [Id];
            """,
            cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyList<string> DeserializeRules(string json) => JsonSerializer.Deserialize<string[]>(json) ?? [];

    internal static async Task<bool> OwnsRootScanAsync(FluxKnowledgeDbContext context, Guid rootId,
        SourceScanOwnership ownership, DateTimeOffset now, CancellationToken token)
    {
        // Caller holds the root lock used by claim creation/reclaim: no second job can become authoritative here.
        var lease = ownership.Lease;
        var job = await context.SourceScanJobs.FromSqlInterpolated($"SELECT * FROM [SourceScanJobs] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {lease.JobId}")
            .SingleOrDefaultAsync(token).ConfigureAwait(false);
        return job is not null && job.SourceScanRequestId == ownership.RequestId.Value &&
            job.State == (int)SourceScanJobState.Running && job.LeaseOwner == lease.Owner && job.LeaseGeneration == lease.Generation &&
            job.LeaseExpiresAtUtc > now && await context.SourceScanRequests.AnyAsync(value => value.Id == job.SourceScanRequestId &&
                value.SourceRootId == rootId && value.State == (int)SourceScanRequestState.Running && value.IsReleased, token).ConfigureAwait(false) &&
            !await context.SourceScanJobs.AnyAsync(value => value.Id != job.Id && value.SourceScanRequest.SourceRootId == rootId &&
                value.State == (int)SourceScanJobState.Running && value.LeaseExpiresAtUtc > now, token).ConfigureAwait(false);
    }

    public static string? ParseGitAdmissionIdentity(string? healthEvidenceJson)
    {
        try
        {
            var evidence = JsonNode.Parse(healthEvidenceJson ?? "{}") as JsonObject;
            var fingerprint = evidence?["gitRepositoryIdentityFingerprint"]?.GetValue<string>();
            return fingerprint is not null && IsValidFingerprint(fingerprint) ? fingerprint : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException) { return null; }
    }

    public static string? ParseAdmissionIdentityFingerprint(string? healthEvidenceJson)
    {
        try
        {
            var root = JsonNode.Parse(healthEvidenceJson ?? "{}") as JsonObject;
            var physicalIdentity = root?["physicalIdentity"] as JsonObject;
            var node = physicalIdentity?["IdentityFingerprint"] ?? physicalIdentity?["identityFingerprint"];
            if (node is not JsonValue value || !value.TryGetValue<string>(out var fingerprint) || !IsValidFingerprint(fingerprint))
            {
                return null;
            }

            return fingerprint;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static bool IsValidFingerprint(string value) =>
        value.Length == 64 && value.All(static character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    internal static string MergeEvidence(string? existing, IReadOnlyList<SourceEnumerationEvidence> evidence,
        IReadOnlySet<string>? confirmedAbsent = null)
    {
        JsonObject value;
        try
        {
            value = JsonNode.Parse(existing ?? "{}") as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            value = new JsonObject();
        }

        value["enumerationErrors"] = JsonSerializer.SerializeToNode(evidence.Take(100));
        value["enumerationIssueSummary"] = JsonSerializer.SerializeToNode(SourceScanIssueSummary.Create(evidence));
        value["enumerationComplete"] = evidence.Count == 0;
        value["confirmedAbsentPathCount"] = confirmedAbsent?.Count ?? 0;
        value["confirmedAbsentPaths"] = JsonSerializer.SerializeToNode(confirmedAbsent?.Order(StringComparer.Ordinal).Take(100));
        return value.ToJsonString();
    }

}
