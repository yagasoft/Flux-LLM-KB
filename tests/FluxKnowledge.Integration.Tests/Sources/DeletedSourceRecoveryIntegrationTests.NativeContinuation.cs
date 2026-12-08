using FluxKnowledge.Application.Documents;
using FluxKnowledge.Application.Gpu;
using FluxKnowledge.Application.Indexing;
using FluxKnowledge.Application.Pipeline;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Application.Workers;
using FluxKnowledge.Domain.Gpu;
using FluxKnowledge.Domain.Jobs;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.Inference;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using FluxKnowledge.Infrastructure.SqlServer.Workers;
using FluxKnowledge.Integration.Tests.Indexing;
using FluxKnowledge.Integration.Tests.Support;
using FluxKnowledge.Integrations.Files;
using FluxKnowledge.Integrations.Windows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FluxKnowledge.Integration.Tests.Sources;

public sealed partial class DeletedSourceRecoveryIntegrationTests
{
    [NativeSqlServerTheory]
    [InlineData("cleanup-unconfirmed")]
    [InlineData("cleanup-confirmed")]
    [InlineData("cleanup-confirmed-damaged-extract")]
    [InlineData("success-confirmed-damaged-extract")]
    [InlineData("active-before-owner-registration")]
    [InlineData("derived-cleanup-confirmed")]
    [InlineData("derived-owner-proof-stale")]
    [InlineData("retired-unstarted-handoff")]
    [InlineData("retired-unstarted-owner-mismatch")]
    [InlineData("retired-unstarted-prior-admission")]
    [InlineData("retired-unstarted-executor-claim")]
    [InlineData("retired-unstarted-unexpired")]
    public async Task Native_embedding_rediscovery_requires_exact_cleanup_before_replay(string oldExecution)
    {
        var derived = oldExecution.StartsWith("derived-", StringComparison.Ordinal);
        await using var environment = derived ? await SqlToUsearchRebuildTests.PipelineEnvironment
            .CreateAsync(fixture, "Unrelated document in the publication generation.") : null;
        await using var scenario = await Scenario.CreateAsync(fixture.ConnectionString, maximumFileBytes: 8192, seed: false);
        var damagedExtract = oldExecution.EndsWith("-damaged-extract", StringComparison.Ordinal);
        var successfulBeforeRemoval = oldExecution == "success-confirmed-damaged-extract";
        var cleanupConfirmed = derived || oldExecution is "cleanup-confirmed" or "cleanup-confirmed-damaged-extract";
        var name = derived ? "native-return.vsdx" : "native-return.txt";
        const string text = "Current retained work for rediscovery and exact synthetic GPU replay";
        var path = Path.Combine(scenario.Files, name);
        byte[] bytes = derived ? [0x50, 0x4b, 0x03, 0x04, 0, 0, 0, 0] : System.Text.Encoding.UTF8.GetBytes(text);
        await File.WriteAllBytesAsync(path, bytes);
        await scenario.ScanFilesystemAsync();
        await using var db = scenario.Factory.CreateDbContext();
        var source = await db.SourceRevisions.AsNoTracking().SingleAsync(row => row.CanonicalPath == path);
        var activities = new SqlSourceActivityStore(scenario.Factory, TimeProvider.System);
        var registry = new SqlRetainedTextRegistrationStore(scenario.Factory, TimeProvider.System, scenario.Retained,
            sourceAdmission: scenario.Admission);
        DocumentReprocessRequest? visioRequest = null;
        Guid? branchId = null;
        if (derived)
        {
            var capability = VisioDocumentInputProcessor.Capability;
            var branches = new SqlRetainedProcessorBranchStore(scenario.Factory, TimeProvider.System, sourceAdmission: scenario.Admission);
            var promotion = Assert.Single(await branches.ReadPromotionCandidatesAsync(1, capability, default));
            Assert.True(await branches.PromoteAsync(promotion, capability, default));
            var preparation = Assert.Single(await branches.ClaimAsync("visio-preparation", 1, capability.ProcessorFingerprint, default));
            var child = DocumentProcessingInput.CreateVisioChild(preparation, new(preparation.SourceRevisionId, bytes, source.ContentSha256, bytes.Length));
            Assert.True(await branches.CommitAsync(preparation, new([child], new string('c', 64)), default));
            visioRequest = new(new SourceRevisionId(source.Id), source.ContentSha256, capability.ProcessorFingerprint);
            branchId = preparation.BranchId;
            Assert.NotNull(await registry.RegisterVisioBranchAsync(visioRequest, preparation.BranchId, default));
        }
        else
        {
            var activity = await activities.FindOrCreateAsync(new(new SourceRevisionId(source.Id), SourceActivityKind.TextExtraction,
                ExecutionClass.InProcess, SourceScanWorker.TextProcessorVersion, source.ContentSha256, null, null), default);
            Assert.True(await registry.RegisterAsync(activity, default));
        }
        var clock = new RediscoveryClock(DateTimeOffset.UtcNow.AddSeconds(1));
        var runtime = new EmbeddingGpuRuntime("rediscovery-synthetic", new string('b', 64),
            new(DeterministicTokenHashEmbeddingProvider.Fingerprint, DeterministicTokenHashEmbeddingProvider.Dimensions), 1024);
        var store = new SqlStageTransitionStore(scenario.Factory, null, clock, runtime, scenario.Admission);
        var transitions = new StageTransitionService(store, new RetirementEvents(_ => Task.FromResult(true)), new ChannelOutboxWakeSignal(), clock);
        var pipeline = new SqlPipelineStore(scenario.Factory, clock);
        using var retained = new SqlRetainedSourceReader(scenario.Factory, scenario.Retained);
        var outbox = new SqlOutboxStore(scenario.Factory, embeddingRuntime: runtime, sourceAdmission: scenario.Admission);
        var jobs = new SqlJobClaimStore(scenario.Factory, sourceAdmission: scenario.Admission);
        async Task<StageWorkItem> ClaimAsync(string operation)
        {
            var message = Assert.IsType<ClaimedDispatchMessage>(operation == PipelineOperations.ExtractVisio
                ? await outbox.ClaimVisioDocumentAsync(visioRequest!, branchId!.Value, "native-return", clock.Now, TimeSpan.FromMinutes(2), default)
                : await outbox.ClaimNextDueAsync("native-return", clock.Now, TimeSpan.FromMinutes(2), [operation], default));
            return new(message, Assert.IsType<ClaimedJob>(await jobs.ClaimForDispatchAsync(message, "native-return", clock.Now, TimeSpan.FromMinutes(2), default)));
        }
        if (derived)
        {
            var work = await ClaimAsync(PipelineOperations.ExtractVisio);
            await store.TransitionAsync(new(work.DispatchMessage, work.Job, new(Guid.NewGuid(), PipelineStage.Extract,
                    source.ContentSha256, "text/plain; charset=utf-8", text, clock.Now),
                PipelineStage.Normalise, PipelineOperations.NormaliseText, nameof(Native_embedding_rediscovery_requires_exact_cleanup_before_replay)), default);
        }
        else
        {
            var extract = new ExtractUtf8StageWorker(new Utf8FileSourceReader(new LocalIngressOptions([scenario.Files])), retained, pipeline, transitions, clock);
            await extract.ExecuteAsync(await ClaimAsync(extract.Operation), default);
        }
        IStageWorker[] workers = [
            new NormaliseTextStageWorker(pipeline, transitions, clock), new CanonicalIndexStageWorker(pipeline, transitions, clock)
        ];
        foreach (var worker in workers) await worker.ExecuteAsync(await ClaimAsync(worker.Operation), default);

        var first = await ClaimAsync(PipelineOperations.Embed);
        var checkpoints = new SqlEmbeddingCheckpointStore(scenario.Factory, clock, runtime, scenario.Admission);
        var initialBatch = await checkpoints.ReadNextAsync(first, runtime.Profile, default);
        var scheduler = new SqlGpuSchedulerStore(scenario.Factory, timeProvider: clock, sourceAdmission: scenario.Admission);
        var requests = new SqlEmbeddingGpuRequestStore(scenario.Factory, scheduler, new ChannelGpuSchedulerWakeSignal(), runtime,
            clock, sourceAdmission: scenario.Admission);
        await requests.QueueAsync(first, initialBatch, default);
        if (oldExecution.StartsWith("retired-unstarted-", StringComparison.Ordinal))
        {
            await VerifyRetiredUnstartedHandoffAsync();
            return;
        }
        db.GpuCapacitySlots.Add(new GpuCapacitySlotEntity { SlotKey = "gpu-0", UpdatedAtUtc = clock.Now });
        await db.SaveChangesAsync();
        await scheduler.RunAdmissionRoundAsync(Guid.NewGuid(), GpuSchedulerWakeReason.WorkReady,
            new(4, 4096, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1)),
            (_, _) => ValueTask.FromResult(new GpuAdmissionDecision(GpuAdmissionDisposition.Admit, "gpu-0", "owner", null, EmbeddingGpuExecutor.Name)), default);
        var handle = Assert.Single(await scheduler.ReadPendingDispatchesAsync(default));
        Assert.True((await scheduler.AcknowledgeAsync(new(Guid.NewGuid(), handle), default)).Committed);
        var instance = Guid.NewGuid();
        EmbeddingGpuExecutionWork? execution = null;
        if (oldExecution == "active-before-owner-registration")
        {
            // Legacy hand-offs need not retain the old worker outbox lease.
            await db.OutboxMessages.Where(row => row.Id == first.DispatchMessage.DispatchMessageId.Value)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseOwner, (string?)null)
                    .SetProperty(row => row.LeaseExpiresAtUtc, (DateTimeOffset?)null));
        }
        else
            execution = Assert.IsType<EmbeddingGpuExecutionWork>(await requests.ClaimExecutionAsync(handle, instance,
                Guid.NewGuid(), new WindowsInteractiveGpuOwnerProbe().Current, default));

        if (successfulBeforeRemoval)
        {
            var provider = new DeterministicTokenHashEmbeddingProvider();
            var vectors = await Task.WhenAll(execution!.Batch.Chunks.Select(chunk => provider.CreateEmbeddingAsync(chunk.SearchText, default).AsTask()));
            await requests.CommitAsync(handle, instance, execution, vectors, default);
            await requests.RecordNativeCleanupAsync(handle, instance, execution.ClaimOperationId, default);
            var completion = Assert.IsType<EmbeddingGpuCompletion>(await requests.ReadPendingCompletionAsync(handle, default));
            const GpuMiniTaskBoundaryDisposition disposition = GpuMiniTaskBoundaryDisposition.Completed;
            Assert.True((await scheduler.RecordReceiptAsync(new(Guid.NewGuid(), handle, execution.MiniTaskId, disposition,
                completion.ResultDigest, GpuExecutorEvidenceClass.TaskOutcomeConfirmed), default)).Committed);
            Assert.True((await scheduler.ApplyBatchCallbackAsync(Guid.NewGuid(), new(handle,
                GpuBatchCallbackKind.Completed, [new(execution.MiniTaskId, disposition)], CapacityReleased: true), default)).Committed);
            Assert.True(await requests.RequeueSettledAsync(handle, execution.MiniTaskId, default));
            await new EmbedStageWorker(pipeline, provider, transitions, clock, checkpoints, requests)
                .ExecuteAsync(await ClaimAsync(PipelineOperations.Embed), default);
        }

        var observations = new WindowsSourceObservationReader();
        var removals = new SqlSourceRemovalReconciler(scenario.Factory, TimeProvider.System, observations);
        var retirement = new SqlSourceWorkRetirement(scenario.Factory, TimeProvider.System);
        File.Delete(path);
        await scenario.PendingAsync(name, subtree: false, removalOnly: true);
        Assert.Equal(1, await removals.ReconcileAsync(default));
        if (damagedExtract)
            Assert.Equal(1, await db.Artifacts.Where(row => row.PipelineRecordId == first.Job.PipelineRecordId.Value &&
                    row.Stage == (int)PipelineStage.Extract)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.SearchText, "corrupted extract")));
        if (successfulBeforeRemoval) Assert.Equal(1, await retirement.RetireAsync(default));
        await File.WriteAllBytesAsync(path, bytes);
        using var artifacts = new ContentAddressedSourceArtifactStore(scenario.Retained);
        var coordinator = new SqlSourceIncrementalCoordinator(scenario.Factory, TimeProvider.System, new StartupJournal("I:"),
            observations, artifacts, new SourceJournalOptions { Enabled = false });
        var scanner = new SourceScanWorker(new LocalSourceEnumerator(), scenario.Scans, artifacts, activities, incrementalCoordinator: coordinator);
        await scanner.ScanAsync(scenario.Claim.SourceRoot, scenario.Claim.ScanRequest, default);
        if (!successfulBeforeRemoval)
            Assert.NotNull(await db.SourceRevisions.AsNoTracking().Where(row => row.Id == source.Id).Select(row => row.SuppressedAtUtc).SingleAsync());
        Assert.Null(await outbox.ClaimNextDueAsync("held", clock.Now, TimeSpan.FromMinutes(2), [PipelineOperations.Embed], default));
        if (cleanupConfirmed)
        {
            await requests.RecordNativeCleanupAsync(handle, instance, execution!.ClaimOperationId, default);
            var completion = Assert.IsType<EmbeddingGpuCompletion>(await requests.ReadPendingCompletionAsync(handle, default));
            const GpuMiniTaskBoundaryDisposition disposition = GpuMiniTaskBoundaryDisposition.OutcomeUncertain;
            Assert.True((await scheduler.RecordReceiptAsync(new(Guid.NewGuid(), handle, execution.MiniTaskId, disposition,
                completion.ResultDigest, GpuExecutorEvidenceClass.TaskOutcomeUncertainConfirmed), default)).Committed);
            Assert.True((await scheduler.ApplyBatchCallbackAsync(Guid.NewGuid(), new(handle,
                GpuBatchCallbackKind.CapacityReleased, [new(execution.MiniTaskId, disposition)], CapacityReleased: true), default)).Committed);
            await requests.RequeueSettledAsync(handle, execution.MiniTaskId, default);
        }
        clock.Now = DateTimeOffset.UtcNow.AddSeconds(3);
        var recovery = new SqlSourceWorkRecovery(scenario.Factory, scenario.Admission, removals, observations, clock, retirement,
            embeddingRuntime: runtime);
        await recovery.AdvanceAsync(default);
        await recovery.AdvanceAsync(default);
        if (successfulBeforeRemoval)
        {
            var successor = Assert.Single(await db.PipelineRecords.AsNoTracking()
                .Where(row => row.ParentRevisionRecordId == first.Job.PipelineRecordId.Value).ToArrayAsync());
            Assert.Equal((int)PipelineStage.Extract, successor.CurrentStage);
            var delivery = await ClaimAsync(PipelineOperations.ExtractUtf8);
            Assert.Equal(successor.Id, delivery.Job.PipelineRecordId.Value);
            Assert.NotNull(Assert.Single(await db.EmbeddingGpuRequests.AsNoTracking().ToArrayAsync()).ResultDigest);
            return;
        }
        if (!cleanupConfirmed || damagedExtract)
        {
            Assert.Null(await outbox.ClaimNextDueAsync("native-held", clock.Now, TimeSpan.FromMinutes(2), [PipelineOperations.Embed], default));
            Assert.Single(await db.EmbeddingGpuRequests.ToArrayAsync());
            Assert.Single(await db.PipelineRecords.AsNoTracking().Where(row => row.Id == first.Job.PipelineRecordId.Value ||
                row.ParentRevisionRecordId == first.Job.PipelineRecordId.Value).ToArrayAsync());
            return;
        }
        var next = await ClaimAsync(PipelineOperations.Embed);
        Assert.True(await SqlExplicitGpuRecovery.IsMarkedAsync(db, next.Job.PipelineRecordId.Value, next.Job.JobId.Value, default));
        Assert.Equal(first.Job.JobId, next.Job.JobId);
        Assert.True(next.Job.LeaseGeneration > first.Job.LeaseGeneration);
        var replay = await checkpoints.ReadNextAsync(next, runtime.Profile, default);
        Assert.Equal(initialBatch.Chunks, replay.Chunks);
        await requests.QueueAsync(next, replay, default);
        Assert.Equal(2, await db.EmbeddingGpuRequests.CountAsync());
        Assert.Equal(2, await db.EmbeddingGpuRequests.Where(row => row.MiniTaskId == execution!.MiniTaskId).Select(row => row.State).SingleAsync());
        if (!derived) return;

        await scheduler.RunAdmissionRoundAsync(Guid.NewGuid(), GpuSchedulerWakeReason.WorkReady,
            new(4, 4096, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1)),
            (_, _) => ValueTask.FromResult(new GpuAdmissionDecision(GpuAdmissionDisposition.Admit, "gpu-0", "owner", null, EmbeddingGpuExecutor.Name)), default);
        var replacementHandle = Assert.Single(await scheduler.ReadPendingDispatchesAsync(default));
        Assert.True((await scheduler.AcknowledgeAsync(new(Guid.NewGuid(), replacementHandle), default)).Committed);
        var replacementInstance = Guid.NewGuid();
        var replacement = Assert.IsType<EmbeddingGpuExecutionWork>(await requests.ClaimExecutionAsync(replacementHandle, replacementInstance,
            Guid.NewGuid(), new WindowsInteractiveGpuOwnerProbe().Current, default));
        var embedder = new DeterministicTokenHashEmbeddingProvider();
        var values = await Task.WhenAll(replacement.Batch.Chunks.Select(chunk => embedder.CreateEmbeddingAsync(chunk.SearchText, default).AsTask()));
        await requests.CommitAsync(replacementHandle, replacementInstance, replacement, values, default);
        await requests.RecordNativeCleanupAsync(replacementHandle, replacementInstance, replacement.ClaimOperationId, default);
        var successful = Assert.IsType<EmbeddingGpuCompletion>(await requests.ReadPendingCompletionAsync(replacementHandle, default));
        Assert.True((await scheduler.RecordReceiptAsync(new(Guid.NewGuid(), replacementHandle, replacement.MiniTaskId,
            GpuMiniTaskBoundaryDisposition.Completed, successful.ResultDigest, GpuExecutorEvidenceClass.TaskOutcomeConfirmed), default)).Committed);
        Assert.True((await scheduler.ApplyBatchCallbackAsync(Guid.NewGuid(), new(replacementHandle,
            GpuBatchCallbackKind.Completed, [new(replacement.MiniTaskId, GpuMiniTaskBoundaryDisposition.Completed)], CapacityReleased: true), default)).Committed);
        Assert.True(await requests.RequeueSettledAsync(replacementHandle, replacement.MiniTaskId, default));
        await new EmbedStageWorker(pipeline, embedder, transitions, clock, checkpoints, requests)
            .ExecuteAsync(await ClaimAsync(PipelineOperations.Embed), default);
        var publish = await ClaimAsync(PipelineOperations.Publish);
        var publishRow = await db.Jobs.AsNoTracking().SingleAsync(row => row.Id == publish.Job.JobId.Value);
        await SqlRepositoryWorkRecovery.ValidateRecoveredGpuPublicationAsync(db, publishRow, runtime, default);
        if (oldExecution == "derived-owner-proof-stale")
        {
            await db.SourceScanJobs.Where(row => row.Id == scenario.Claim.ControlJobId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseExpiresAtUtc, DateTimeOffset.UtcNow.AddSeconds(-1)));
            var reclaim = Assert.IsType<ClaimedSourceScan>(await scenario.Scans.ClaimNextReleasedAsync("derived-proof-renewal",
                DateTimeOffset.UtcNow, TimeSpan.FromMinutes(10), default));
            Assert.Equal(scenario.Claim.ScanRequest.Id, reclaim.ScanRequest.Id);
            Assert.True(reclaim.LeaseGeneration > scenario.Claim.LeaseGeneration);
            await Assert.ThrowsAsync<RepositorySourceDeferredException>(() =>
                SqlRepositoryWorkRecovery.ValidateRecoveredGpuPublicationAsync(db, publishRow, runtime, default));
            var renewedPlan = Assert.IsType<SourceIncrementalPlan>(await coordinator.PrepareAsync(reclaim.SourceRoot, reclaim.ScanRequest, default));
            Assert.Equal(source.Id, Assert.Single(renewedPlan.OwnersRequiringRecoveryCapture));
            await scanner.ScanAsync(reclaim.SourceRoot, reclaim.ScanRequest, default);
            await SqlRepositoryWorkRecovery.ValidateRecoveredGpuPublicationAsync(db, publishRow, runtime, default);
        }
        await using var services = environment!.Services.CreateAsyncScope();
        var publisher = services.ServiceProvider.GetRequiredService<IIndexGenerationPublisher>();
        await new PublishStageWorker(pipeline, pipeline, publisher, transitions, clock).ExecuteAsync(publish, default);
        Assert.True(await db.DocumentPublications.AsNoTracking().AnyAsync(row =>
            row.OwnerSourceRevisionId == source.Id && row.SourceProcessorBranchId == branchId &&
            row.PipelineRecordId == publish.Job.PipelineRecordId.Value));

        async Task VerifyRetiredUnstartedHandoffAsync()
        {
            var observations = new WindowsSourceObservationReader();
            var removals = new SqlSourceRemovalReconciler(scenario.Factory, TimeProvider.System, observations);
            var retirement = new SqlSourceWorkRetirement(scenario.Factory, TimeProvider.System);
            File.Delete(path);
            await scenario.PendingAsync(name, subtree: false, removalOnly: true);
            Assert.Equal(1, await removals.ReconcileAsync(default));
            Assert.Equal(1, await retirement.RetireAsync(default));

            var oldJobId = first.Job.JobId.Value;
            var oldRecordId = first.Job.PipelineRecordId.Value;
            var oldDeliveryId = first.DispatchMessage.DispatchMessageId.Value;
            var owner = first.DispatchMessage.LeaseOwner;
            var task = await db.GpuMiniTasks.AsNoTracking().SingleAsync(row => row.ParentJobId == oldJobId);
            Assert.Equal((int)GpuMiniTaskExecutionState.Cancelled, task.ExecutionState);
            Assert.Equal(0, task.AdmissionGeneration);
            Assert.Null(task.BatchId);
            Assert.Equal(owner, task.HandoffLeaseOwner);

            await File.WriteAllBytesAsync(path, bytes);
            using var artifacts = new ContentAddressedSourceArtifactStore(scenario.Retained);
            var coordinator = new SqlSourceIncrementalCoordinator(scenario.Factory, TimeProvider.System, new StartupJournal("I:"),
                observations, artifacts, new SourceJournalOptions { Enabled = false });
            var scanner = new SourceScanWorker(new LocalSourceEnumerator(), scenario.Scans, artifacts, activities, incrementalCoordinator: coordinator);
            await scanner.ScanAsync(scenario.Claim.SourceRoot, scenario.Claim.ScanRequest, default);
            Assert.Null(await db.SourceRevisions.Where(row => row.Id == source.Id).Select(row => row.SuppressedAtUtc).SingleAsync());

            // The legacy catalogue had already verified the return while retaining this old lease.
            var historicalOwner = oldExecution == "retired-unstarted-owner-mismatch" ? "unrelated-owner" : owner;
            var historicalExpiry = oldExecution == "retired-unstarted-unexpired" ? clock.Now.AddMinutes(10) : first.DispatchMessage.LeaseExpiresAtUtc;
            Assert.Equal(1, await db.OutboxMessages.Where(row => row.Id == oldDeliveryId).ExecuteUpdateAsync(set => set
                .SetProperty(row => row.LeaseOwner, historicalOwner).SetProperty(row => row.LeaseExpiresAtUtc, historicalExpiry)));
            if (oldExecution == "retired-unstarted-prior-admission")
                await db.GpuMiniTasks.Where(row => row.Id == task.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.AdmissionGeneration, 1));
            if (oldExecution == "retired-unstarted-executor-claim")
                await db.EmbeddingGpuRequests.Where(row => row.MiniTaskId == task.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.ExecutorInstanceId, Guid.NewGuid())
                        .SetProperty(row => row.ClaimOperationId, Guid.NewGuid()).SetProperty(row => row.DispatchId, Guid.NewGuid())
                        .SetProperty(row => row.OwnerProcessId, 101).SetProperty(row => row.OwnerStartedAtUtc, clock.Now)
                        .SetProperty(row => row.OwnerMachineFingerprint, new string('a', 64)));
            var historicalTask = await db.GpuMiniTasks.AsNoTracking().SingleAsync(row => row.Id == task.Id);
            var historicalRequest = await db.EmbeddingGpuRequests.AsNoTracking().SingleAsync(row => row.MiniTaskId == task.Id);
            var historicalDraft = await db.IndexGenerations.AsNoTracking().SingleAsync(row => row.EmbeddingJobId == oldJobId);

            clock.Now = first.DispatchMessage.LeaseExpiresAtUtc.AddSeconds(1);
            var recovery = new SqlSourceWorkRecovery(scenario.Factory, scenario.Admission, removals, observations, clock, retirement,
                embeddingRuntime: runtime);
            await recovery.AdvanceAsync(default);
            await recovery.AdvanceAsync(default);

            var retiringJob = await db.Jobs.AsNoTracking().SingleAsync(row => row.Id == oldJobId);
            Assert.Equal("source-removed", retiringJob.Reason);
            Assert.Equal(first.Job.LeaseGeneration, retiringJob.LeaseGeneration);
            Assert.Equal(historicalTask.RowVersion, (await db.GpuMiniTasks.AsNoTracking().SingleAsync(row => row.Id == task.Id)).RowVersion);
            Assert.Equal(historicalRequest.RowVersion, (await db.EmbeddingGpuRequests.AsNoTracking().SingleAsync(row => row.MiniTaskId == task.Id)).RowVersion);
            Assert.Equal(historicalDraft.RowVersion, (await db.IndexGenerations.AsNoTracking().SingleAsync(row => row.Id == historicalDraft.Id)).RowVersion);
            var delivery = await db.OutboxMessages.AsNoTracking().SingleAsync(row => row.Id == oldDeliveryId);
            Assert.Equal(first.DispatchMessage.LeaseGeneration, delivery.LeaseGeneration);
            Assert.Null(delivery.DispatchedAtUtc);
            var successors = await db.PipelineRecords.AsNoTracking().Where(row => row.ParentRevisionRecordId == oldRecordId).ToArrayAsync();
            if (oldExecution != "retired-unstarted-handoff")
            {
                Assert.Equal(historicalOwner, delivery.LeaseOwner);
                Assert.Equal(historicalExpiry, delivery.LeaseExpiresAtUtc);
                Assert.Empty(successors);
                return;
            }

            Assert.Null(delivery.LeaseOwner);
            Assert.Null(delivery.LeaseExpiresAtUtc);
            var successor = Assert.Single(successors);
            Assert.Equal(source.Id, successor.SourceRevisionId);
            Assert.Equal((int)PipelineStage.Embed, successor.CurrentStage);
            var next = await ClaimAsync(PipelineOperations.Embed);
            Assert.Equal(successor.Id, next.Job.PipelineRecordId.Value);
            Assert.NotEqual(oldJobId, next.Job.JobId.Value);
            var nextBatch = await checkpoints.ReadNextAsync(next, runtime.Profile, default);
            Assert.Equal(initialBatch.Chunks.Select(chunk => chunk.SearchText), nextBatch.Chunks.Select(chunk => chunk.SearchText));
            await requests.QueueAsync(next, nextBatch, default);
            Assert.Equal(2, await db.EmbeddingGpuRequests.CountAsync());
            Assert.Null(await jobs.ClaimForDispatchAsync(first.DispatchMessage, owner, clock.Now, TimeSpan.FromMinutes(2), default));
        }
    }
}
