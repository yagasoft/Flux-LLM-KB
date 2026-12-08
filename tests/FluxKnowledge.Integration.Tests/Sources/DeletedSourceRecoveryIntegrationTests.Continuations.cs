using FluxKnowledge.Application.Documents;
using FluxKnowledge.Application.Indexing;
using FluxKnowledge.Application.Pipeline;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Application.Workers;
using FluxKnowledge.Domain.Jobs;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.Inference;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Infrastructure.SqlServer.Search;
using FluxKnowledge.Infrastructure.SqlServer.Workers;
using FluxKnowledge.Integration.Tests.Indexing;
using FluxKnowledge.Integration.Tests.Support;
using FluxKnowledge.Integrations.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FluxKnowledge.Integration.Tests.Sources;

public sealed partial class DeletedSourceRecoveryIntegrationTests
{
    [NativeSqlServerFact]
    public async Task Two_returns_reuse_the_original_unattempted_job_after_its_prior_outbox_delivery_was_released()
    {
        var progress = new SqlSourceWorkRecoveryProgress();
        await using var scenario = await Scenario.CreateAsync(fixture.ConnectionString, progress, seed: false);
        const string name = "released-before-claim.txt";
        const string text = "Two return observations do not turn an outbox receipt into a worker attempt.";
        var path = Path.Combine(scenario.Files, name);
        await File.WriteAllTextAsync(path, text);
        await scenario.ScanFilesystemAsync();
        await using var db = scenario.Factory.CreateDbContext();
        var source = await db.SourceRevisions.AsNoTracking().SingleAsync(row => row.CanonicalPath == path);
        var activity = await new SqlSourceActivityStore(scenario.Factory, TimeProvider.System).FindOrCreateAsync(new(
            new SourceRevisionId(source.Id), SourceActivityKind.TextExtraction, ExecutionClass.InProcess,
            SourceScanWorker.TextProcessorVersion, source.ContentSha256, null, null), default);
        Assert.True(await new SqlRetainedTextRegistrationStore(scenario.Factory, TimeProvider.System, scenario.Retained,
            sourceAdmission: scenario.Admission).RegisterAsync(activity, default));
        var observations = new WindowsSourceObservationReader();
        var removals = new SqlSourceRemovalReconciler(scenario.Factory, TimeProvider.System, observations, recoveryProgress: progress);
        var retirement = new SqlSourceWorkRetirement(scenario.Factory, TimeProvider.System);
        var clock = new RediscoveryClock(DateTimeOffset.UtcNow.AddSeconds(1));
        var recovery = new SqlSourceWorkRecovery(scenario.Factory, scenario.Admission, removals, observations, clock, retirement, recoveryProgress: progress);
        var outbox = new SqlOutboxStore(scenario.Factory, sourceAdmission: scenario.Admission);
        var claims = new SqlJobClaimStore(scenario.Factory, sourceAdmission: scenario.Admission);
        var original = await db.Jobs.AsNoTracking().SingleAsync();
        var old = Assert.IsType<ClaimedDispatchMessage>(await outbox.ClaimNextDueAsync("original", clock.Now,
            TimeSpan.FromMinutes(2), [PipelineOperations.ExtractUtf8], default));

        for (var occurrence = 0; occurrence < 2; occurrence++)
        {
            File.Delete(path);
            await scenario.PendingAsync(name, subtree: false, removalOnly: true);
            Assert.Equal(1, await removals.ReconcileAsync(default));
            if (occurrence == 0)
            {
                Assert.Null(await claims.ClaimForDispatchAsync(old, "original", clock.Now, TimeSpan.FromMinutes(2), default));
                Assert.True(await outbox.TryReleaseAsync(old, clock.Now, default));
            }
            Assert.Equal(1, await retirement.RetireAsync(default));
            await File.WriteAllTextAsync(path, text);
            await scenario.ScanFilesystemAsync();
            clock.Now = DateTimeOffset.UtcNow.AddSeconds(1);
            await recovery.AdvanceAsync(default);
            var exact = await db.Jobs.AsNoTracking().SingleAsync();
            var delivery = await db.OutboxMessages.AsNoTracking().SingleAsync();
            Assert.Equal(original.Id, exact.Id);
            Assert.Equal((int)PublicJobState.WorkerQueued, exact.PublicState);
            Assert.Equal(0, exact.AttemptCount);
            Assert.Equal(0, exact.LeaseGeneration);
            Assert.Equal(old.DispatchMessageId.Value, delivery.Id);
            Assert.Equal(old.LeaseGeneration, delivery.LeaseGeneration);
            Assert.Null(delivery.LeaseOwner);
        }

        Assert.False(await db.JobAttempts.AnyAsync(row => row.JobId == original.Id));
        var ready = Assert.IsType<ClaimedDispatchMessage>(await outbox.ClaimNextDueAsync("new", clock.Now,
            TimeSpan.FromMinutes(2), [PipelineOperations.ExtractUtf8], default));
        Assert.True(ready.LeaseGeneration > old.LeaseGeneration);
        Assert.Null(await claims.ClaimForDispatchAsync(old, "original", clock.Now, TimeSpan.FromMinutes(2), default));
        Assert.Equal(1, Assert.IsType<ClaimedJob>(await claims.ClaimForDispatchAsync(ready, "new",
            clock.Now, TimeSpan.FromMinutes(2), default)).AttemptCount);
    }

