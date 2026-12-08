using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Operations;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Cli.Commands;
using FluxKnowledge.Domain.Jobs;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using FluxKnowledge.Infrastructure.SqlServer.Workers;
using FluxKnowledge.Integration.Tests.Support;
using FluxKnowledge.Integrations.Files;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Text.Json;
using Xunit;

namespace FluxKnowledge.Integration.Tests.Documents;

public sealed partial class VisioScopedPipelineIntegrationTests
{
    [NativeSqlServerTheory]
    [InlineData("race")]
    [InlineData("paused")]
    [InlineData("root-revision")]
    [InlineData("root-replaced")]
    [InlineData("wrong-job")]
    [InlineData("wrong-generation")]
    [InlineData("cleanup-unproven")]
    [InlineData("missing-settlement")]
    [InlineData("leased-delivery")]
    [InlineData("held")]
    [InlineData("active-rebuild")]
    [InlineData("hold-during-claim")]
    public async Task Explicit_terminal_Visio_retry_requires_an_exact_settled_current_owner(string scenario)
    {
        var physicalRoot = Path.Combine(Path.GetTempPath(), "FluxKnowledge", "visio-terminal-retry", Guid.NewGuid().ToString("N"));
        var oldRoot = physicalRoot + "-former";
        Directory.CreateDirectory(physicalRoot);
        try
        {
            byte[] bytes = [1, 2, 3, 4];
            await File.WriteAllBytesAsync(Path.Combine(physicalRoot, "public.vsdx"), bytes);
            var layout = LiveRootLayout.CreateForIsolatedTests(Path.Combine(physicalRoot, "isolated-app"));
            Directory.CreateDirectory(layout.RuntimeRoot);
            var holdPath = Path.Combine(layout.RuntimeRoot, "deployment-validation-hold.json");
            var deploymentHold = new FileDeploymentValidationHold(layout);
            var observations = new WindowsSourceObservationReader();
            var physicalConfiguration = SourceRootConfiguration.Create(physicalRoot, "Terminal retry fixture",
                recursive: true, followLinks: false, maximumFileBytes: 1024 * 1024);
            SourceFileObservation observed;
            using (var presence = observations.Open(physicalConfiguration, "public.vsdx")) observed = presence.Observation;
            var (request, _) = await SeedAsync(RetainedProcessorBranchState.Blocked, physicalRoot, observed, bytes);
            var factory = SqlTestData.CreateFactory(fixture);
            await using (var setup = await factory.CreateDbContextAsync())
            {
                using var authority = PhysicalFileIdentity.OpenDirectoryLease(physicalRoot);
                var root = await setup.SourceRootConfigurations.SingleAsync();
                root.HealthEvidenceJson = JsonSerializer.Serialize(new { physicalIdentity = new { authority.Identity.IdentityFingerprint } });
                await setup.SaveChangesAsync();
            }
            await CompleteCurrentPreparationAsync(request, factory, bytes);
            var selected = (await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default))!;
            Assert.NotNull(selected);
            var admission = new SourceWorkAdmission();
            admission.Admit(selected.RootId, selected.RootConfigurationRevision);
            var reader = new PreparedVisioReader(request.ExpectedInputSha256, bytes);
            var failure = await VisioDocumentPipelineRunner.ExecuteScheduledAsync(selected, factory, reader,
                new CleanFailingVisioExtractor(factory, selected, "unchanged"), TextWriter.Null, default, physicalRoot, admission);
            Assert.Equal("visio-document-extraction-failed", failure.Outcome);
            Assert.Null(await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default));

