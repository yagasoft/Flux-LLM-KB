using FluxKnowledge.Application.Contracts;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Integration.Tests.Support;
using FluxKnowledge.Web.Components.Status;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace FluxKnowledge.Web.Tests.Components;

public sealed partial class PipelineActivitySqlTests
{
    [NativeSqlServerTheory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Early_reconciliation_date_agrees_with_the_scheduler_in_both_status_views(bool currentPolicy, bool weeklyCadence)
    {
        var now = DateTimeOffset.UtcNow;
        var root = await AddActivityRootAsync(now);
        var volume = $"synthetic-{root:N}";
        var factory = new TestDbContextFactory(_fixture.ConnectionString);
        var clock = new FixedTimeProvider(now);
        var options = new SourceJournalOptions { Enabled = true, ApprovedVolumes = [volume] };
        var earlyDue = now.AddSeconds(-1);
        await using var context = factory.CreateDbContext();
        var configuration = await context.SourceRootConfigurations.SingleAsync(x => x.Id == root);
        configuration.LastScanCompletedAtUtc = now;
        if (weeklyCadence)
            configuration.ReconciliationCadenceSeconds = SourcePolicyDefaults.MetadataReconciliationSeconds;
        context.SourceRootScanStates.Add(new() { SourceRootId = root, VolumeIdentity = volume, Mode = "JournalPartial",
            LastReconciliationAtUtc = now, EarlyReconciliationDueAtUtc = earlyDue, UnresolvedThroughUsn = 42,
            PolicyFingerprint = currentPolicy ? SqlRepositoryWorkRecovery.Policy(configuration) : "earlier-policy" });
        await context.SaveChangesAsync();

        var snapshot = await new SqlPipelineActivityReader(null, clock, options).ReadAsync(context, now, default);
        var health = Assert.IsType<SourceJournalHealth>(Assert.Single(snapshot.Sources, x => x.Id == root).JournalHealth);
        var status = await new SqlSourceVerificationStore(factory, clock, options).ReadAsync(new(root), default);
        var scanning = Assert.IsType<SourceIncrementalStatus>(status?.Scanning);
        var control = new SqlSourceScanStore(factory, clock, sourceJournalOptions: options);
        var claim = await control.ClaimNextReleasedAsync("eligible", now, TimeSpan.FromMinutes(1), default);

        var expectedEarly = currentPolicy && weeklyCadence ? earlyDue : (DateTimeOffset?)null;
        Assert.Equal(expectedEarly, health.EarlyReconciliationDueAtUtc);
        Assert.True(health.HasUnattributedJournalChanges);
        Assert.Equal(expectedEarly, scanning.EarlyReconciliationDueAtUtc);
        Assert.Equal(expectedEarly ?? now.AddSeconds(configuration.ReconciliationCadenceSeconds), health.NextReconciliationAtUtc);
        Assert.Equal(expectedEarly is not null ? root : (Guid?)null, claim?.SourceRoot.Id.Value);
    }

    [NativeSqlServerTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Journal_warning_uses_current_checkpoint_health_and_preserves_the_paused_scan_schedule(bool unavailable)
    {
        var now = DateTimeOffset.UtcNow;
        var root = await AddActivityRootAsync(now);
        var volume = $"synthetic-{root:N}";
        await using var context = new TestDbContextFactory(_fixture.ConnectionString).CreateDbContext();
        var configuration = await context.SourceRootConfigurations.SingleAsync(x => x.Id == root);
        configuration.State = (int)SourceRootState.Paused;
        configuration.LastScanCompletedAtUtc = now;
        context.SourceRootScanStates.Add(new() { SourceRootId = root, VolumeIdentity = volume, Mode = "Fallback",
            Reason = "journal-unavailable", RecoveryRequired = true, LastReconciliationAtUtc = now });
        context.SourceVolumeJournalCheckpoints.Add(new() { VolumeIdentity = volume, JournalId = "0000000000000001", NextUsn = 100,
            UnavailableSinceUtc = unavailable ? now.AddDays(-2) : null,
            LastFailureCode = unavailable ? "journal-recovery-paused" : null, DueAtUtc = now.AddSeconds(10) });
        await context.SaveChangesAsync();

        var snapshot = await new SqlPipelineActivityReader(null, new FixedTimeProvider(now)).ReadAsync(context, now, default);
        var source = Assert.Single(snapshot.Sources, x => x.Id == root);
        var health = Assert.IsType<SourceJournalHealth>(source.JournalHealth);
        Assert.Equal("Paused", source.Lifecycle);
        Assert.Equal(unavailable, health.IsUnavailable);
        Assert.True(health.RecoveryRequired);
        Assert.Equal(unavailable ? "journal-recovery-paused" : null, health.Reason);
        Assert.Equal(unavailable ? now.AddDays(-2) : null, health.UnavailableSinceUtc);
        Assert.Equal(now.AddSeconds(10), health.NextRetryAtUtc);
        Assert.Equal(now.AddMinutes(15), health.NextReconciliationAtUtc);
        Assert.Equal(900, health.ReconciliationCadenceSeconds);
        Assert.False(await context.SourceScanRequests.AnyAsync(x => x.SourceRootId == root));

        var options = new SourceJournalOptions { Enabled = true, ApprovedVolumes = ["another-volume"] };
        var updated = await new SqlPipelineActivityReader(null, new FixedTimeProvider(now), options).ReadAsync(context, now, default);
        var removed = Assert.IsType<SourceJournalHealth>(Assert.Single(updated.Sources, x => x.Id == root).JournalHealth);
        Assert.Equal("Fallback", removed.Mode);
        Assert.Equal("journal-volume-not-approved", removed.Reason);
        Assert.Null(removed.UnavailableSinceUtc);
        Assert.Null(removed.NextRetryAtUtc);
    }
}