    [NativeSqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scan_reclaim_refreshes_the_return_proof_even_when_the_cached_file_metadata_matches(bool workerWasRunning)
    {
        await using var scenario = await Scenario.CreateAsync(fixture.ConnectionString, seed: false);
        const string name = "reclaimed-proof.txt";
        const string content = "A rediscovery receipt belongs to the current scan generation.";
        var path = Path.Combine(scenario.Files, name);
        await File.WriteAllTextAsync(path, content);
        await File.WriteAllTextAsync(Path.Combine(scenario.Files, "unrelated.txt"), "An unchanged neighbour keeps its metadata receipt.");
        await scenario.ScanFilesystemAsync();
        await using var db = scenario.Factory.CreateDbContext();
        var source = await db.SourceRevisions.AsNoTracking().SingleAsync(row => row.CanonicalPath == path);
        var activities = new SqlSourceActivityStore(scenario.Factory, TimeProvider.System);
        var activity = await activities.FindOrCreateAsync(new(new SourceRevisionId(source.Id), SourceActivityKind.TextExtraction,
            ExecutionClass.InProcess, SourceScanWorker.TextProcessorVersion, source.ContentSha256, null, null), default);
        Assert.True(await new SqlRetainedTextRegistrationStore(scenario.Factory, TimeProvider.System, scenario.Retained,
            sourceAdmission: scenario.Admission).RegisterAsync(activity, default));
        var now = DateTimeOffset.UtcNow;
        if (workerWasRunning)
        {
            var outbox = new SqlOutboxStore(scenario.Factory, sourceAdmission: scenario.Admission);
            var dispatch = Assert.IsType<ClaimedDispatchMessage>(await outbox.ClaimNextDueAsync("original-worker", now,
                TimeSpan.FromMinutes(2), [PipelineOperations.ExtractUtf8], default));
            Assert.NotNull(await new SqlJobClaimStore(scenario.Factory, sourceAdmission: scenario.Admission)
                .ClaimForDispatchAsync(dispatch, "original-worker", now, TimeSpan.FromMinutes(2), default));
        }
        var observations = new WindowsSourceObservationReader();
        var removals = new SqlSourceRemovalReconciler(scenario.Factory, TimeProvider.System, observations);
        var retirement = new SqlSourceWorkRetirement(scenario.Factory, TimeProvider.System);
        File.Delete(path);
        await scenario.PendingAsync(name, subtree: false, removalOnly: true);
        Assert.Equal(1, await removals.ReconcileAsync(default));
        if (!workerWasRunning) Assert.Equal(1, await retirement.RetireAsync(default));
        await File.WriteAllTextAsync(path, content);
        using var artifacts = new ContentAddressedSourceArtifactStore(scenario.Retained);
        var coordinator = new SqlSourceIncrementalCoordinator(scenario.Factory, TimeProvider.System, new StartupJournal("I:"),
            observations, artifacts, new SourceJournalOptions { Enabled = false });
        long sourceBytesRead = 0;
        var enumerator = new LocalSourceEnumerator { SourceBytesRead = bytes => sourceBytesRead += bytes };
        var scanner = new SourceScanWorker(enumerator, scenario.Scans, artifacts, activities, incrementalCoordinator: coordinator);
        await scanner.ScanAsync(scenario.Claim.SourceRoot, scenario.Claim.ScanRequest, default);
        Assert.NotNull(await db.SourceInventoryEntries.AsNoTracking().Where(row => row.SourceRevisionId == source.Id)
            .Select(row => row.ObservationJson).SingleAsync());
        await db.SourceScanJobs.Where(row => row.Id == scenario.Claim.ControlJobId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseExpiresAtUtc, now.AddSeconds(-1)));
        var reclaim = Assert.IsType<ClaimedSourceScan>(await scenario.Scans.ClaimNextReleasedAsync("new-scan-generation",
            DateTimeOffset.UtcNow, TimeSpan.FromMinutes(10), default));
        Assert.Equal(scenario.Claim.ScanRequest.Id, reclaim.ScanRequest.Id);
        Assert.True(reclaim.LeaseGeneration > scenario.Claim.LeaseGeneration);
        var clock = new RediscoveryClock(DateTimeOffset.UtcNow.AddSeconds(1));
        var recovery = new SqlSourceWorkRecovery(scenario.Factory, scenario.Admission, removals, observations, clock);
        await recovery.AdvanceAsync(default);
        Assert.Equal(workerWasRunning ? (int)PublicJobState.WorkerProcessing : (int)PublicJobState.Failed,
            await db.Jobs.AsNoTracking().Select(row => row.PublicState).SingleAsync());

        var plan = Assert.IsType<SourceIncrementalPlan>(await coordinator.PrepareAsync(reclaim.SourceRoot, reclaim.ScanRequest, default));
        Assert.Equal(source.Id, Assert.Single(plan.OwnersRequiringRecoveryCapture));
        sourceBytesRead = 0;
        await scanner.ScanAsync(reclaim.SourceRoot, reclaim.ScanRequest, default);
        Assert.Equal(source.ByteLength, sourceBytesRead);
        clock.Now = DateTimeOffset.UtcNow.AddSeconds(3);
        recovery = new SqlSourceWorkRecovery(scenario.Factory, scenario.Admission, removals, observations, clock, retirement);
        await recovery.AdvanceAsync(default);
        await recovery.AdvanceAsync(default);
        Assert.Equal((int)PublicJobState.WorkerQueued, await db.Jobs.AsNoTracking().Select(row => row.PublicState).SingleAsync());
    }