            await using var setupRetry = await factory.CreateDbContextAsync();
            var failedJob = await setupRetry.Jobs.AsNoTracking().SingleAsync();
            var oldDelivery = await setupRetry.OutboxMessages.AsNoTracking().SingleAsync();
            if (scenario == "paused")
                await setupRetry.SourceRootConfigurations.ExecuteUpdateAsync(update => update.SetProperty(row => row.State, (int)SourceRootState.Paused));
            if (scenario == "root-revision")
                await setupRetry.SourceRootConfigurations.ExecuteUpdateAsync(update => update.SetProperty(row => row.ConfigurationRevision, row => row.ConfigurationRevision + 1));
            if (scenario == "root-replaced")
            {
                Directory.Move(physicalRoot, oldRoot);
                Directory.CreateDirectory(physicalRoot);
                await File.WriteAllBytesAsync(Path.Combine(physicalRoot, "public.vsdx"), bytes);
            }
            if (scenario == "cleanup-unproven")
                await setupRetry.Jobs.ExecuteUpdateAsync(update => update.SetProperty(row => row.ErrorDetails, VisioScheduledClaimFence.PrivateInputProofRequired));
            if (scenario == "missing-settlement")
                await setupRetry.AuditEvents.Where(row => row.EventType == "pipeline stage failed").ExecuteDeleteAsync();
            if (scenario == "leased-delivery")
            {
                var later = DateTimeOffset.UtcNow.AddMinutes(1);
                await setupRetry.OutboxMessages.ExecuteUpdateAsync(update =>
                    update.SetProperty(row => row.LeaseOwner, "interleaved-owner").SetProperty(row => row.LeaseExpiresAtUtc, later));
            }
            if (scenario == "held") await File.WriteAllTextAsync(holdPath, "\"test-activation\"");
            if (scenario == "active-rebuild")
            {
                var operation = new CorpusRebuildOperationEntity { Id = Guid.NewGuid(), TargetEpoch = Guid.NewGuid(),
                    ManifestHash = new string('c', 64), ManifestJson = "{}", CreatedAtUtc = DateTimeOffset.UtcNow };
                setupRetry.CorpusRebuildOperations.Add(operation);
                (await setupRetry.IndexState.SingleAsync()).CorpusRebuildOperationId = operation.Id;
                await setupRetry.SaveChangesAsync();
            }

            var jobId = scenario == "wrong-job" ? Guid.NewGuid() : failedJob.Id;
            var generation = failedJob.LeaseGeneration + (scenario == "wrong-generation" ? 1 : 0);
            string[] args = ["run-visio", "--source-revision", request.SourceRevisionId.Value.ToString(),
                "--expected-input-sha256", request.ExpectedInputSha256, "--expected-processor-fingerprint", request.ExpectedProcessorFingerprint,
                "--failed-job", jobId.ToString(), "--expected-job-lease-generation", generation.ToString(CultureInfo.InvariantCulture),
                "--expected-root-configuration-revision", selected.RootConfigurationRevision.ToString(CultureInfo.InvariantCulture)];
            Assert.True(VisioDocumentCommand.TryReadRequest(args, out var retry));
            Assert.False(VisioDocumentCommand.TryReadRequest(args[..11], out _));
            var extractor = new PreparedVisioExtractor();
            async Task<int> RunAsync()
            {
                using var output = new StringWriter();
                var code = await VisioDocumentCommand.ExecuteAsync(retry, factory, reader, extractor, output, default,
                    physicalRoot, deploymentHold);
                if (scenario == "held") Assert.Contains("deployment-validation-held", output.ToString(), StringComparison.Ordinal);
                return code;
            }

            var shouldExtract = scenario is "race" or "hold-during-claim";
            if (scenario == "race")
                Assert.Equal(new[] { 0, 1 }, (await Task.WhenAll(RunAsync(), RunAsync())).Order().ToArray());
            else if (scenario == "hold-during-claim")
            {
                var queued = await SqlVisioTerminalRetry.TryQueueAsync(factory, retry, admission, deploymentHold, default);
                Assert.NotNull(queued);
                var resumed = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
                Assert.Equal(queued.RecordId, resumed!.Delivery?.RecordId);
                var outbox = new SqlOutboxStore(factory, deploymentValidationHold: deploymentHold, sourceAdmission: admission);
                var fencedOutbox = new SqlOutboxStore(factory, deploymentValidationHold: deploymentHold, sourceAdmission: admission)
                {
                    AfterClaimRead = async token => await File.WriteAllTextAsync(holdPath, "\"test-activation\"", token)
                };
                const string owner = "test-visio-retry";
                var duration = TimeSpan.FromMinutes(1);
                Assert.Null(await fencedOutbox.ClaimScheduledVisioAsync(resumed, owner, DateTimeOffset.UtcNow, duration, default));
                var stillQueued = await setupRetry.OutboxMessages.AsNoTracking().SingleAsync(row => row.Id == resumed.Delivery!.DispatchId);
                Assert.Null(stillQueued.LeaseOwner);
                Assert.Equal(0, stillQueued.LeaseGeneration);
                File.Delete(holdPath);

                var dispatch = await outbox.ClaimScheduledVisioAsync(resumed, owner, DateTimeOffset.UtcNow, duration, default);
                Assert.NotNull(dispatch);
                var gatedJobStore = new SqlJobClaimStore(factory, new HoldOnSecondObservation(deploymentHold,
                    () => File.WriteAllText(holdPath, "\"test-activation\"")), admission);
                Assert.Null(await gatedJobStore.ClaimScheduledVisioAsync(resumed, dispatch, owner, DateTimeOffset.UtcNow, duration, default));
                var stillUnclaimed = await setupRetry.Jobs.AsNoTracking().SingleAsync(row => row.Id == resumed.Delivery!.JobId);
                Assert.Null(stillUnclaimed.LeaseOwner);
                Assert.Equal(0, stillUnclaimed.LeaseGeneration);
                Assert.True(await outbox.TryReleaseAsync(dispatch, DateTimeOffset.UtcNow, default));
                Assert.Equal(("deployment-validation-held", false), await VisioDocumentPipelineRunner.ExecuteScheduledAsync(
                    resumed, factory, reader, extractor, TextWriter.Null, default, physicalRoot, admission, deploymentHold));
                Assert.True(VisioDocumentCommand.TryReadRequest(args[..7], out var ordinaryRequest));
                using var heldOutput = new StringWriter();
                Assert.Equal(1, await VisioDocumentCommand.ExecuteAsync(ordinaryRequest, factory, reader, extractor,
                    heldOutput, default, physicalRoot, deploymentHold));
                Assert.Contains("deployment-validation-held", heldOutput.ToString(), StringComparison.Ordinal);
                Assert.False(await setupRetry.OutboxMessages.AnyAsync(row => row.Id == dispatch.DispatchMessageId.Value &&
                    (row.LeaseOwner != null || row.DispatchedAtUtc != null)));
                File.Delete(holdPath);
                var scheduled = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
                Assert.Equal(queued.RecordId, scheduled!.Delivery?.RecordId);
                var result = await VisioDocumentPipelineRunner.ExecuteScheduledAsync(scheduled, factory, reader, extractor,
                    TextWriter.Null, default, physicalRoot, admission, deploymentHold);
                Assert.Equal("visio-extracted", result.Outcome);
            }
            else
                Assert.Equal(1, await RunAsync());

