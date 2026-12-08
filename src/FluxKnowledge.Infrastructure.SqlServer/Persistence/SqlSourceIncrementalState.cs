using System.Text.Json;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence;

internal static class SqlSourceIncrementalState
{
    internal const int EarlyReconciliationRequestKind = 6;
    internal const int EarlyReconciliationMaximumAttempts = 2;
    internal const int EarlyReconciliationMaximumRequests = 2;
    internal const int ReconciliationCooldownMinutes = 15;
    internal const string UnattributedNamespaceGap = "journal-namespace-change-unattributed";

    internal static DateTimeOffset? WeeklyAnchor(SourceRootScanStateEntity? state, SourceRootConfigurationEntity root) =>
        state?.WeeklyReconciliationAnchorAtUtc ?? state?.LastReconciliationAtUtc ?? root.LastScanCompletedAtUtc;

    internal static bool MatchesEarlyReconciliationConfiguration(SourceRootConfigurationEntity root, string policyFingerprint) =>
        root.State == (int)SourceRootState.Enabled &&
        root.ReconciliationCadenceSeconds == SourcePolicyDefaults.MetadataReconciliationSeconds &&
        policyFingerprint == SqlRepositoryWorkRecovery.Policy(root);

    internal static void ObserveNamespaceGap(SourceRootScanStateEntity state, string reason, long? throughUsn = null)
    {
        state.NamespaceComplete = false;
        state.NamespaceGeneration++;
        state.NamespaceGapReason = reason;
        if (throughUsn is { } horizon && (state.UnresolvedThroughUsn is null || horizon > state.UnresolvedThroughUsn))
            state.UnresolvedThroughUsn = horizon;
        if (state.Mode == "Journal") state.Mode = "JournalPartial";
    }

    internal static void ScheduleEarlyReconciliation(SourceRootScanStateEntity state, SourceRootConfigurationEntity root, DateTimeOffset observedAt)
    {
        if (state.EarlyReconciliationDueAtUtc is null &&
            state.Mode is "Journal" or "JournalPartial" && !RequiresBaseline(state) &&
            MatchesEarlyReconciliationConfiguration(root, state.PolicyFingerprint) &&
            WeeklyAnchor(state, root) is not null)
            state.EarlyReconciliationDueAtUtc = AncestorReconciliationDue(observedAt, state.LastReconciliationAtUtc ?? root.LastScanCompletedAtUtc);
    }

    internal static void ClearEarlyReconciliation(SourceRootScanStateEntity state)
    {
        state.EarlyReconciliationDueAtUtc = null;
        state.EarlyReconciliationRequestId = null;
    }

    internal static DateTimeOffset AncestorReconciliationDue(DateTimeOffset now, DateTimeOffset? lastReconciliation)
    {
        var due = now.AddSeconds(30);
        var afterCooldown = lastReconciliation?.AddMinutes(ReconciliationCooldownMinutes);
        return afterCooldown > due ? afterCooldown.Value : due;
    }

    internal static async Task<bool> HasEarlyRequestBudgetAsync(FluxKnowledgeDbContext db, SourceRootConfigurationEntity root,
        SourceRootScanStateEntity state, CancellationToken ct) => WeeklyAnchor(state, root) is { } anchor &&
        await db.SourceScanRequests.Where(request => request.SourceRootId == root.Id &&
                request.RequestKind == EarlyReconciliationRequestKind && request.RequestedAtUtc >= anchor)
            .OrderBy(request => request.RequestedAtUtc).Select(request => request.Id)
            .Take(EarlyReconciliationMaximumRequests).CountAsync(ct).ConfigureAwait(false) < EarlyReconciliationMaximumRequests;