    [NativeSqlServerFact]
    public async Task Same_content_return_cannot_reauthorize_a_claim_issued_before_removal()
    {
        await using var scenario = await Scenario.CreateAsync(fixture.ConnectionString, seed: false);
        const string name = "claim-fence.txt";
        const string text = "A result from before removal must not be accepted after return";
        var path = Path.Combine(scenario.Files, name);
        await File.WriteAllTextAsync(path, text);
        await scenario.ScanFilesystemAsync();
        await using var db = scenario.Factory.CreateDbContext();
        var source = await db.SourceRevisions.AsNoTracking().SingleAsync(row => row.CanonicalPath == path);
        var activities = new SqlSourceActivityStore(scenario.Factory, TimeProvider.System);
        var extraction = await activities.FindOrCreateAsync(new(new SourceRevisionId(source.Id), SourceActivityKind.TextExtraction,
            ExecutionClass.InProcess, SourceScanWorker.TextProcessorVersion, source.ContentSha256, null, null), default);
        Assert.True(await new SqlRetainedTextRegistrationStore(scenario.Factory, TimeProvider.System, scenario.Retained,
            sourceAdmission: scenario.Admission).RegisterAsync(extraction, default));

        var outbox = new SqlOutboxStore(scenario.Factory, sourceAdmission: scenario.Admission);
        var claims = new SqlJobClaimStore(scenario.Factory, sourceAdmission: scenario.Admission);
        var now = DateTimeOffset.UtcNow;
        var dispatch = Assert.IsType<ClaimedDispatchMessage>(await outbox.ClaimNextDueAsync("old-worker", now,
            TimeSpan.FromMinutes(2), [PipelineOperations.ExtractUtf8], default));
        var job = Assert.IsType<ClaimedJob>(await claims.ClaimForDispatchAsync(dispatch, "old-worker", now, TimeSpan.FromMinutes(2), default));
        var observations = new WindowsSourceObservationReader();
        var removals = new SqlSourceRemovalReconciler(scenario.Factory, TimeProvider.System, observations);
        File.Delete(path);
        await scenario.PendingAsync(name, subtree: false, removalOnly: true);
        Assert.Equal(1, await removals.ReconcileAsync(default));
        await File.WriteAllTextAsync(path, text);
        await scenario.ScanFilesystemAsync();

        var transitions = new SqlStageTransitionStore(scenario.Factory, sourceAdmission: scenario.Admission);
        await Assert.ThrowsAsync<SourceWorkDeferredException>(() => transitions.TransitionAsync(new(dispatch, job,
            new StageArtifact(Guid.NewGuid(), PipelineStage.Extract, source.ContentSha256, "text/plain; charset=utf-8", text, DateTimeOffset.UtcNow),
            PipelineStage.Normalise, PipelineOperations.NormaliseText, nameof(Same_content_return_cannot_reauthorize_a_claim_issued_before_removal)), default).AsTask());
        Assert.False(await db.Artifacts.AnyAsync(row => row.PipelineRecordId == job.PipelineRecordId.Value));
        var clock = new RediscoveryClock(DateTimeOffset.UtcNow.AddSeconds(1));
        var recovery = new SqlSourceWorkRecovery(scenario.Factory, scenario.Admission, removals, observations, clock,
            new SqlSourceWorkRetirement(scenario.Factory, TimeProvider.System));
        await recovery.AdvanceAsync(default);
        await recovery.AdvanceAsync(default);
        var current = Assert.IsType<ClaimedDispatchMessage>(await outbox.ClaimNextDueAsync("current-worker", clock.Now,
            TimeSpan.FromMinutes(2), [PipelineOperations.ExtractUtf8], default));
        Assert.Equal(dispatch.DispatchMessageId, current.DispatchMessageId);
        Assert.True(current.LeaseGeneration > dispatch.LeaseGeneration);
        var replacement = Assert.IsType<ClaimedJob>(await claims.ClaimForDispatchAsync(current, "current-worker", clock.Now, TimeSpan.FromMinutes(2), default));
        Assert.Equal(job.JobId, replacement.JobId);
        Assert.True(replacement.LeaseGeneration > job.LeaseGeneration);
        Assert.Equal(2, replacement.AttemptCount);
    }