            await using var check = await factory.CreateDbContextAsync();
            var originalJob = await check.Jobs.SingleAsync(row => row.Id == failedJob.Id);
            var originalDelivery = await check.OutboxMessages.SingleAsync(row => row.Id == oldDelivery.Id);
            Assert.Equal((int)PublicJobState.Failed, originalJob.PublicState);
            Assert.Equal(failedJob.Reason, originalJob.Reason);
            if (scenario != "cleanup-unproven") Assert.Equal(failedJob.RowVersion, originalJob.RowVersion);
            if (scenario != "leased-delivery") Assert.Equal(oldDelivery.RowVersion, originalDelivery.RowVersion);
            Assert.Equal(oldDelivery.DispatchedAtUtc, originalDelivery.DispatchedAtUtc);
            Assert.Null(originalDelivery.CompletedArtifactId);

            var records = await check.PipelineRecords.OrderBy(row => row.Revision).ToArrayAsync();
            if (!shouldExtract)
            {
                Assert.Single(records);
                Assert.False(records[0].IsDeleted);
                Assert.Empty(await check.Artifacts.ToListAsync());
                return;
            }
            Assert.Equal(2, records.Length);
            Assert.True(records[0].IsDeleted);
            Assert.NotNull(records[0].CheckpointSupersededAtUtc);
            var current = records[1];
            Assert.Equal(records[0].Id, current.ParentRevisionRecordId);
            Assert.Equal(records[0].RootLineageRecordId, current.RootLineageRecordId);
            Assert.Equal(records[0].SourceRevisionId, current.SourceRevisionId);
            Assert.Equal((int)PipelineStage.Normalise, current.CurrentStage);
            Assert.Equal(current.Id, (await check.SourceActivities.SingleAsync(row => row.Id == selected.ActivityId)).ResultingPipelineRecordId);
            Assert.Equal(current.Id, (await check.Artifacts.SingleAsync()).PipelineRecordId);
            Assert.Single(await check.AuditEvents.Where(row => row.EventType == "pipeline.visio_terminal_retry_queued").ToListAsync());
            Assert.Equal(1, await RunAsync());
        }
        finally
        {
            Directory.Delete(physicalRoot, recursive: true);
            if (Directory.Exists(oldRoot)) Directory.Delete(oldRoot, recursive: true);
        }
    }

    private sealed class HoldOnSecondObservation(IDeploymentValidationHold hold, Action activate) : IDeploymentValidationHold
    {
        private int _observations;
        public bool IsHeld
        {
            get
            {
                if (Interlocked.Increment(ref _observations) == 2) activate();
                return hold.IsHeld;
            }
        }

        public ValueTask WaitUntilReleasedAsync(CancellationToken cancellationToken) => hold.WaitUntilReleasedAsync(cancellationToken);
    }
}