    internal static async Task<DateTimeOffset?> ReadEarlyFollowUpDueAsync(FluxKnowledgeDbContext db, SourceRootConfigurationEntity root,
        SourceRootScanStateEntity state, CancellationToken ct)
    {
        if (!MatchesEarlyReconciliationConfiguration(root, state.PolicyFingerprint) ||
            state is not { Mode: "JournalPartial", NamespaceComplete: false, RecoveryRequired: false,
                EarlyReconciliationRequestId: { } requestId, WeeklyReconciliationAnchorAtUtc: { } anchor,
                LastNamespaceCoverageAtUtc: { } coverageAt, UnresolvedThroughUsn: { } horizon } ||
            horizon > state.CoveredUsn || state.LastNamespaceCoverageGeneration != state.NamespaceGeneration ||
            coverageAt != state.LastReconciliationAtUtc) return null;
        var due = coverageAt.AddMinutes(ReconciliationCooldownMinutes);
        if (due >= anchor.AddSeconds(root.ReconciliationCadenceSeconds) ||
            !await HasEarlyRequestBudgetAsync(db, root, state, ct).ConfigureAwait(false)) return null;

        var prior = await (from request in db.SourceScanRequests.AsNoTracking()
            join job in db.SourceScanJobs.AsNoTracking() on request.Id equals job.SourceScanRequestId
            from checkpoint in db.SourceVolumeJournalCheckpoints.AsNoTracking()
            where request.Id == requestId && request.SourceRootId == root.Id && request.RequestedAtUtc >= anchor &&
                request.RequestKind == EarlyReconciliationRequestKind && request.State == (int)SourceScanRequestState.Completed &&
                request.ErrorFileCount == 0 && job.State == (int)SourceScanJobState.Completed && job.Reason == null &&
                job.AttemptCount > 0 && job.LeaseOwner == null && job.LeaseExpiresAtUtc == null &&
                coverageAt >= request.RequestedAtUtc && coverageAt <= job.UpdatedAtUtc &&
                checkpoint.VolumeIdentity == state.VolumeIdentity && checkpoint.UnavailableSinceUtc == null && checkpoint.NextUsn >= horizon
            select new { request.IncrementalManifestJson, job.LeaseGeneration, checkpoint.JournalId })
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (prior?.IncrementalManifestJson is not { } manifest) return null;
        SourceIncrementalPlan? plan;
        try { plan = JsonSerializer.Deserialize<SourceIncrementalPlan>(manifest); }
        catch (JsonException) { return null; }
        // A recent clean walk only justifies another pass for journal evidence beyond
        // its own frozen start, under the same root authority and journal generation.
        return plan is { Version: 1, Mode: "Journal" or "JournalPartial", IsBaseline: false, IsReconciliation: true,
                PreserveWeeklyReconciliation: true, ForceFullContent: false, Targets: not null, Cursor: { NextUsn: >= 0 } cursor } &&
            plan.ManifestId != Guid.Empty && plan.Targets.Any(target => target is { RelativePath: ".", IsSubtree: true } &&
                (target.ReasonFlags & SourcePendingReasons.NamespaceMetadata) != 0) &&
            plan.LeaseGeneration > 0 && plan.LeaseGeneration <= prior.LeaseGeneration &&
            plan.DetectionPolicy == SourcePolicyDefaults.DetectionPolicy && plan.BaselineEpoch == state.BaselineEpoch &&
            plan.RecoveryGeneration == state.RecoveryGeneration && plan.NamespaceGeneration == state.NamespaceGeneration &&
            string.Equals(cursor.VolumeIdentity, state.VolumeIdentity, StringComparison.OrdinalIgnoreCase) &&
            cursor.JournalId.ToString("X16") == prior.JournalId && cursor.NextUsn < horizon ? due : null;
    }

    internal static bool RequiresBaseline(SourceRootScanStateEntity state) =>
        state.RecoveryRequired || state.Mode is "BaselineRequired" or "Baselining";

    internal static void InvalidateCoverage(SourceRootScanStateEntity state, string reason, long startingUsn)
    {
        if (state.BaselineEpoch == 0 || !RequiresBaseline(state) || state.RecoveryInProgress || state.Mode == "Baselining")
            state.BaselineEpoch++;
        // Even a coalesced required baseline has a new authority boundary. A saved manifest
        // cannot certify observations spanning it merely because the content epoch stayed put.
        state.RecoveryGeneration++;
        state.RecoveryRequired = true;
        state.RecoveryInProgress = false;
        ObserveNamespaceGap(state, reason);
        ClearEarlyReconciliation(state);
        state.Mode = "BaselineRequired";
        state.Reason = reason;
        state.BaselineStartUsn = startingUsn;
        state.UnresolvedThroughUsn = null;
    }

    internal static void RequirePlan(SourceRootScanStateEntity state, SourceIncrementalPlan plan)
    {
        if (plan.Version != 1 || state.BaselineEpoch != plan.BaselineEpoch || state.RecoveryGeneration != plan.RecoveryGeneration ||
            plan.Cursor is { } cursor && !cursor.VolumeIdentity.Equals(state.VolumeIdentity, StringComparison.OrdinalIgnoreCase))
            throw new SourceSnapshotChangedException("SourceScanEpochChanged");
    }
}