    [NativeSqlServerTheory]
    [InlineData(PipelineStage.Normalise, "unchanged")]
    [InlineData(PipelineStage.CanonicalIndex, "unchanged")]
    [InlineData(PipelineStage.Embed, "unchanged")]
    [InlineData(PipelineStage.Publish, "unchanged")]
    [InlineData(PipelineStage.CanonicalIndex, "new-content")]
    [InlineData(PipelineStage.Normalise, "older-metadata-debt")]
    [InlineData(PipelineStage.Normalise, "newer-metadata-debt")]
    [InlineData(PipelineStage.Normalise, "checkpoint-input-mismatch")]
    [InlineData(PipelineStage.CanonicalIndex, "checkpoint-normalisation-mismatch")]
    [InlineData(PipelineStage.Publish, "published")]
    public async Task Verified_same_content_return_continues_exact_stage(
        PipelineStage nextStage, string condition)
    {
        var checkpointMismatch = condition.StartsWith("checkpoint-", StringComparison.Ordinal);
        await using var environment = condition == "published" || checkpointMismatch ? await SqlToUsearchRebuildTests.PipelineEnvironment
            .CreateAsync(fixture, "Unrelated lexical control document.") : null;
        await using var scenario = await Scenario.CreateAsync(fixture.ConnectionString, seed: false);
        const string name = "stage-owner.txt";
        const string text = "Stage-specific serialreturndocument content for physical return.";
        var path = Path.Combine(scenario.Files, name);
        await File.WriteAllTextAsync(path, text);
        await scenario.ScanFilesystemAsync();
        await using var db = scenario.Factory.CreateDbContext();
        var source = await db.SourceRevisions.AsNoTracking().SingleAsync(row => row.CanonicalPath == path && row.SuppressedAtUtc == null);
        var activities = new SqlSourceActivityStore(scenario.Factory, TimeProvider.System);
        var activity = await activities.FindOrCreateAsync(new(new SourceRevisionId(source.Id), SourceActivityKind.TextExtraction,
            ExecutionClass.InProcess, SourceScanWorker.TextProcessorVersion, source.ContentSha256, null, null), default);
        Assert.True(await new SqlRetainedTextRegistrationStore(scenario.Factory, TimeProvider.System, scenario.Retained,
            sourceAdmission: scenario.Admission).RegisterAsync(activity, default));

        var clock = new RediscoveryClock(DateTimeOffset.UtcNow.AddSeconds(1));
        var transitions = new StageTransitionService(new SqlStageTransitionStore(scenario.Factory, failureInjector: null, timeProvider: clock,
            sourceAdmission: scenario.Admission), new RetirementEvents(_ => Task.FromResult(true)), new ChannelOutboxWakeSignal(), clock);
        var pipeline = new SqlPipelineStore(scenario.Factory, clock);
        using var retained = new SqlRetainedSourceReader(scenario.Factory, scenario.Retained);
        var outbox = new SqlOutboxStore(scenario.Factory, sourceAdmission: scenario.Admission);
        var jobs = new SqlJobClaimStore(scenario.Factory, sourceAdmission: scenario.Admission);
        IStageWorker[] workers = [
            new ExtractUtf8StageWorker(new Utf8FileSourceReader(new LocalIngressOptions([scenario.Files])), retained, pipeline, transitions, clock),
            new NormaliseTextStageWorker(pipeline, transitions, clock),
            new CanonicalIndexStageWorker(pipeline, transitions, clock),
            new EmbedStageWorker(pipeline, new DeterministicTokenHashEmbeddingProvider(), transitions, clock)
        ];
        foreach (var worker in workers.Take((int)nextStage - (int)PipelineStage.Extract))
        {
            var message = Assert.IsType<ClaimedDispatchMessage>(await outbox.ClaimNextDueAsync("initial-worker", clock.Now,
                TimeSpan.FromMinutes(2), [worker.Operation], default));
            var job = Assert.IsType<ClaimedJob>(await jobs.ClaimForDispatchAsync(message, "initial-worker", clock.Now, TimeSpan.FromMinutes(2), default));
            await worker.ExecuteAsync(new(message, job), default);
        }
        var currentActivity = await db.SourceActivities.AsNoTracking().SingleAsync(row => row.Id == activity.Id.Value);
        var recordId = Assert.IsType<Guid>(currentActivity.ResultingPipelineRecordId);
        var initialJob = await db.Jobs.AsNoTracking().SingleAsync(row => row.PipelineRecordId == recordId && row.Stage == (int)nextStage);
        var initialDelivery = await db.OutboxMessages.AsNoTracking().SingleAsync(row => row.JobId == initialJob.Id);
        var lexical = new SqlCorpusRetrievalReader(scenario.Factory);
        var scope = await lexical.ResolveScopeAsync("all", null, null, default);
        if (condition == "published")
        {
            await using var services = environment!.Services.CreateAsyncScope();
            var publisher = services.ServiceProvider.GetRequiredService<IIndexGenerationPublisher>();
            var message = Assert.IsType<ClaimedDispatchMessage>(await outbox.ClaimNextDueAsync("publishing-worker", clock.Now,
                TimeSpan.FromMinutes(2), [PipelineOperations.Publish], default));
            var job = Assert.IsType<ClaimedJob>(await jobs.ClaimForDispatchAsync(message, "publishing-worker", clock.Now, TimeSpan.FromMinutes(2), default));
            await new PublishStageWorker(pipeline, pipeline, publisher, transitions, clock).ExecuteAsync(new(message, job), default);
            await SqlTestData.WaitForFullTextAsync(db);
            Assert.Single(await lexical.SearchAsync("serialreturndocument", scope!, 5, default));
        }
        var savedArtifacts = await db.Artifacts.AsNoTracking().Where(row => row.PipelineRecordId == recordId)
            .OrderBy(row => row.Stage).Select(row => row.Id).ToArrayAsync();

        var observations = new WindowsSourceObservationReader();
        var removals = new SqlSourceRemovalReconciler(scenario.Factory, TimeProvider.System, observations);
        var retirement = new SqlSourceWorkRetirement(scenario.Factory, TimeProvider.System);
        File.Delete(path);
        await scenario.PendingAsync(name, subtree: false, removalOnly: true);
        Assert.Equal(1, await removals.ReconcileAsync(default));
        Assert.Equal(condition == "published" ? 0 : 1, await retirement.RetireAsync(default));
        if (condition == "published")
            Assert.Empty(await lexical.SearchAsync("serialreturndocument", scope!, 5, default));
        Assert.Null(await outbox.ClaimNextDueAsync("removed-worker", clock.Now, TimeSpan.FromMinutes(2), [initialJob.Operation], default));
        var damagedStage = condition switch
        {
            "checkpoint-input-mismatch" => PipelineStage.Extract,
            "checkpoint-normalisation-mismatch" => PipelineStage.Normalise,
            _ => (PipelineStage?)null
        };
        if (damagedStage is { } damaged)
            Assert.Equal(1, await db.Artifacts.Where(row => row.PipelineRecordId == recordId && row.Stage == (int)damaged)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ContentHash, new string('b', 64))));
        Guid? pending = null;
        if (condition is "older-metadata-debt" or "newer-metadata-debt")
        {
            pending = await scenario.PendingAsync(".", subtree: true);
            await db.SourcePendingChanges.Where(row => row.Id == pending).ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.ReasonFlags, SourcePendingReasons.NamespaceMetadata));
        }
        await File.WriteAllTextAsync(path, condition == "new-content" ? text + " New revision." : text);
        await scenario.ScanFilesystemAsync();
        if (condition == "newer-metadata-debt")
            await db.SourcePendingChanges.Where(row => row.Id == pending).ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.Generation, row => row.Generation + 1));
        clock.Now = DateTimeOffset.UtcNow.AddSeconds(1);

        var first = new SqlSourceWorkRecovery(scenario.Factory, scenario.Admission, removals, observations, clock, retirement);
        var restarted = new SqlSourceWorkRecovery(scenario.Factory, scenario.Admission, removals, observations, clock, retirement);
        await Task.WhenAll(first.AdvanceAsync(default).AsTask(), restarted.AdvanceAsync(default).AsTask());
        var active = await db.SourceRevisions.AsNoTracking().SingleAsync(row => row.CanonicalPath == path && row.SuppressedAtUtc == null);
        var final = await db.Jobs.AsNoTracking().SingleAsync(row => row.Id == initialJob.Id);
        Assert.Equal(savedArtifacts, await db.Artifacts.AsNoTracking().Where(row => row.PipelineRecordId == recordId)
            .OrderBy(row => row.Stage).Select(row => row.Id).ToArrayAsync());
        if (condition == "new-content")
        {
            Assert.NotEqual(source.Id, active.Id);
            Assert.Equal((int)PublicJobState.Failed, final.PublicState);
            return;
        }
        Assert.Equal(source.Id, active.Id);
        if (condition == "published")
        {
            Assert.Equal((int)PublicJobState.Completed, final.PublicState);
            Assert.Single(await lexical.SearchAsync("serialreturndocument", scope!, 5, default));
            Assert.Equal(5, await db.Jobs.CountAsync(row => row.PipelineRecordId == recordId));
            return;
        }
        if (damagedStage is { } rewind)
        {
            Assert.Equal((int)PublicJobState.Failed, final.PublicState);
            var executions = await db.PipelineRecords.AsNoTracking().Where(row => row.SourceRevisionId == source.Id)
                .OrderBy(row => row.Revision).ToArrayAsync();
            Assert.Equal(2, executions.Length);
            Assert.Equal(recordId, executions[0].Id);
            var successor = executions[1];
            Assert.Equal(recordId, successor.ParentRevisionRecordId);
            Assert.Equal((int)rewind, successor.CurrentStage);
            var runnable = await db.OutboxMessages.AsNoTracking().Where(row => row.PipelineRecordId == successor.Id && row.DispatchedAtUtc == null)
                .ToArrayAsync();
            Assert.Equal((int)rewind, Assert.Single(runnable).Stage);
            Assert.Equal((int)rewind - (int)PipelineStage.Extract, await db.Artifacts.CountAsync(row => row.PipelineRecordId == successor.Id));
            Assert.True(executions[0].IsDeleted);
            Assert.NotNull(executions[0].CheckpointSupersededAtUtc);
            await using var services = environment!.Services.CreateAsyncScope();
            var publication = new PublishStageWorker(pipeline, pipeline,
                services.ServiceProvider.GetRequiredService<IIndexGenerationPublisher>(), transitions, clock);
            foreach (var worker in workers.Skip((int)rewind - (int)PipelineStage.Extract).Append(publication))
            {
                var current = Assert.IsType<ClaimedDispatchMessage>(await outbox.ClaimNextDueAsync("rewound-worker", clock.Now,
                    TimeSpan.FromMinutes(2), [worker.Operation], default));
                Assert.Equal(successor.Id, current.PipelineRecordId.Value);
                var claim = Assert.IsType<ClaimedJob>(await jobs.ClaimForDispatchAsync(current, "rewound-worker", clock.Now, TimeSpan.FromMinutes(2), default));
                await worker.ExecuteAsync(new(current, claim), default);
            }
            await SqlTestData.WaitForFullTextAsync(db);
            Assert.Single(await lexical.SearchAsync("serialreturndocument", scope!, 5, default));
            Assert.True(await db.PipelineRecords.AnyAsync(row => row.Id == successor.Id && row.CompletionCriteriaMet));
            return;
        }
        if (condition == "newer-metadata-debt")
        {
            Assert.Equal((int)PublicJobState.Failed, final.PublicState);
            Assert.Null(await outbox.ClaimNextDueAsync("blocked-return", clock.Now, TimeSpan.FromMinutes(2), [initialJob.Operation], default));
            return;
        }
        Assert.Equal((int)PublicJobState.WorkerQueued, final.PublicState);
        Assert.Equal(1, await db.Jobs.CountAsync(row => row.PipelineRecordId == recordId && row.Stage == (int)nextStage));
        var resumedMessage = Assert.IsType<ClaimedDispatchMessage>(await outbox.ClaimNextDueAsync("current-worker", clock.Now,
            TimeSpan.FromMinutes(2), [initialJob.Operation], default));
        Assert.Equal(initialDelivery.Id, resumedMessage.DispatchMessageId.Value);
        Assert.Equal(initialJob.Id, Assert.IsType<ClaimedJob>(await jobs.ClaimForDispatchAsync(resumedMessage, "current-worker",
            clock.Now, TimeSpan.FromMinutes(2), default)).JobId.Value);
    }

    [NativeSqlServerFact]
    public async Task Verified_return_restores_unbound_text_for_normal_registration()
    {
        await using var scenario = await Scenario.CreateAsync(fixture.ConnectionString, seed: false);
        const string name = "unbound.txt";
        var path = Path.Combine(scenario.Files, name);
        await File.WriteAllTextAsync(path, "Recover before initial registration");
        await scenario.ScanFilesystemAsync();
        await using var db = scenario.Factory.CreateDbContext();
        var source = await db.SourceRevisions.AsNoTracking().SingleAsync(row => row.CanonicalPath == path);
        var activities = new SqlSourceActivityStore(scenario.Factory, TimeProvider.System);
        var original = await activities.FindOrCreateAsync(new(new SourceRevisionId(source.Id), SourceActivityKind.TextExtraction,
            ExecutionClass.InProcess, SourceScanWorker.TextProcessorVersion, source.ContentSha256, null, null), default);
        var observations = new WindowsSourceObservationReader();
        var removals = new SqlSourceRemovalReconciler(scenario.Factory, TimeProvider.System, observations);
        var retirement = new SqlSourceWorkRetirement(scenario.Factory, TimeProvider.System);
        File.Delete(path);
        await scenario.PendingAsync(name, subtree: false, removalOnly: true);
        Assert.Equal(1, await removals.ReconcileAsync(default));
        await retirement.RetireAsync(default);
        Assert.Equal((int)SourceActivityState.CancelledSuperseded, await db.SourceActivities.AsNoTracking().Where(row => row.Id == original.Id.Value)
            .Select(row => row.State).SingleAsync());
        await File.WriteAllTextAsync(path, "Recover before initial registration");
        await scenario.ScanFilesystemAsync();
        var recovery = new SqlSourceWorkRecovery(scenario.Factory, scenario.Admission, removals, observations, TimeProvider.System, retirement);
        await recovery.AdvanceAsync(default);
        var registry = new SqlRetainedTextRegistrationStore(scenario.Factory, TimeProvider.System, scenario.Retained, sourceAdmission: scenario.Admission);
        await registry.OfferUnlinkedInProcessActivitiesAsync(default);
        Assert.NotNull(await db.SourceActivities.AsNoTracking().Where(row => row.Id == original.Id.Value)
            .Select(row => row.ResultingPipelineRecordId).SingleAsync());
    }

    [NativeSqlServerTheory]
    [InlineData("unbound")]
    [InlineData("linked")]
    [InlineData("preparation")]
    [InlineData("settled-preparation")]
    [InlineData("settled-preparation-repeated")]
    [InlineData("unconfirmed-preparation")]
    public async Task Visio_return_restores_the_original_work_for_the_companion(string previousStage)
    {
        await using var scenario = await Scenario.CreateAsync(fixture.ConnectionString, seed: false);
        const string name = "prepared-return.vsdx";
        var path = Path.Combine(scenario.Files, name);
        byte[] bytes = [0x50, 0x4b, 0x03, 0x04, 0, 0, 0, 0];
        await File.WriteAllBytesAsync(path, bytes);
        await scenario.ScanFilesystemAsync();
        await using var db = scenario.Factory.CreateDbContext();
        var source = await db.SourceRevisions.AsNoTracking().SingleAsync(row => row.CanonicalPath == path);
        var capability = VisioDocumentInputProcessor.Capability;
        var branches = new SqlRetainedProcessorBranchStore(scenario.Factory, TimeProvider.System, sourceAdmission: scenario.Admission);
        var candidate = Assert.Single(await branches.ReadPromotionCandidatesAsync(1, capability, default));
        Assert.True(await branches.PromoteAsync(candidate, capability, default));
        var preparation = await db.SourceProcessorBranches.AsNoTracking().SingleAsync(row => row.SourceRevisionId == source.Id);
        var observations = new WindowsSourceObservationReader();
        var removals = new SqlSourceRemovalReconciler(scenario.Factory, TimeProvider.System, observations);
        var retirement = new SqlSourceWorkRetirement(scenario.Factory, TimeProvider.System);
        if (previousStage is "preparation" or "settled-preparation" or "settled-preparation-repeated" or "unconfirmed-preparation")
        {
            RetainedProcessorClaim? oldClaim = null;
            if (previousStage != "preparation")
            {
                oldClaim = Assert.Single(await branches.ClaimAsync("abandoned-visio-preparation", 1, capability.ProcessorFingerprint, default));
                await db.SourceProcessorBranches.Where(row => row.Id == preparation.Id).ExecuteUpdateAsync(set => set
                    .SetProperty(row => row.LeaseExpiresAtUtc, DateTimeOffset.UtcNow.AddSeconds(-1)));
            }
            await RemoveAndRetireAsync();
            Assert.Equal((int)RetainedProcessorBranchState.Blocked, await db.SourceProcessorBranches.AsNoTracking().Where(row => row.Id == preparation.Id)
                .Select(row => row.State).SingleAsync());
            if (previousStage == "unconfirmed-preparation")
                await db.SourceProcessorAttempts.Where(row => row.BranchId == preparation.Id).ExecuteUpdateAsync(set => set
                    .SetProperty(row => row.FinishedAtUtc, (DateTimeOffset?)null)
                    .SetProperty(row => row.OutcomeCode, (string?)null));
            await RestoreAsync();
            if (previousStage == "settled-preparation-repeated")
            {
                Assert.Equal((int)RetainedProcessorBranchState.Pending, await db.SourceProcessorBranches.AsNoTracking()
                    .Where(row => row.Id == preparation.Id).Select(row => row.State).SingleAsync());
                await RemoveAndRetireAsync();
                await RestoreAsync();
            }
            var claims = await branches.ClaimAsync("resumed-visio-preparation", 1, capability.ProcessorFingerprint, default);
            if (previousStage == "unconfirmed-preparation")
            {
                Assert.Empty(claims);
                Assert.Null(await db.SourceProcessorAttempts.AsNoTracking().Where(row => row.BranchId == preparation.Id)
                    .Select(row => row.FinishedAtUtc).SingleAsync());
                return;
            }
            var resumed = Assert.Single(claims);
            Assert.Equal(preparation.Id, resumed.BranchId);
            Assert.Equal(source.Id, resumed.SourceRevisionId.Value);
            var attempts = await db.SourceProcessorAttempts.AsNoTracking().Where(row => row.BranchId == preparation.Id)
                .OrderBy(row => row.LeaseGeneration).ToArrayAsync();
            if (oldClaim is null)
            {
                Assert.Single(attempts);
                return;
            }
            Assert.Equal(2, attempts.Length);
            Assert.Equal(oldClaim.LeaseGeneration, attempts[0].LeaseGeneration);
            Assert.NotNull(attempts[0].FinishedAtUtc);
            Assert.Equal("source-removed", attempts[0].OutcomeCode);
            Assert.True(resumed.LeaseGeneration > oldClaim.LeaseGeneration);
            Assert.Equal(resumed.LeaseGeneration, attempts[1].LeaseGeneration);
            Assert.Null(attempts[1].FinishedAtUtc);
            Assert.False(await CommitPreparationAsync(oldClaim));
            Assert.True(await CommitPreparationAsync(resumed));
            Assert.Single(await db.SourceProcessorBranchMembers.AsNoTracking().Where(row => row.BranchId == preparation.Id).ToArrayAsync());
            return;
        }

        var prepared = Assert.Single(await branches.ClaimAsync("visio-preparation", 1, capability.ProcessorFingerprint, default));
        var child = DocumentProcessingInput.CreateVisioChild(prepared, new(prepared.SourceRevisionId, bytes, source.ContentSha256, bytes.Length));
        Assert.True(await branches.CommitAsync(prepared, new([child], new string('a', 64)), default));
        var request = new DocumentReprocessRequest(new SourceRevisionId(source.Id), source.ContentSha256, capability.ProcessorFingerprint);
        var member = await db.SourceProcessorBranchMembers.SingleAsync(row => row.BranchId == prepared.BranchId);
        var registry = new SqlRetainedTextRegistrationStore(scenario.Factory, TimeProvider.System, scenario.Retained, sourceAdmission: scenario.Admission);
        var registerFirst = previousStage == "linked";
        var recordBeforeRemoval = registerFirst ? await registry.RegisterVisioBranchAsync(request, prepared.BranchId, default) : null;
        Assert.Equal(registerFirst, recordBeforeRemoval.HasValue);

        await RemoveAndRetireAsync();
        Assert.Equal((int)SourceActivityState.CancelledSuperseded, await db.SourceActivities.AsNoTracking()
            .Where(row => row.Id == member.ChildSourceActivityId).Select(row => row.State).SingleAsync());
        Assert.Null(await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(scenario.Factory, [], default));

        await RestoreAsync();
        var selected = Assert.IsType<VisioScheduledWork>(await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(scenario.Factory, [], default));
        Assert.Equal(member.ChildSourceActivityId, selected.ActivityId);
        Assert.Equal(member.ChildSourceRevisionId, selected.InputId);
        Assert.Equal(prepared.BranchId, selected.BranchId);
        if (registerFirst)
            Assert.Equal(recordBeforeRemoval, selected.Delivery?.RecordId);
        else
            Assert.NotNull((await registry.RegisterScheduledVisioAsync(selected, default)).Work?.Delivery);
        Assert.Single(await db.PipelineRecords.ToArrayAsync());

        async Task RemoveAndRetireAsync()
        {
            File.Delete(path);
            await scenario.PendingAsync(name, subtree: false, removalOnly: true);
            Assert.Equal(1, await removals.ReconcileAsync(default));
            await retirement.RetireAsync(default);
        }

        async Task RestoreAsync()
        {
            await File.WriteAllBytesAsync(path, bytes);
            await scenario.ScanFilesystemAsync();
            var recovery = new SqlSourceWorkRecovery(scenario.Factory, scenario.Admission, removals, observations,
                TimeProvider.System, retirement);
            await recovery.AdvanceAsync(default);
        }

        ValueTask<bool> CommitPreparationAsync(RetainedProcessorClaim claim)
        {
            var preparedChild = DocumentProcessingInput.CreateVisioChild(claim, new(claim.SourceRevisionId, bytes, source.ContentSha256, bytes.Length));
            return branches.CommitAsync(claim, new([preparedChild], new string('a', 64)), default);
        }
    }

    [NativeSqlServerFact]
    public async Task A_returned_policy_deferred_file_is_visible_without_becoming_executable()
    {
        await using var scenario = await Scenario.CreateAsync(fixture.ConnectionString, seed: false);
        const string name = "policy-deferred.txt";
        var path = Path.Combine(scenario.Files, name);
        byte[] bytes = [0, 1, 2, 3];
        await File.WriteAllBytesAsync(path, bytes);
        await scenario.ScanFilesystemAsync();
        await using var db = scenario.Factory.CreateDbContext();
        var source = await db.SourceRevisions.AsNoTracking().SingleAsync(row => row.CanonicalPath == path);
        Assert.Equal(nameof(SourceClassification.DeferredPolicy), source.Classification);
        var observations = new WindowsSourceObservationReader();
        var removals = new SqlSourceRemovalReconciler(scenario.Factory, TimeProvider.System, observations);
        File.Delete(path);
        await scenario.PendingAsync(name, subtree: false, removalOnly: true);
        Assert.Equal(1, await removals.ReconcileAsync(default));
        await File.WriteAllBytesAsync(path, bytes);
        await scenario.ScanFilesystemAsync();
        Assert.Null(await db.SourceRevisions.AsNoTracking().Where(row => row.Id == source.Id)
            .Select(row => row.SuppressedAtUtc).SingleAsync());
        Assert.Single(await db.SourceActivities.AsNoTracking().Where(row => row.SourceRevisionId == source.Id &&
            row.State == (int)SourceActivityState.DeferredPolicy).ToArrayAsync());
        Assert.Empty(await db.Jobs.ToArrayAsync());
    }
}
