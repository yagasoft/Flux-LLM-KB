using System.Text.Json.Nodes;
using FluxKnowledge.Application.Documents;
using FluxKnowledge.Application.Gpu;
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
using FluxKnowledge.Infrastructure.SqlServer.Workers;
using FluxKnowledge.Integration.Tests.Indexing;
using FluxKnowledge.Integration.Tests.Sources;
using FluxKnowledge.Integration.Tests.Support;
using FluxKnowledge.Integrations.Documents;
using FluxKnowledge.Integrations.Files;
using FluxKnowledge.Integrations.Windows;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace FluxKnowledge.Integration.Tests.Documents;

public sealed partial class SqlDocumentOcrHandoffTests
{
    [NativeSqlServerTheory]
    [InlineData("unstarted")]
    [InlineData("owned-job-empty")]
    [InlineData("legacy-capture")]
    [InlineData("repeat-return")]
    [InlineData("manual-predecessor-return")]
    [InlineData("live-delivery")]
    [InlineData("foreign-expired-delivery")]
    [InlineData("missing-native-evidence")]
    [InlineData("missing-inventory")]
    [InlineData("malformed-pages")]
    [InlineData("mismatched-pages")]
    [InlineData("mismatched-handoff")]
    [InlineData("changed-source")]
    public async Task Verified_source_return_queues_one_fresh_ocr_successor(string evidence)
    {
        await SqlTestData.ClearPhase3SourceDataAsync(_fixture);
        var manualPredecessor = evidence == "manual-predecessor-return";
        await using var index = manualPredecessor || evidence is "owned-job-empty" or "repeat-return" ? await SqlToUsearchRebuildTests.PipelineEnvironment
            .CreateAsync(_fixture, "Unrelated searchable document.") : null;
        await using var scenario = await DeletedSourceRecoveryIntegrationTests.Scenario.CreateAsync(_fixture.ConnectionString, seed: false);
        var descriptor = ImageDocumentInputProcessor.Capability;
        var observations = new WindowsSourceObservationReader();
        var retirement = new SqlSourceWorkRetirement(scenario.Factory, TimeProvider.System);
        var removals = new SqlSourceRemovalReconciler(scenario.Factory, TimeProvider.System, observations);
        var activities = new SqlSourceActivityStore(scenario.Factory, TimeProvider.System);
        var branches = new SqlRetainedProcessorBranchStore(scenario.Factory, TimeProvider.System, sourceAdmission: scenario.Admission);
        var registration = new SqlRetainedTextRegistrationStore(scenario.Factory, TimeProvider.System, scenario.Retained, sourceAdmission: scenario.Admission);
        var claims = new SqlJobClaimStore(scenario.Factory, sourceAdmission: scenario.Admission);
        var outbox = new SqlOutboxStore(scenario.Factory, sourceAdmission: scenario.Admission);
        using var artifacts = new ContentAddressedSourceArtifactStore(scenario.Retained);
        var incremental = new SqlSourceIncrementalCoordinator(scenario.Factory, TimeProvider.System, new WindowsSourceChangeJournalReader(),
            observations, artifacts, new SourceJournalOptions { Enabled = false });
        var scanner = new SourceScanWorker(new LocalSourceEnumerator(), scenario.Scans, artifacts, activities, incrementalCoordinator: incremental);
        await new SourceCapabilityService(activities,
            new LocalSourceCapabilityHandlerRegistry([new ImageDocumentInputCapabilityHandler()])).RegisterAsync(descriptor, default);

        const string file = "ocr-return.jpg";
        var path = Path.Combine(scenario.Files, file);
        byte[] content = [0xff, 0xd8, 0xff, 1, 2, 3, 4];
        await File.WriteAllBytesAsync(path, content);
        await scanner.ScanAsync(scenario.Claim.SourceRoot, scenario.Claim.ScanRequest, default);

        await using var db = scenario.Factory.CreateDbContext();
        var parent = await db.SourceRevisions.AsNoTracking().SingleAsync(row => row.CanonicalPath == path);
        var promotion = Assert.Single(await branches.ReadPromotionCandidatesAsync(1, descriptor, default));
        Assert.True(await branches.PromoteAsync(promotion, descriptor, default));
        var originalBranch = Assert.Single(await branches.ClaimAsync("original-ocr", 1, descriptor.ProcessorFingerprint, default));
        var processor = new ImageDocumentInputProcessor();
        var originalCompletion = await processor.ProcessAsync(originalBranch, new(new(parent.Id), content, parent.ContentSha256, content.Length), new(), default);
        Assert.True(await branches.CommitAsync(originalBranch, originalCompletion, default));
        Assert.Equal(1, await registration.OfferUnlinkedInProcessActivitiesAsync(default));
        var child = await db.SourceRevisions.AsNoTracking().SingleAsync(row => row.ParentSourceRevisionId == parent.Id && row.OriginKind == 2);
        async Task<StageWorkItem> ClaimAsync(string operation)
        {
            var delivery = Assert.IsType<ClaimedDispatchMessage>(await outbox.ClaimNextDueAsync("ocr-worker", DateTimeOffset.UtcNow,
                TimeSpan.FromMinutes(5), [operation], default));
            var job = Assert.IsType<ClaimedJob>(await claims.ClaimForDispatchAsync(delivery, "ocr-worker", DateTimeOffset.UtcNow,
                TimeSpan.FromMinutes(5), default));
            return new(delivery, job);
        }
        var original = await ClaimAsync(PipelineOperations.ExtractDocument);
        var originalJob = original.Job;
        var originalDelivery = original.DispatchMessage;
        var ocr = CreateStore(scenario.Factory);
        var pipeline = new SqlPipelineStore(scenario.Factory);
        var transitions = new StageTransitionService(new SqlStageTransitionStore(scenario.Factory, sourceAdmission: scenario.Admission),
            new NullStatusPublisher(), new ChannelOutboxWakeSignal(), TimeProvider.System);
        using var retained = new SqlRetainedSourceReader(scenario.Factory, scenario.Retained);
        var extract = new ExtractDocumentStageWorker(retained, pipeline, new VsdxDocumentExtractor(),
            new SyncfusionPdfDocumentExtractor(new SyncfusionLicenceRegistration()), ocr, ocr, transitions, TimeProvider.System);
        var taskId = Assert.IsType<Guid>((await ocr.HandoffAsync(new(originalJob, new(child.Id), parent.ContentSha256, [0]), default)).MiniTaskId);
        var handle = await AdmitDocumentOcrTaskAsync(scenario.Factory);
        var supervisor = new DocumentOcrSupervisorIdentity(Guid.NewGuid(), new WindowsInteractiveGpuOwnerProbe().Current);
        var lease = Assert.IsType<DocumentOcrExecutionLease>((await ocr.TryClaimExecutionAsync(handle, taskId, Guid.NewGuid(), supervisor, default)).Lease);
        if (evidence == "owned-job-empty")
            Assert.True((await OwnedOcrProcessSupervisor.RunAsync(NativeCleanupChild(), new(lease, ocr), default)).CleanupConfirmed);
        else
            Assert.True((await ocr.ConfirmCleanupAsync(lease,
                new(lease.ExecutionInstanceId, DocumentOcrCleanupKind.VerifiedUnstarted, null, DateTimeOffset.UtcNow), default)).Accepted);

        async Task RetireWhileAbsentAsync(DocumentOcrExecutionLease execution)
        {
            File.Delete(path);
            await scenario.PendingAsync(file, subtree: false, removalOnly: true);
            Assert.Equal(1, await removals.ReconcileAsync(default));
            Assert.True((await ocr.ReleaseWithdrawnAsync(execution, default)).Accepted);
            Assert.Equal(1, await retirement.RetireAsync(default));
        }
        var initialReason = manualPredecessor ? "document-ocr-runtime-failed" : "source-removed";
        if (manualPredecessor)
        {
            var failed = await ocr.StoreResultAsync(lease, new(false, initialReason, []), default);
            Assert.True((await ocr.SettleCompletionAsync(handle, taskId, failed.ResultDigest, default)).Accepted);
            Assert.True(await ocr.RequeueCompletedAsync(handle, taskId, default));
            await extract.ExecuteAsync(await ClaimAsync(extract.Operation), default);
        }
        else
            await RetireWhileAbsentAsync(lease);
        Assert.Equal(initialReason, await db.Jobs.Where(row => row.Id == originalJob.JobId.Value).Select(row => row.Reason).SingleAsync());
        var oldTaskVersion = await db.GpuMiniTasks.Where(row => row.Id == taskId).Select(row => row.RowVersion).SingleAsync();
        var oldRequestVersion = await db.DocumentOcrRequests.Where(row => row.MiniTaskId == taskId).Select(row => row.RowVersion).SingleAsync();
        var originalRelations = await db.SourceActivityRelations.CountAsync();

        async Task ReturnAsync()
        {
            await File.WriteAllBytesAsync(path, content);
            await scanner.ScanAsync(scenario.Claim.SourceRoot, scenario.Claim.ScanRequest, default);
            Assert.Null(await db.SourceRevisions.Where(row => row.Id == parent.Id).Select(row => row.SuppressedAtUtc).SingleAsync());
        }
        if (manualPredecessor)
        {
            Assert.True((await branches.RequestDocumentReprocessAsync(new(new(parent.Id), parent.ContentSha256,
                descriptor.ProcessorFingerprint, originalJob.JobId.Value, scenario.Claim.SourceRoot.ConfigurationRevision), default)).Created);
        }
        else
            await ReturnAsync();
        if (evidence == "legacy-capture")
        {
            var capture = JsonNode.Parse(await db.SourceRevisions.Where(row => row.Id == parent.Id)
                .Select(row => row.CurrentDiscoveryEvidenceJson).SingleAsync() ?? "{}")!.AsObject();
            Assert.True(capture.Remove("pendingGeneration"));
            Assert.True(capture.Remove("returnAwaitingCleanup"));
            var legacy = capture.ToJsonString();
            Assert.Equal(1, await db.SourceRevisions.Where(row => row.Id == parent.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.CurrentDiscoveryEvidenceJson, legacy)));
        }
        if (evidence is "legacy-capture" or "live-delivery" or "foreign-expired-delivery")
        {
            // Older retirement left a worker handoff lease in place after the OCR
            // batch and job were settled. Preserve that exact shape for recovery.
            var oldOwner = evidence == "foreign-expired-delivery" ? "other-outbox-owner" : originalDelivery.LeaseOwner;
            var expiry = DateTimeOffset.UtcNow.AddMinutes(evidence == "live-delivery" ? 1 : -1);
            Assert.Equal(1, await db.OutboxMessages.Where(row => row.Id == originalDelivery.DispatchMessageId.Value)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseOwner, oldOwner).SetProperty(row => row.LeaseExpiresAtUtc, expiry)));
        }
        if (evidence == "missing-native-evidence")
            Assert.Equal(1, await db.GpuExecutorEvidence.Where(row => row.DispatchId == handle.DispatchId && row.VerifierKey == "ocr-owned-job-v1").ExecuteDeleteAsync());
        if (evidence == "missing-inventory")
            Assert.Equal(1, await db.SourceInventoryEntries.Where(row => row.SourceRevisionId == parent.Id).ExecuteDeleteAsync());
        if (evidence is "malformed-pages" or "mismatched-pages")
        {
            var pages = evidence == "malformed-pages" ? "{invalid" : "[1]";
            Assert.Equal(1, await db.DocumentOcrRequests.Where(row => row.MiniTaskId == taskId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.RequestedPageIndexesJson, pages)));
        }
        if (evidence == "mismatched-handoff")
            Assert.Equal(1, await db.GpuMiniTasks.Where(row => row.Id == taskId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.IdempotencyKey, new string('f', 64))));
        if (evidence == "changed-source") await File.AppendAllTextAsync(path, "changed since scan");

        SqlSourceWorkRecovery NewRecovery() => new(scenario.Factory, scenario.Admission, removals, observations, TimeProvider.System, retirement);
        async Task RecoverConcurrentlyAsync()
        {
            await Task.WhenAll(NewRecovery().AdvanceAsync(default).AsTask(), NewRecovery().AdvanceAsync(default).AsTask());
            await NewRecovery().AdvanceAsync(default);
        }
        await RecoverConcurrentlyAsync();

        var successorBranches = await db.SourceProcessorBranches.AsNoTracking().Where(row => row.SourceRevisionId == parent.Id && row.Id != originalBranch.BranchId).ToArrayAsync();
        if (evidence is "missing-native-evidence" or "missing-inventory" or "changed-source" or "live-delivery" or "foreign-expired-delivery"
            or "malformed-pages" or "mismatched-pages" or "mismatched-handoff")
        {
            Assert.Empty(successorBranches);
            Assert.Equal(originalRelations, await db.SourceActivityRelations.CountAsync());
            Assert.Null(await outbox.ClaimNextDueAsync("refused-ocr", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), [PipelineOperations.ExtractDocument], default));
            return;
        }

        var successor = Assert.Single(successorBranches);
        var claim = Assert.Single(await branches.ClaimAsync("returned-ocr", 1, descriptor.ProcessorFingerprint, default));
        Assert.Equal(successor.Id, claim.BranchId);
        var completion = await processor.ProcessAsync(claim, new(new(parent.Id), content, parent.ContentSha256, content.Length), new(), default);
        Assert.True(await branches.CommitAsync(claim, completion, default));
        Assert.Equal(1, await registration.OfferUnlinkedInProcessActivitiesAsync(default));
        var next = await ClaimAsync(PipelineOperations.ExtractDocument);
        var job = next.Job;
        Assert.Equal(PipelineStage.Extract, job.Stage);
        Assert.NotEqual(originalJob.JobId, job.JobId);
        Assert.NotEqual(originalDelivery.DispatchMessageId, next.DispatchMessage.DispatchMessageId);
        var replacementId = job.PipelineRecordId.Value;
        var replacementBranchId = successor.Id;
        await extract.ExecuteAsync(next, default);
        var nextTask = await db.DocumentOcrRequests.Where(row => row.ParentJobId == job.JobId.Value)
            .Select(row => row.MiniTaskId).SingleAsync();
        Assert.NotEqual(taskId, nextTask);
        Assert.Equal(originalRelations + 2, await db.SourceActivityRelations.CountAsync());
        Assert.Equal(initialReason, await db.Jobs.Where(row => row.Id == originalJob.JobId.Value).Select(row => row.Reason).SingleAsync());
        Assert.NotNull(await db.OutboxMessages.Where(row => row.Id == originalDelivery.DispatchMessageId.Value).Select(row => row.DispatchedAtUtc).SingleAsync());
        Assert.Equal(oldTaskVersion, await db.GpuMiniTasks.Where(row => row.Id == taskId).Select(row => row.RowVersion).SingleAsync());
        Assert.Equal(oldRequestVersion, await db.DocumentOcrRequests.Where(row => row.MiniTaskId == taskId).Select(row => row.RowVersion).SingleAsync());

        const string recognised = "Recovered synthetic OCR text.";
        var result = new DocumentOcrExecutionResult(true, "document-ocr-complete", [new(0, 0, [new("text", 1, 2, 3, 4, recognised)])]);
        var late = await Assert.ThrowsAsync<InvalidOperationException>(() => ocr.StoreResultAsync(lease, result, default).AsTask());
        Assert.Equal("document-ocr-result-owner-stale", late.Message);
        if (manualPredecessor || evidence == "repeat-return")
        {
            var repeatHandle = await AdmitDocumentOcrTaskAsync(scenario.Factory);
            var repeatLease = Assert.IsType<DocumentOcrExecutionLease>((await ocr.TryClaimExecutionAsync(repeatHandle, nextTask, Guid.NewGuid(), supervisor, default)).Lease);
            Assert.True((await ocr.ConfirmCleanupAsync(repeatLease,
                new(repeatLease.ExecutionInstanceId, DocumentOcrCleanupKind.VerifiedUnstarted, null, DateTimeOffset.UtcNow), default)).Accepted);
            await RetireWhileAbsentAsync(repeatLease);
            await ReturnAsync();
            await RecoverConcurrentlyAsync();

            var secondClaim = Assert.Single(await branches.ClaimAsync("returned-ocr-again", 1, descriptor.ProcessorFingerprint, default));
            Assert.NotEqual(successor.Id, secondClaim.BranchId);
            var replay = await branches.RequestDocumentReprocessAsync(new(new(parent.Id), parent.ContentSha256,
                descriptor.ProcessorFingerprint, next.Job.JobId.Value, scenario.Claim.SourceRoot.ConfigurationRevision), default);
            Assert.True(replay.WasReplay);
            Assert.Equal(secondClaim.BranchId, replay.SuccessorBranchId);
            var secondCompletion = await processor.ProcessAsync(secondClaim,
                new(new(parent.Id), content, parent.ContentSha256, content.Length), new(), default);
            Assert.True(await branches.CommitAsync(secondClaim, secondCompletion, default));
            Assert.Equal(1, await registration.OfferUnlinkedInProcessActivitiesAsync(default));
            var second = await ClaimAsync(PipelineOperations.ExtractDocument);
            Assert.NotEqual(next.Job.JobId, second.Job.JobId);
            Assert.NotEqual(next.DispatchMessage.DispatchMessageId, second.DispatchMessage.DispatchMessageId);
            await extract.ExecuteAsync(second, default);
            replacementId = second.Job.PipelineRecordId.Value;
            replacementBranchId = secondClaim.BranchId;
            var secondTask = await db.DocumentOcrRequests.Where(row => row.ParentJobId == second.Job.JobId.Value)
                .Select(row => row.MiniTaskId).SingleAsync();
            Assert.NotEqual(nextTask, secondTask);
            nextTask = secondTask;
            Assert.Equal(3, await db.DocumentOcrRequests.CountAsync());
            Assert.Equal(3, await db.SourceProcessorBranches.CountAsync(row => row.SourceRevisionId == parent.Id));
            Assert.Equal(originalRelations + 4, await db.SourceActivityRelations.CountAsync());
        }
        if (index is null) return;
        var originalChildActivity = await db.SourceActivities.Where(row => row.SourceRevisionId == child.Id && row.ActivityKind == (int)SourceActivityKind.DocumentParsing)
            .Select(row => row.Id).SingleAsync();
        if (manualPredecessor)
            Assert.True(await SqlCurrentSourceActivities.Query(db).AnyAsync(row => row.Id == originalChildActivity));

        var newHandle = await AdmitDocumentOcrTaskAsync(scenario.Factory);
        var newLease = Assert.IsType<DocumentOcrExecutionLease>((await ocr.TryClaimExecutionAsync(newHandle, nextTask, Guid.NewGuid(), supervisor, default)).Lease);
        var stored = await ocr.StoreResultAsync(newLease, result, default);
        Assert.True((await ocr.ConfirmCleanupAsync(newLease,
            new(newLease.ExecutionInstanceId, DocumentOcrCleanupKind.VerifiedUnstarted, null, DateTimeOffset.UtcNow), default)).Accepted);
        Assert.True((await ocr.SettleCompletionAsync(newHandle, nextTask, stored.ResultDigest, default)).Accepted);
        Assert.True(await ocr.RequeueCompletedAsync(newHandle, nextTask, default));
        await extract.ExecuteAsync(await ClaimAsync(extract.Operation), default);
        IStageWorker[] workers =
        [
            new NormaliseTextStageWorker(pipeline, transitions, TimeProvider.System),
            new CanonicalIndexStageWorker(pipeline, transitions, TimeProvider.System),
            new EmbedStageWorker(pipeline, new DeterministicTokenHashEmbeddingProvider(), transitions, TimeProvider.System),
            new PublishStageWorker(pipeline, pipeline, index.Builder, transitions, TimeProvider.System)
        ];
        foreach (var worker in workers)
            await worker.ExecuteAsync(await ClaimAsync(worker.Operation), default);
        var publication = await db.DocumentPublications.AsNoTracking().SingleAsync(row => row.OwnerSourceRevisionId == parent.Id);
        Assert.Equal(replacementId, publication.PipelineRecordId);
        Assert.Equal(replacementBranchId, publication.SourceProcessorBranchId);
        Assert.Equal(recognised, await db.Artifacts.Where(row => row.PipelineRecordId == replacementId && row.Stage == (int)PipelineStage.Extract)
            .Select(row => row.SearchText).SingleAsync());
        if (manualPredecessor)
        {
            Assert.False(await SqlCurrentSourceActivities.Query(db).AnyAsync(row => row.Id == originalChildActivity));
            Assert.Equal((int)SourceActivityState.FailedTerminal, await db.SourceActivities.Where(row => row.Id == originalChildActivity)
                .Select(row => row.State).SingleAsync());
            Assert.Equal(1, await db.SourceActivityRelations.Where(row => row.PredecessorActivityId == originalChildActivity)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ReasonCode, "unrecognised-test-relation")));
            Assert.True(await SqlCurrentSourceActivities.Query(db).AnyAsync(row => row.Id == originalChildActivity));
        }
    }
}
