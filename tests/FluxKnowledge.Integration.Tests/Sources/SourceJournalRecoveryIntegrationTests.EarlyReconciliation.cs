using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Integrations.Files;
using FluxKnowledge.Integration.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace FluxKnowledge.Integration.Tests.Sources;

public sealed partial class SourceJournalRecoveryIntegrationTests
{
    [NativeSqlServerTheory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    public async Task Unattributed_horizon_gets_a_bounded_early_retry_and_keeps_newer_evidence(bool newerHorizon, bool newerScopedChange,
        bool staleEpoch, bool newerHorizonDuringRetry)
    {
        var area = NewArea();
        var source = Path.Combine(area, "Sources");
        Directory.CreateDirectory(source);
        try
        {
            var factory = new SourceJournalStoreIntegrationTests.ContextFactory(fixture.ConnectionString);
            var clock = new LoopClock(DateTimeOffset.UtcNow.AddSeconds(1));
            var volume = WindowsSourceChangeJournalReader.CanonicalVolume(source);
            var options = new SourceJournalOptions { Enabled = true, ApprovedVolumes = [volume] };
            var control = new SqlSourceScanStore(factory, clock, sourceJournalOptions: options);
            var initial = await RegisterAndClaimAsync(factory, control, source);
            await control.CompleteAsync(initial, new(initial.SourceRoot.Id, initial.ScanRequest.Id, 0, 0, 0, 0)
                { CompletesReconciliation = true }, null, default);
            var weeklyAt = clock.Now + initial.SourceRoot.ReconciliationCadence;
            await using (var db = factory.CreateDbContext())
            {
                var root = await db.SourceRootConfigurations.SingleAsync();
                db.SourceRootScanStates.Add(new() { SourceRootId = root.Id, VolumeIdentity = volume, BaselineEpoch = 1,
                    Mode = "JournalPartial", CoveredUsn = 100, UnresolvedThroughUsn = 100, NamespaceGeneration = 1,
                    LastReconciliationAtUtc = clock.Now, PolicyFingerprint = SqlRepositoryWorkRecovery.Policy(root) });
                db.SourceVolumeJournalCheckpoints.Add(new() { VolumeIdentity = volume, JournalId = "0000000000000001", NextUsn = 100 });
                await db.SaveChangesAsync();
            }

            using var artifacts = new ContentAddressedSourceArtifactStore(Path.Combine(area, "Retained"));
            var reader = new GapReader(volume);
            SqlSourceIncrementalCoordinator NewCoordinator() => new(factory, clock, reader, new WindowsSourceObservationReader(), artifacts, options);
            var statusStore = new SqlSourceVerificationStore(factory, clock, options);
            var journal = new SqlSourceChangeJournalStore(factory, clock);
            clock.Now += TimeSpan.FromHours(1);
            var earlyAt = clock.Now.AddSeconds(30);
            Assert.Equal(0, await NewCoordinator().PumpAsync(default));
            var before = Assert.IsType<SourceIncrementalStatus>((await statusStore.ReadAsync(initial.SourceRoot.Id, default))?.Scanning);
            Assert.Equal(earlyAt, before.EarlyReconciliationDueAtUtc);
            Assert.Equal("journal-namespace-change-unattributed", before.NamespaceGapReason);
            Assert.Equal(weeklyAt, before.NextWeeklyReconciliationAtUtc);
            clock.Now = earlyAt.AddSeconds(-1);
            Assert.Equal(0, await NewCoordinator().PumpAsync(default));
            Assert.Null(await control.ClaimNextReleasedAsync("before-early", clock.Now, TimeSpan.FromMinutes(10), default));

            clock.Now = earlyAt;
            var claims = await Task.WhenAll(control.ClaimNextReleasedAsync("early-first", clock.Now, TimeSpan.FromMinutes(10), default).AsTask(),
                control.ClaimNextReleasedAsync("early-competitor", clock.Now, TimeSpan.FromMinutes(10), default).AsTask());
            var early = Assert.IsType<ClaimedSourceScan>(Assert.Single(claims, claim => claim is not null));
            var coordinator = NewCoordinator();
            var plan = Assert.IsType<SourceIncrementalPlan>(await coordinator.PrepareAsync(early.SourceRoot, early.ScanRequest, default));
            Assert.True(plan.IsNamespaceSweep);
            Assert.False(plan.ForceFullContent);
            Assert.True(plan.PreserveWeeklyReconciliation);
            Assert.Equal(100, plan.Cursor?.NextUsn);

            await AcceptAsync("background-writing.txt", null, 1, isDirectory: false);
            long? expectedHorizon = null;
            if (newerHorizon) expectedHorizon = await AcceptAsync("unresolved-folder", null);
            if (newerScopedChange) await AcceptAsync("scoped-folder", source);
            await AcceptAsync("background-closing.txt", null, 0x80000000u, isDirectory: false);
            var worker = new SourceScanWorker(new LocalSourceEnumerator(), control, artifacts,
                new SqlSourceActivityStore(factory, clock), incrementalCoordinator: coordinator);
            var result = await worker.ScanAsync(early.SourceRoot, early.ScanRequest, default);
            await control.CompleteAsync(early, result, null, default);

            var after = Assert.IsType<SourceIncrementalStatus>((await statusStore.ReadAsync(initial.SourceRoot.Id, default))?.Scanning);
            Assert.Equal(clock.Now, after.LastNamespaceCoverageAtUtc);
            Assert.Equal(expectedHorizon, after.UnresolvedThroughUsn);
            Assert.Equal(!newerHorizon && !newerScopedChange, after.NamespaceComplete);
            Assert.Equal(newerScopedChange ? "journal-subtree-changed" : newerHorizon ? "journal-namespace-change-unattributed" : null,
                after.NamespaceGapReason);
            Assert.Equal(weeklyAt, after.NextWeeklyReconciliationAtUtc);
            await using (var db = factory.CreateDbContext())
                Assert.Equal(newerScopedChange, await db.SourcePendingChanges.AnyAsync(x => x.RelativePath == "scoped-folder"));

            if (staleEpoch)
                await using (var db = factory.CreateDbContext())
                    await db.SourceRootScanStates.ExecuteUpdateAsync(update => update.SetProperty(state => state.BaselineEpoch, state => state.BaselineEpoch + 1));

            var canRetry = newerHorizon && !newerScopedChange && !staleEpoch;
            var retryAt = clock.Now.AddMinutes(15);
            var retryStatus = Assert.IsType<SourceIncrementalStatus>((await statusStore.ReadAsync(initial.SourceRoot.Id, default))?.Scanning);
            Assert.Equal(canRetry ? retryAt : null, retryStatus.EarlyReconciliationDueAtUtc);
            clock.Now = retryAt.AddSeconds(-1);
            var restarted = new SqlSourceScanStore(factory, clock, sourceJournalOptions: options);
            if (!newerScopedChange)
                Assert.Null(await restarted.ClaimNextReleasedAsync("before-follow-up", clock.Now, TimeSpan.FromMinutes(10), default));
            clock.Now = retryAt;
            if (canRetry)
            {
                var retries = await Task.WhenAll(restarted.ClaimNextReleasedAsync("follow-up-first", clock.Now, TimeSpan.FromMinutes(10), default).AsTask(),
                    restarted.ClaimNextReleasedAsync("follow-up-competitor", clock.Now, TimeSpan.FromMinutes(10), default).AsTask());
                var retry = Assert.IsType<ClaimedSourceScan>(Assert.Single(retries, claim => claim is not null));
                Assert.NotEqual(early.ScanRequest.Id, retry.ScanRequest.Id);
                var retryPlan = Assert.IsType<SourceIncrementalPlan>(await coordinator.PrepareAsync(retry.SourceRoot, retry.ScanRequest, default));
                Assert.True(retryPlan.PreserveWeeklyReconciliation);
                if (newerHorizonDuringRetry) await AcceptAsync("unresolved-during-follow-up", null);
                await AcceptAsync("writing-during-follow-up.txt", null, 1, isDirectory: false);
                var retryResult = await worker.ScanAsync(retry.SourceRoot, retry.ScanRequest, default);
                await restarted.CompleteAsync(retry, retryResult, null, default);
            }

            // Restart and keep accepting unrelated volume records well past the cooldown.
            // An uncovered horizon keeps the early budget consumed. A complete root ignores them.
            clock.Now += TimeSpan.FromHours(1);
            var latest = await AcceptAsync("unrelated-folder", null);
            await NewCoordinator().PumpAsync(default);
            var later = Assert.IsType<SourceIncrementalStatus>((await statusStore.ReadAsync(initial.SourceRoot.Id, default))?.Scanning);
            Assert.Null(later.EarlyReconciliationDueAtUtc);
            var remainsPartial = canRetry ? newerHorizonDuringRetry : newerHorizon || newerScopedChange;
            Assert.Equal(remainsPartial ? latest : (long?)null, later.UnresolvedThroughUsn);
            Assert.Equal(!remainsPartial, later.NamespaceComplete);
            Assert.Equal(weeklyAt, later.NextWeeklyReconciliationAtUtc);
            if (!newerScopedChange)
            {
                Assert.Null(await control.ClaimNextReleasedAsync("no-repeat", clock.Now, TimeSpan.FromMinutes(10), default));
                clock.Now = weeklyAt;
                var weekly = Assert.IsType<ClaimedSourceScan>(await control.ClaimNextReleasedAsync("weekly", clock.Now, TimeSpan.FromMinutes(10), default));
                Assert.NotEqual(early.ScanRequest.Id, weekly.ScanRequest.Id);
                var weeklyPlan = Assert.IsType<SourceIncrementalPlan>(await coordinator.PrepareAsync(weekly.SourceRoot, weekly.ScanRequest, default));
                Assert.False(weeklyPlan.PreserveWeeklyReconciliation);
                var weeklyResult = await worker.ScanAsync(weekly.SourceRoot, weekly.ScanRequest, default);
                await control.CompleteAsync(weekly, weeklyResult, null, default);
                var settled = Assert.IsType<SourceIncrementalStatus>((await statusStore.ReadAsync(initial.SourceRoot.Id, default))?.Scanning);
                Assert.True(settled.NamespaceComplete);
                Assert.Null(settled.UnresolvedThroughUsn);
                Assert.Equal(weeklyAt + initial.SourceRoot.ReconciliationCadence, settled.NextWeeklyReconciliationAtUtc);
            }

            async Task<long> AcceptAsync(string name, string? parentPath, uint reason = 0x100, bool isDirectory = true)
            {
                var claim = Assert.IsType<JournalReadClaim>(await journal.ClaimVolumeAsync(volume, clock.Now, true, default));
                var next = claim.Cursor.NextUsn + 2;
                await journal.AcceptAsync(claim, new(claim.Cursor, claim.Cursor with { NextUsn = next },
                    [new(next - 1, next.ToString("X16"), "0000000000000999", name, reason, isDirectory) { ParentPath = parentPath }]), default);
                reader.NextUsn = next;
                return next;
            }
        }
        finally { Directory.Delete(area, true); }
    }

    [NativeSqlServerTheory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Parked_root_scope_from_before_early_scheduling_gets_one_bounded_pass(bool attributed, bool remainsIncomplete)
    {
        var area = NewArea();
        var source = Path.Combine(area, "Sources");
        Directory.CreateDirectory(source);
        try
        {
            var factory = new SourceJournalStoreIntegrationTests.ContextFactory(fixture.ConnectionString);
            var clock = new LoopClock(DateTimeOffset.UtcNow.AddSeconds(1));
            var volume = WindowsSourceChangeJournalReader.CanonicalVolume(source);
            var options = new SourceJournalOptions { Enabled = true, ApprovedVolumes = [volume] };
            var control = new SqlSourceScanStore(factory, clock, sourceJournalOptions: options);
            var initial = await RegisterAndClaimAsync(factory, control, source);
            await control.CompleteAsync(initial, new(initial.SourceRoot.Id, initial.ScanRequest.Id, 0, 0, 0, 0)
                { CompletesReconciliation = true }, null, default);
            var originalWeekly = clock.Now + initial.SourceRoot.ReconciliationCadence;
            var rootId = initial.SourceRoot.Id.Value;
            await using (var db = factory.CreateDbContext())
            {
                var root = await db.SourceRootConfigurations.SingleAsync();
                db.SourceRootScanStates.Add(new() { SourceRootId = rootId, VolumeIdentity = volume, BaselineEpoch = 1,
                    Mode = "JournalPartial", Reason = "deferred-or-incomplete-namespace", CoveredUsn = 100,
                    UnresolvedThroughUsn = remainsIncomplete ? 100L : null,
                    NamespaceGeneration = 345, Generation = 1268, NamespaceGapReason = "journal-subtree-changed",
                    LastReconciliationAtUtc = clock.Now, PolicyFingerprint = SqlRepositoryWorkRecovery.Policy(root) });
                db.SourceVolumeJournalCheckpoints.Add(new() { VolumeIdentity = volume, JournalId = "0000000000000001", NextUsn = 100 });
                db.SourcePendingChanges.Add(new() { Id = Guid.NewGuid(), SourceRootId = rootId, RelativePath = ".",
                    PathFingerprint = SqlSourceChangeJournalStore.PathKey("."), IsSubtree = true, Generation = 1268,
                    ReasonFlags = SourcePendingReasons.NamespaceMetadata | (attributed ? SourcePendingReasons.ScopedNamespace : 0),
                    LastContentUsn = 0, LastUnjournaledGeneration = 1268, NotBeforeUtc = clock.Now });
                db.SourcePendingChanges.Add(new() { Id = Guid.NewGuid(), SourceRootId = rootId, RelativePath = "parked.txt",
                    PathFingerprint = SqlSourceChangeJournalStore.PathKey("parked.txt"), Generation = 1267,
                    ReasonFlags = SourcePendingReasons.FileEvent | 1, LastContentUsn = 0, LastUnjournaledGeneration = 1267,
                    NotBeforeUtc = originalWeekly.AddDays(1) });
                await db.SaveChangesAsync();
            }
            clock.Now += TimeSpan.FromHours(1);
            var earlyAt = clock.Now.AddSeconds(30);
            using var artifacts = new ContentAddressedSourceArtifactStore(Path.Combine(area, "Retained"));
            SqlSourceIncrementalCoordinator NewCoordinator() => new(factory, clock, new GapReader(volume),
                new WindowsSourceObservationReader(), artifacts, options);

            var coordinator = NewCoordinator();
            Assert.Equal(0, await coordinator.PumpAsync(default));
            var status = Assert.IsType<SourceIncrementalStatus>((await new SqlSourceVerificationStore(factory, clock, options)
                .ReadAsync(initial.SourceRoot.Id, default))?.Scanning);
            Assert.Equal(attributed ? earlyAt : null, status.EarlyReconciliationDueAtUtc);
            Assert.Equal(originalWeekly, status.NextWeeklyReconciliationAtUtc);

            clock.Now = earlyAt.AddSeconds(-1);
            coordinator = NewCoordinator();
            Assert.Equal(0, await coordinator.PumpAsync(default));
            Assert.Null(await control.ClaimNextReleasedAsync("not-due", clock.Now, TimeSpan.FromMinutes(10), default));
            clock.Now = earlyAt;
            if (!attributed)
            {
                Assert.Equal(0, await coordinator.PumpAsync(default));
                Assert.Null(await control.ClaimNextReleasedAsync("unattributed", clock.Now, TimeSpan.FromMinutes(10), default));
                return;
            }
            Assert.Equal(1, await coordinator.PumpAsync(default));
            var early = Assert.IsType<ClaimedSourceScan>(await control.ClaimNextReleasedAsync("due", clock.Now, TimeSpan.FromMinutes(10), default));
            var plan = Assert.IsType<SourceIncrementalPlan>(await coordinator.PrepareAsync(early.SourceRoot, early.ScanRequest, default));
            Assert.True(plan.IsNamespaceSweep);
            Assert.True(plan.PreserveWeeklyReconciliation);
            Assert.False(plan.ForceFullContent);
            Assert.Contains(plan.Targets, target => target is { RelativePath: ".", Generation: 1268 });
            Assert.DoesNotContain(plan.Targets, target => target.RelativePath == "parked.txt");
            var worker = new SourceScanWorker(new LocalSourceEnumerator(), control, artifacts,
                new SqlSourceActivityStore(factory, clock), incrementalCoordinator: coordinator);
            if (remainsIncomplete)
            {
                var refused = new SourceEnumerationEvidence("permission", ".", "SourceAccessDenied") { NamespaceIncomplete = true };
                Assert.False(await coordinator.CompleteAsync(early.SourceRoot, early.ScanRequest, plan, [], [refused],
                    new HashSet<SourceRevisionId>(), null, default));
                await control.CompleteAsync(early, new(early.SourceRoot.Id, early.ScanRequest.Id, 0, 0, 0, 0)
                    { IsCompleteInventory = false, CompletesReconciliation = true }, null, default);
            }
            else
            {
                var result = await worker.ScanAsync(early.SourceRoot, early.ScanRequest, default);
                Assert.True(result.IsCompleteInventory);
                await control.CompleteAsync(early, result, null, default);
            }
            await using (var db = factory.CreateDbContext())
            {
                var state = await db.SourceRootScanStates.SingleAsync();
                Assert.Equal(!remainsIncomplete, state.NamespaceComplete);
                Assert.Equal(remainsIncomplete ? null : clock.Now, state.LastNamespaceCoverageAtUtc);
                Assert.Equal(remainsIncomplete, await db.SourcePendingChanges.AnyAsync(x => x.RelativePath == "."));
            }

            clock.Now = originalWeekly.AddSeconds(-1);
            Assert.Equal(0, await NewCoordinator().PumpAsync(default));
            Assert.Null(await control.ClaimNextReleasedAsync("budget-exhausted", clock.Now, TimeSpan.FromMinutes(10), default));
            clock.Now = originalWeekly;
            var weekly = Assert.IsType<ClaimedSourceScan>(await control.ClaimNextReleasedAsync("weekly", clock.Now, TimeSpan.FromMinutes(10), default));
            Assert.NotEqual(early.ScanRequest.Id, weekly.ScanRequest.Id);
            var weeklyPlan = Assert.IsType<SourceIncrementalPlan>(await coordinator.PrepareAsync(weekly.SourceRoot, weekly.ScanRequest, default));
            Assert.False(weeklyPlan.PreserveWeeklyReconciliation);
            Assert.Equal(remainsIncomplete, weeklyPlan.Targets.Any(target => target is { RelativePath: ".", Generation: 1268 }));
            var weeklyResult = await worker.ScanAsync(weekly.SourceRoot, weekly.ScanRequest, default);
            Assert.True(weeklyResult.IsCompleteInventory);
            await control.CompleteAsync(weekly, weeklyResult, null, default);
            await using var verify = factory.CreateDbContext();
            var parked = Assert.Single(await verify.SourcePendingChanges.ToArrayAsync());
            Assert.Equal("parked.txt", parked.RelativePath);
            Assert.Equal(1267, parked.Generation);
        }
        finally { Directory.Delete(area, true); }
    }

    [NativeSqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Root_watcher_gap_gets_one_early_pass_and_preserves_weekly_deadline(bool evidenceDuringPass)
    {
        var area = NewArea();
        Directory.CreateDirectory(area);
        try
        {
            var factory = new SourceJournalStoreIntegrationTests.ContextFactory(fixture.ConnectionString);
            var clock = new LoopClock(DateTimeOffset.UtcNow.AddSeconds(1));
            var volume = WindowsSourceChangeJournalReader.CanonicalVolume(area);
            var options = new SourceJournalOptions { Enabled = true, ApprovedVolumes = [volume] };
            var control = new SqlSourceScanStore(factory, clock, sourceJournalOptions: options);
            var first = await RegisterAndClaimAsync(factory, control, area);
            await control.CompleteAsync(first, new(first.SourceRoot.Id, first.ScanRequest.Id, 0, 0, 0, 0)
                { IsCompleteInventory = true }, null, default);
            var originalWeekly = clock.Now.Add(SourcePolicyDefaults.MetadataReconciliationCadence);
            await using (var db = factory.CreateDbContext())
            {
                var root = await db.SourceRootConfigurations.SingleAsync();
                db.SourceRootScanStates.Add(new() { SourceRootId = root.Id, VolumeIdentity = volume, BaselineEpoch = 1,
                    Mode = "Journal", NamespaceComplete = true, CoveredUsn = 100, NamespaceGeneration = 3,
                    LastReconciliationAtUtc = clock.Now, PolicyFingerprint = SqlRepositoryWorkRecovery.Policy(root) });
                db.SourceVolumeJournalCheckpoints.Add(new() { VolumeIdentity = volume, JournalId = "0000000000000001", NextUsn = 100 });
                await db.SaveChangesAsync();
            }
            clock.Now += TimeSpan.FromHours(1);
            var firstEvidence = clock.Now;
            await HintAsync();
            clock.Now += TimeSpan.FromSeconds(20);
            await HintAsync();
            Assert.Null(await control.ClaimNextReleasedAsync("too-early", clock.Now, TimeSpan.FromMinutes(10), default));

            // All dependencies are reconstructed before the due time.
            clock.Now = firstEvidence.AddSeconds(30);
            control = new SqlSourceScanStore(factory, clock, sourceJournalOptions: options);
            var early = Assert.IsType<ClaimedSourceScan>(await control.ClaimNextReleasedAsync("early", clock.Now, TimeSpan.FromMinutes(10), default));
            using var artifacts = new ContentAddressedSourceArtifactStore(Path.Combine(area, "Retained"));
            var coordinator = new SqlSourceIncrementalCoordinator(factory, clock, new GapReader(volume),
                new WindowsSourceObservationReader(), artifacts, options);
            var plan = Assert.IsType<SourceIncrementalPlan>(await coordinator.PrepareAsync(early.SourceRoot, early.ScanRequest, default));
            Assert.True(plan.IsNamespaceSweep);
            Assert.False(plan.ForceFullContent);
            if (evidenceDuringPass) await HintAsync();
            var fileIssue = new SourceEnumerationEvidence("permission", "document.pdf", "SourceAccessPermissionsUnsupported") { NativeErrorCode = 5 };
            await coordinator.CompleteAsync(early.SourceRoot, early.ScanRequest, plan, [], [fileIssue], new HashSet<SourceRevisionId>(), null, default);
            await control.CompleteAsync(early, new(early.SourceRoot.Id, early.ScanRequest.Id, 0, 0, 0, 1)
                { CompletesReconciliation = true }, null, default);
            await using (var db = factory.CreateDbContext())
            {
                var state = await db.SourceRootScanStates.SingleAsync();
                Assert.Equal(!evidenceDuringPass, state.NamespaceComplete);
                Assert.Equal(clock.Now, state.LastNamespaceCoverageAtUtc);
                Assert.Equal(plan.NamespaceGeneration, state.LastNamespaceCoverageGeneration);
                Assert.Equal(evidenceDuringPass ? "watcher-paths-incomplete" : null, state.NamespaceGapReason);
                Assert.Contains("SourceAccessPermissionsUnsupported", state.DeferredEvidenceJson);
            }
            var scanning = Assert.IsType<SourceIncrementalStatus>((await new SqlSourceVerificationStore(factory, clock, options)
                .ReadAsync(first.SourceRoot.Id, default))?.Scanning);
            Assert.Equal(1, scanning.FileAccessIssueCount);
            Assert.Equal(originalWeekly, scanning.NextWeeklyReconciliationAtUtc);
            if (evidenceDuringPass) await HintAsync();
            else
            {
                // The first episode settled. This distinct gap is due at the weekly deadline.
                clock.Now = originalWeekly.AddSeconds(-30);
                await HintAsync();
            }
            clock.Now = originalWeekly.AddSeconds(-1);
            Assert.Null(await control.ClaimNextReleasedAsync("no-repeat", clock.Now, TimeSpan.FromMinutes(10), default));
            clock.Now = originalWeekly;
            var weekly = Assert.IsType<ClaimedSourceScan>(await control.ClaimNextReleasedAsync("weekly", clock.Now, TimeSpan.FromMinutes(10), default));
            Assert.NotEqual(early.ScanRequest.Id, weekly.ScanRequest.Id);
            var weeklyPlan = Assert.IsType<SourceIncrementalPlan>(await coordinator.PrepareAsync(weekly.SourceRoot, weekly.ScanRequest, default));
            Assert.True(weeklyPlan.IsNamespaceSweep);
            Assert.False(weeklyPlan.PreserveWeeklyReconciliation);
            if (!evidenceDuringPass)
            {
                var directoryIssue = new SourceEnumerationEvidence("partial", "folder", "CloudDirectoryNamespaceIncomplete") { NamespaceIncomplete = true };
                await coordinator.CompleteAsync(weekly.SourceRoot, weekly.ScanRequest, weeklyPlan, [], [directoryIssue],
                    new HashSet<SourceRevisionId>(), null, default);
                await control.CompleteAsync(weekly, new(weekly.SourceRoot.Id, weekly.ScanRequest.Id, 0, 0, 1, 0)
                    { CompletesReconciliation = true }, null, default);
                clock.Now += TimeSpan.FromMinutes(15);
                Assert.Null(await control.ClaimNextReleasedAsync("overlap-consumed", clock.Now, TimeSpan.FromMinutes(10), default));
            }

            async Task HintAsync()
            {
                var watcher = new SqlSourceRootWatchStore(factory, clock, options);
                await watcher.RecordSignalAsync(new(first.SourceRoot.Id, SourceWatchSignalKind.Overflow, clock.Now, PathsIncomplete: true), default);
                var batch = Assert.IsType<ClaimedSourceWatchBatch>(await watcher.ClaimDueBatchAsync(clock.Now, "watch", TimeSpan.FromMinutes(1), default));
                await watcher.ReleaseScanAsync(batch, default);
            }
        }
        finally { Directory.Delete(area, true); }
    }

    [NativeSqlServerTheory]
    [InlineData("partial", "CloudDirectoryNamespaceIncomplete", true, true, false, true)]
    [InlineData("permission", "SourceAccessDenied", true, false, false, true)]
    [InlineData("permission", "SourceAccessPermissionsUnsupported", false, false, false, true)]
    [InlineData("partial", "CloudDirectoryNamespaceIncomplete", true, true, true, true)]
    [InlineData("partial", "CloudDirectoryNamespaceIncomplete", true, false, true, false)]
    [InlineData("permission", "SourceAccessDenied", true, false, true, true)]
    [InlineData("permission", "SourceAccessPermissionsUnsupported", false, false, true, true)]
    public async Task Metadata_evidence_only_earns_early_work_for_a_new_directory_coverage_gap(string kind, string reason,
        bool namespaceIncomplete, bool expectEarly, bool fromTargetedScan, bool evidenceWithinScope)
    {
        var area = NewArea();
        Directory.CreateDirectory(area);
        try
        {
            var factory = new SourceJournalStoreIntegrationTests.ContextFactory(fixture.ConnectionString);
            var clock = new LoopClock(DateTimeOffset.UtcNow.AddSeconds(1));
            var volume = WindowsSourceChangeJournalReader.CanonicalVolume(area);
            var options = new SourceJournalOptions { Enabled = true, ApprovedVolumes = [volume] };
            var control = new SqlSourceScanStore(factory, clock, sourceJournalOptions: options);
            var baseline = await RegisterAndClaimAsync(factory, control, area);
            using var artifacts = new ContentAddressedSourceArtifactStore(Path.Combine(area, "Retained"));
            var coordinator = new SqlSourceIncrementalCoordinator(factory, clock, new GapReader(volume),
                new WindowsSourceObservationReader(), artifacts, options);
            var baselinePlan = Assert.IsType<SourceIncrementalPlan>(await coordinator.PrepareAsync(baseline.SourceRoot, baseline.ScanRequest, default));
            await coordinator.CompleteAsync(baseline.SourceRoot, baseline.ScanRequest, baselinePlan, [], [], new HashSet<SourceRevisionId>(), null, default);
            await control.CompleteAsync(baseline, new(baseline.SourceRoot.Id, baseline.ScanRequest.Id, 0, 0, 0, 0) { IsCompleteInventory = true }, null, default);

            var nextWeekly = clock.Now + SourcePolicyDefaults.MetadataReconciliationCadence;
            if (fromTargetedScan)
            {
                clock.Now += TimeSpan.FromHours(1);
                var watcher = new SqlSourceRootWatchStore(factory, clock, options);
                await watcher.RecordSignalAsync(new(baseline.SourceRoot.Id, SourceWatchSignalKind.Changed, clock.Now,
                    [new("directory", true)]), default);
                clock.Now += TimeSpan.FromSeconds(3);
                var batch = Assert.IsType<ClaimedSourceWatchBatch>(await watcher.ClaimDueBatchAsync(clock.Now,
                    "directory-watch", TimeSpan.FromMinutes(1), default));
                await watcher.ReleaseScanAsync(batch, default);
                await coordinator.PumpAsync(default);
            }
            else
            {
                clock.Now = nextWeekly;
                nextWeekly += SourcePolicyDefaults.MetadataReconciliationCadence;
            }
            var issue = new SourceEnumerationEvidence(kind, !evidenceWithinScope ? "sibling" :
                namespaceIncomplete ? "directory" : "directory\\document.pdf", reason)
                { NamespaceIncomplete = namespaceIncomplete };
            var during = Assert.IsType<ClaimedSourceScan>(await control.ClaimNextReleasedAsync("scan-finds-gap", clock.Now, TimeSpan.FromMinutes(10), default));
            await FinishAsync(during, !fromTargetedScan);
            clock.Now += TimeSpan.FromMinutes(15);
            var early = await control.ClaimNextReleasedAsync("follow-up", clock.Now, TimeSpan.FromMinutes(10), default);
            if (expectEarly) await FinishAsync(Assert.IsType<ClaimedSourceScan>(early), expectSweep: true);
            else Assert.Null(early);

            clock.Now += TimeSpan.FromMinutes(15);
            Assert.Null(await control.ClaimNextReleasedAsync("no-rearm", clock.Now, TimeSpan.FromMinutes(10), default));
            clock.Now = nextWeekly;
            var weekly = Assert.IsType<ClaimedSourceScan>(await control.ClaimNextReleasedAsync("original-weekly", clock.Now, TimeSpan.FromMinutes(10), default));
            Assert.NotEqual(during.ScanRequest.Id, weekly.ScanRequest.Id);

            async Task FinishAsync(ClaimedSourceScan claim, bool expectSweep)
            {
                var plan = Assert.IsType<SourceIncrementalPlan>(await coordinator.PrepareAsync(claim.SourceRoot, claim.ScanRequest, default));
                Assert.Equal(expectSweep, plan.IsNamespaceSweep);
                await coordinator.CompleteAsync(claim.SourceRoot, claim.ScanRequest, plan, [], [issue], new HashSet<SourceRevisionId>(), null, default);
                await control.CompleteAsync(claim, new(claim.SourceRoot.Id, claim.ScanRequest.Id, 0, 0, 1, 0)
                    { CompletesReconciliation = plan.IsReconciliation }, null, default);
            }
        }
        finally { Directory.Delete(area, true); }
    }

    [NativeSqlServerTheory]
    [InlineData(null, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task Unresolved_journal_move_needs_current_root_attribution_and_keeps_its_bounded_attempts_after_restart(
        int? destinationEpoch, bool expectEarly)
    {
        var area = NewArea();
        Directory.CreateDirectory(area);
        try
        {
            var factory = new SourceJournalStoreIntegrationTests.ContextFactory(fixture.ConnectionString);
            var clock = new LoopClock(DateTimeOffset.UtcNow.AddSeconds(1));
            var volume = WindowsSourceChangeJournalReader.CanonicalVolume(area);
            var options = new SourceJournalOptions { Enabled = true, ApprovedVolumes = [volume] };
            var control = new SqlSourceScanStore(factory, clock, sourceJournalOptions: options);
            var baseline = await RegisterAndClaimAsync(factory, control, area);
            await control.CompleteAsync(baseline, new(baseline.SourceRoot.Id, baseline.ScanRequest.Id, 0, 0, 0, 0)
                { IsCompleteInventory = true }, null, default);
            var originalWeekly = clock.Now.Add(SourcePolicyDefaults.MetadataReconciliationCadence);
            const string directoryId = "000000000000002A";
            const string destinationId = "000000000000002C";
            var destinationPath = Path.Combine("destination", "new-folder");
            await using (var db = factory.CreateDbContext())
            {
                var root = await db.SourceRootConfigurations.SingleAsync();
                db.SourceRootScanStates.Add(new() { SourceRootId = root.Id, VolumeIdentity = volume, BaselineEpoch = 2,
                    Mode = "Journal", NamespaceComplete = true, CoveredUsn = 100,
                    LastReconciliationAtUtc = clock.Now, PolicyFingerprint = SqlRepositoryWorkRecovery.Policy(root) });
                db.SourceVolumeJournalCheckpoints.Add(new() { VolumeIdentity = volume, JournalId = "0000000000000001", NextUsn = 100 });
                db.SourceInventoryEntries.Add(new() { Id = Guid.NewGuid(), SourceRootId = root.Id, RelativePath = "subtree",
                    PathFingerprint = SqlSourceChangeJournalStore.PathKey("subtree"), FileId = directoryId, IsDirectory = true, BaselineEpoch = 2 });
                if (destinationEpoch is { } epoch)
                    db.SourceInventoryEntries.Add(new() { Id = Guid.NewGuid(), SourceRootId = root.Id, RelativePath = "destination",
                        PathFingerprint = SqlSourceChangeJournalStore.PathKey("destination"), FileId = destinationId,
                        IsDirectory = true, BaselineEpoch = epoch });
                await db.SaveChangesAsync();
            }

            clock.Now += TimeSpan.FromHours(1);
            await MoveAsync("000000000000002B", "000000000000002D"); // renamed directory on the same volume, with no root authority
            clock.Now += TimeSpan.FromMinutes(1);
            Assert.Null(await control.ClaimNextReleasedAsync("unrelated", clock.Now, TimeSpan.FromMinutes(1), default));
            await MoveAsync(directoryId);
            clock.Now += TimeSpan.FromSeconds(30);
            await using (var db = factory.CreateDbContext())
            {
                var state = await db.SourceRootScanStates.SingleAsync();
                if (!expectEarly)
                {
                    Assert.Null(state.EarlyReconciliationDueAtUtc);
                    Assert.Contains(await db.SourcePendingChanges.Select(x => x.RelativePath).ToArrayAsync(), x => x == destinationPath);
                    Assert.Null(await control.ClaimNextReleasedAsync("exact-target-only", clock.Now, TimeSpan.FromMinutes(1), default));
                    return;
                }
                Assert.Equal("journal-subtree-destination-unresolved", state.NamespaceGapReason);
                Assert.Equal(clock.Now, state.EarlyReconciliationDueAtUtc);
                Assert.False(await db.SourcePendingChanges.AnyAsync(x => x.RelativePath == destinationPath));
                var root = await db.SourceRootConfigurations.SingleAsync();
                root.State = (int)SourceRootState.Paused;
                await db.SaveChangesAsync();
            }
            Assert.Null(await control.ClaimNextReleasedAsync("paused", clock.Now, TimeSpan.FromMinutes(1), default));
            await using (var db = factory.CreateDbContext())
                await db.SourceRootConfigurations.ExecuteUpdateAsync(updates => updates
                    .SetProperty(x => x.State, (int)SourceRootState.Enabled));
            var outsidePolicy = new SqlSourceScanStore(factory, clock, sourceJournalOptions: new() { Enabled = true, ApprovedVolumes = [] });
            Assert.Null(await outsidePolicy.ClaimNextReleasedAsync("outside-allowlist", clock.Now, TimeSpan.FromMinutes(1), default));

            var claims = await Task.WhenAll(control.ClaimNextReleasedAsync("first", clock.Now, TimeSpan.FromMinutes(1), default).AsTask(),
                control.ClaimNextReleasedAsync("competing", clock.Now, TimeSpan.FromMinutes(1), default).AsTask());
            var early = Assert.IsType<ClaimedSourceScan>(Assert.Single(claims, x => x is not null));
            clock.Now += TimeSpan.FromMinutes(1); // crash before preparation
            var restarted = new SqlSourceScanStore(factory, clock, sourceJournalOptions: options);
            var second = Assert.IsType<ClaimedSourceScan>(await restarted.ClaimNextReleasedAsync("restart", clock.Now, TimeSpan.FromMinutes(1), default));
            Assert.Equal(early.ScanRequest.Id, second.ScanRequest.Id);
            Assert.True(second.LeaseGeneration > early.LeaseGeneration);
            clock.Now += TimeSpan.FromMinutes(1); // second crash
            Assert.Null(await restarted.ClaimNextReleasedAsync("exhausted", clock.Now, TimeSpan.FromMinutes(1), default));
            await MoveAsync(directoryId);
            clock.Now += TimeSpan.FromMinutes(1);
            Assert.Null(await restarted.ClaimNextReleasedAsync("repeated-move", clock.Now, TimeSpan.FromMinutes(1), default));
            clock.Now = originalWeekly;
            var weekly = Assert.IsType<ClaimedSourceScan>(await restarted.ClaimNextReleasedAsync("weekly", clock.Now, TimeSpan.FromMinutes(1), default));
            Assert.NotEqual(early.ScanRequest.Id, weekly.ScanRequest.Id);

            async Task MoveAsync(string id, string parentId = destinationId)
            {
                var store = new SqlSourceChangeJournalStore(factory, clock);
                var claim = Assert.IsType<JournalReadClaim>(await store.ClaimVolumeAsync(volume, clock.Now, true, default));
                await store.AcceptAsync(claim, new(claim.Cursor, claim.Cursor with { NextUsn = claim.Cursor.NextUsn + 2 },
                    [new(claim.Cursor.NextUsn + 1, id, parentId, "new-folder", 0x2000, true)]), default);
            }
        }
        finally { Directory.Delete(area, true); }
    }
}
