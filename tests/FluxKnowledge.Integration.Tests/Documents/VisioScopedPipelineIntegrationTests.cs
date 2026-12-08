using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Documents;
using FluxKnowledge.Application.Pipeline;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Application.Workers;
using FluxKnowledge.Cli.Commands;
using FluxKnowledge.Integrations.Documents;
using FluxKnowledge.Integrations.Files;
using FluxKnowledge.Domain.Jobs;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using FluxKnowledge.Infrastructure.SqlServer.Workers;
using FluxKnowledge.Integration.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Data.Common;
using System.Text.Json;
using Xunit;

namespace FluxKnowledge.Integration.Tests.Documents;

[Collection("interactive-visio")]
public sealed partial class VisioScopedPipelineIntegrationTests(NativeSqlServerFixture fixture)
    : IClassFixture<NativeSqlServerFixture>, IAsyncLifetime
{
    private const string Fingerprint = "phase-6-vsdx-retained-visio-v2";
    private static readonly Guid CapabilityId = new("93a2ce7d-a168-4d3e-a40e-5c51c991d786");
    private static readonly Guid LegacyCapabilityId = new("d1e7dab3-b486-462f-bf59-64122f674e0d");
    public async Task InitializeAsync()
    {
        await SqlTestData.ClearPhase3SourceDataAsync(fixture);
        await using var context = await SqlTestData.CreateFactory(fixture).CreateDbContextAsync();
        await context.SourceCapabilities.Where(row => row.Id == CapabilityId).ExecuteDeleteAsync();
    }
    public Task DisposeAsync() => Task.CompletedTask;

    [NativeSqlServerFact]
    public async Task Actual_interactive_command_extracts_one_retained_document_and_replay_is_idempotent()
    {
        if (Environment.GetEnvironmentVariable("FLUX_KB_RUN_ACTUAL_VISIO") != "1" || !OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "FluxKnowledge", "visio-cli-proof", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var inputPath = Path.Combine(root, "public.vsdx");
            await VisioActualComExtractorTests.CreatePublicFixtureAsync(inputPath);
            var bytes = await File.ReadAllBytesAsync(inputPath);
            var retainedRoot = Path.Combine(root, "retained");
            Directory.CreateDirectory(retainedRoot);
            using var store = new ContentAddressedSourceArtifactStore(retainedRoot);
            using var input = new MemoryStream(bytes, writable: false);
            var receipt = await store.PutStreamAsync(input, 16 * 1024 * 1024, default);
            var observations = new WindowsSourceObservationReader();
            var sourceConfiguration = SourceRootConfiguration.Create(root, "Native Visio fixture", recursive: true,
                followLinks: false, maximumFileBytes: 1024 * 1024);
            SourceFileObservation observed;
            using (var source = observations.Open(sourceConfiguration, "public.vsdx")) observed = source.Observation;
            var (request, predecessor) = await SeedAsync(RetainedProcessorBranchState.Blocked, root, observed, bytes);
            var factory = SqlTestData.CreateFactory(fixture);
            await using (var context = await factory.CreateDbContextAsync())
            {
                using var authority = PhysicalFileIdentity.OpenDirectoryLease(root);
                var configuration = await context.SourceRootConfigurations.SingleAsync();
                configuration.HealthEvidenceJson = System.Text.Json.JsonSerializer.Serialize(
                    new { physicalIdentity = new { authority.Identity.IdentityFingerprint } });
                var retained = await context.SourceArtifacts.SingleAsync(row => row.SourceRevisionId == request.SourceRevisionId.Value);
                retained.StoreRelativePath = receipt.StoreRelativePath;
                await context.SaveChangesAsync();
            }
            Assert.Equal(receipt.ContentSha256, request.ExpectedInputSha256);
            using var reader = new SqlRetainedSourceReader(factory, retainedRoot);
            using var lease = VisioExecutionLease.AcquireForTest(new VisioDocumentExtractor(), Path.Combine(root, "execution.lock"));
            using var output = new StringWriter();
            Assert.Equal(0, await VisioDocumentCommand.ExecuteAsync(request, factory, reader, lease, output, default, retainedRoot));
            await using var check = await factory.CreateDbContextAsync();
            var artifact = Assert.Single(await check.Artifacts.ToListAsync());
            Assert.Equal((int)PipelineStage.Extract, artifact.Stage);
            Assert.Contains("Public data: 42", artifact.SearchText, StringComparison.Ordinal);
            Assert.Contains("visio", artifact.DocumentMetadataJson, StringComparison.Ordinal);
            Assert.Equal(2, await check.SourceRevisions.CountAsync());
            Assert.Single(await check.PipelineRecords.ToListAsync());
            Assert.Equal(2, await check.Jobs.CountAsync()); // Completed Extract and queued Normalise.
            Assert.Equal((int)RetainedProcessorBranchState.Blocked,
                (await check.SourceProcessorBranches.SingleAsync(row => row.Id == predecessor)).State);
            output.GetStringBuilder().Clear();
            Assert.Equal(0, await VisioDocumentCommand.ExecuteAsync(request, factory, reader, lease, output, default, retainedRoot));
            Assert.Contains("visio-already-extracted", output.ToString(), StringComparison.Ordinal);
            Assert.Single(await check.Artifacts.ToListAsync());
            Assert.Equal(2, await check.Jobs.CountAsync());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [NativeSqlServerTheory]
    [InlineData(RetainedProcessorBranchState.Blocked)]
    [InlineData(RetainedProcessorBranchState.Completed)]
    public async Task Concurrent_exact_requests_create_one_successor_without_mutating_terminal_predecessor(
        RetainedProcessorBranchState terminalState)
    {
        var (request, predecessor) = await SeedAsync(terminalState);
        var store = new SqlRetainedProcessorBranchStore(SqlTestData.CreateFactory(fixture), TimeProvider.System, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(SqlTestData.CreateFactory(fixture)));
        var results = await Task.WhenAll(Enumerable.Range(0, 3)
            .Select(_ => store.RequestDocumentReprocessAsync(request, default).AsTask()));
        Assert.All(results, result => Assert.True(result.Accepted));
        Assert.Single(results.Select(result => result.SuccessorBranchId).Distinct());
        Assert.Single(results, result => result.Created);
        await using var check = await SqlTestData.CreateFactory(fixture).CreateDbContextAsync();
        Assert.Equal((int)terminalState, (await check.SourceProcessorBranches.SingleAsync(b => b.Id == predecessor)).State);
        Assert.Equal(2, await check.SourceProcessorBranches.CountAsync());
        Assert.Single(await check.SourceActivityRelations.ToListAsync());
        Assert.Null((await check.SourceRevisions.SingleAsync()).SuppressedAtUtc);
    }

    [NativeSqlServerFact]
    public async Task Blocked_structural_predecessor_with_legacy_pending_activity_and_finished_attempt_is_eligible()
    {
        var (request, predecessor) = await SeedAsync(RetainedProcessorBranchState.Blocked);
        var factory = SqlTestData.CreateFactory(fixture);
        await using (var setup = await factory.CreateDbContextAsync())
        {
            var branch = await setup.SourceProcessorBranches.SingleAsync(row => row.Id == predecessor);
            var activity = await setup.SourceActivities.SingleAsync(row => row.Id == branch.SourceActivityId);
            activity.State = (int)SourceActivityState.Pending;
            branch.LeaseGeneration = 1;
            setup.SourceProcessorAttempts.Add(new SourceProcessorAttemptEntity
            {
                Id = Guid.NewGuid(),
                BranchId = predecessor,
                LeaseGeneration = 1,
                StartedAtUtc = activity.CreatedAtUtc,
                FinishedAtUtc = activity.UpdatedAtUtc,
                OutcomeCode = "office-document-container-invalid"
            });
            await setup.SaveChangesAsync();
        }

        var result = await new SqlRetainedProcessorBranchStore(factory, TimeProvider.System, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory))
            .RequestDocumentReprocessAsync(request, default);

        Assert.True(result.Accepted);
        Assert.True(result.Created);
        Assert.NotNull(result.SuccessorBranchId);
        await using var check = await factory.CreateDbContextAsync();
        Assert.Equal((int)RetainedProcessorBranchState.Blocked,
            (await check.SourceProcessorBranches.SingleAsync(row => row.Id == predecessor)).State);
        Assert.Equal((int)SourceActivityState.Pending,
            (await check.SourceActivities.SingleAsync(row => row.Id ==
                check.SourceProcessorBranches.Single(branch => branch.Id == predecessor).SourceActivityId)).State);
    }

    [NativeSqlServerTheory]
    [InlineData("missing")]
    [InlineData("stale-generation")]
    [InlineData("unfinished")]
    [InlineData("wrong-outcome")]
    [InlineData("non-blocked")]
    public async Task Legacy_pending_activity_without_exact_terminal_attempt_is_ineligible(string scenario)
    {
        var predecessorState = scenario == "non-blocked"
            ? RetainedProcessorBranchState.Completed
            : RetainedProcessorBranchState.Blocked;
        var (request, predecessor) = await SeedAsync(predecessorState);
        var factory = SqlTestData.CreateFactory(fixture);
        await using (var setup = await factory.CreateDbContextAsync())
        {
            var branch = await setup.SourceProcessorBranches.SingleAsync(row => row.Id == predecessor);
            var activity = await setup.SourceActivities.SingleAsync(row => row.Id == branch.SourceActivityId);
            activity.State = (int)SourceActivityState.Pending;
            branch.LeaseGeneration = 2;
            if (scenario != "missing")
            {
                setup.SourceProcessorAttempts.Add(new SourceProcessorAttemptEntity
                {
                    Id = Guid.NewGuid(),
                    BranchId = predecessor,
                    LeaseGeneration = scenario == "stale-generation" ? 1 : 2,
                    StartedAtUtc = activity.CreatedAtUtc,
                    FinishedAtUtc = scenario == "unfinished" ? null : activity.UpdatedAtUtc,
                    OutcomeCode = scenario == "wrong-outcome" ? "archive-member-not-utf8" : "office-document-container-invalid"
                });
            }
            await setup.SaveChangesAsync();
        }

        var result = await new SqlRetainedProcessorBranchStore(factory, TimeProvider.System, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory))
            .RequestDocumentReprocessAsync(request, default);

        Assert.False(result.Accepted);
        Assert.False(result.Created);
        Assert.Null(result.SuccessorBranchId);
        await using var check = await factory.CreateDbContextAsync();
        Assert.Single(await check.SourceProcessorBranches.ToListAsync());
        Assert.Empty(await check.SourceActivityRelations.ToListAsync());
    }

    [NativeSqlServerTheory]
    [InlineData("visio-document-connection-invalid", true)]
    [InlineData("visio-document-extraction-failed", false)]
    public async Task Corrected_processor_accepts_only_the_exact_terminal_failed_Visio_pipeline(
        string failureReason,
        bool expectedAccepted)
    {
        const string correctedFingerprint = "phase-6-vsdx-retained-visio-v2";
        var (request, structuralBranchId) = await SeedAsync(RetainedProcessorBranchState.Blocked);
        var factory = SqlTestData.CreateFactory(fixture);
        var now = DateTimeOffset.UtcNow;
        var priorActivityId = Guid.NewGuid();
        var priorBranchId = Guid.NewGuid();
        var childRevisionId = Guid.NewGuid();
        var identityId = Guid.NewGuid();
        var recordId = Guid.NewGuid();
        await using (var setup = await factory.CreateDbContextAsync())
        {
            var original = await setup.SourceRevisions.SingleAsync();
            var structural = await setup.SourceProcessorBranches.SingleAsync(row => row.Id == structuralBranchId);
            setup.SourceActivities.Add(new SourceActivityEntity
            {
                Id = priorActivityId,
                SourceRevisionId = original.Id,
                ActivityKind = (int)SourceActivityKind.TextExtraction,
                ExecutionClass = (int)ExecutionClass.InProcess,
                ProcessorVersion = "phase-6-vsdx-visio-v1",
                InputFingerprint = request.ExpectedInputSha256,
                State = (int)SourceActivityState.Pending,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            setup.SourceProcessorBranches.Add(new SourceProcessorBranchEntity
            {
                Id = priorBranchId,
                SourceActivityId = priorActivityId,
                SourceRevisionId = original.Id,
                InputSha256 = request.ExpectedInputSha256,
                ProcessorVersion = "phase-6-vsdx-visio-v1",
                ProcessorFingerprint = "phase-6-vsdx-retained-visio-v1",
                State = (int)RetainedProcessorBranchState.Completed,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            setup.SourceActivityRelations.Add(new SourceActivityRelationEntity
            {
                Id = Guid.NewGuid(),
                PredecessorActivityId = structural.SourceActivityId,
                SuccessorActivityId = priorActivityId,
                RelationshipKind = "superseded-by-retained-processor",
                ReasonCode = "superseded-by-exact-document-reprocess-v1",
                CreatedAtUtc = now
            });
            setup.SourceRevisions.Add(new SourceRevisionEntity
            {
                Id = childRevisionId,
                SourceRootId = original.SourceRootId,
                StableSourceIdentity = "visio-v1-input",
                Revision = 1,
                ContentSha256 = request.ExpectedInputSha256,
                CanonicalPath = string.Empty,
                ParentSourceRevisionId = original.Id,
                Classification = DocumentProcessingInput.VisioClassification,
                Extension = ".vsdx",
                OriginKind = 2,
                ByteLength = original.ByteLength,
                DiscoveredAtUtc = now
            });
            setup.SourceProcessorBranchMembers.Add(new SourceProcessorBranchMemberEntity
            {
                Id = Guid.NewGuid(),
                BranchId = priorBranchId,
                MemberFingerprint = new string('c', 64),
                ChildSourceRevisionId = childRevisionId,
                Disposition = "completed",
                ByteLength = original.ByteLength,
                CreatedAtUtc = now
            });
            setup.SourceIdentities.Add(new SourceIdentityEntity
            {
                Id = identityId,
                SourceKind = "retained local source",
                StableKey = "visio-v1-input",
                CreatedAtUtc = now
            });
            setup.PipelineRecords.Add(new PipelineRecordEntity
            {
                Id = recordId,
                SourceIdentityId = identityId,
                SourceRevisionId = childRevisionId,
                Revision = 1,
                ContentHash = request.ExpectedInputSha256,
                RootLineageRecordId = recordId,
                CurrentStage = (int)PipelineStage.Extract,
                RegisteredAtUtc = now
            });
            setup.Jobs.Add(new JobEntity
            {
                Id = Guid.NewGuid(),
                PipelineRecordId = recordId,
                SourceRevision = 1,
                Stage = (int)PipelineStage.Extract,
                Operation = PipelineOperations.ExtractVisio,
                PublicState = (int)FluxKnowledge.Domain.Jobs.PublicJobState.Failed,
                DueAtUtc = now,
                Reason = failureReason
            });
            if (!await setup.SourceCapabilities.AnyAsync(row => row.Id == LegacyCapabilityId))
            {
                setup.SourceCapabilities.Add(new SourceCapabilityEntity
                {
                    Id = LegacyCapabilityId,
                    ProcessorKind = "document-vsdx-visio-extract",
                    ProcessorVersion = "phase-6-vsdx-visio-v1",
                    ProcessorFingerprint = "phase-6-vsdx-retained-visio-v1",
                    ExecutionClass = (int)ExecutionClass.InProcess,
                    OutputContract = "retained:document-vsdx-visio-extract",
                    IsRunnable = true,
                    RegisteredBy = "visio-test",
                    RegisteredAtUtc = now
                });
            }
            await setup.SaveChangesAsync();
        }

        var result = await new SqlRetainedProcessorBranchStore(factory, TimeProvider.System, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory))
            .RequestDocumentReprocessAsync(request with { ExpectedProcessorFingerprint = correctedFingerprint }, default);

        Assert.Equal(expectedAccepted, result.Accepted);
        Assert.Equal(expectedAccepted, result.Created);
        Assert.Equal(expectedAccepted, result.SuccessorBranchId is not null);
        await using var check = await factory.CreateDbContextAsync();
        Assert.Equal(expectedAccepted ? 3 : 2, await check.SourceProcessorBranches.CountAsync());
        Assert.Equal(expectedAccepted ? 2 : 1, await check.SourceActivityRelations.CountAsync());
        Assert.Equal((int)FluxKnowledge.Domain.Jobs.PublicJobState.Failed,
            (await check.Jobs.SingleAsync(row => row.PipelineRecordId == recordId)).PublicState);
        var legacy = await check.SourceCapabilities.SingleAsync(row => row.Id == LegacyCapabilityId);
        Assert.Equal("phase-6-vsdx-visio-v1", legacy.ProcessorVersion);
        Assert.Equal("phase-6-vsdx-retained-visio-v1", legacy.ProcessorFingerprint);
    }

    [NativeSqlServerFact]
    public async Task Scheduled_selection_skips_cancelled_unregistered_input_and_selects_a_later_pending_input()
    {
        var oldest = (await SeedAsync(RetainedProcessorBranchState.Blocked)).Request;
        var factory = SqlTestData.CreateFactory(fixture);
        var oldestBranch = await CompleteCurrentPreparationAsync(oldest, factory);
        await using (var context = await factory.CreateDbContextAsync())
        {
            var childId = await context.SourceProcessorBranchMembers
                .Where(member => member.BranchId == oldestBranch)
                .Select(member => member.ChildSourceActivityId).SingleAsync();
            await context.SourceActivities.Where(activity => activity.Id == childId)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(activity => activity.State, (int)SourceActivityState.CancelledSuperseded)
                    .SetProperty(activity => activity.Reason, "source-removed"));
        }
        var current = (await SeedAsync(RetainedProcessorBranchState.Blocked)).Request;
        await CompleteCurrentPreparationAsync(current, factory);

        var selected = await VisioDocumentPipelineRunner.ReadNextRequestAsync(factory, default);

        Assert.Equal(current.SourceRevisionId, selected?.SourceRevisionId);
    }

    [NativeSqlServerFact]
    public async Task Scheduled_selection_includes_matching_historical_record_with_no_activity_link()
    {
        var (request, _) = await SeedAsync(RetainedProcessorBranchState.Blocked);
        var factory = SqlTestData.CreateFactory(fixture);
        var branchId = await CompleteCurrentPreparationAsync(request, factory);
        var store = new SqlRetainedTextRegistrationStore(factory, TimeProvider.System,
            sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory));
        var recordId = await store.RegisterVisioBranchAsync(request, branchId, default);
        Assert.NotNull(recordId);
        await using (var context = await factory.CreateDbContextAsync())
        {
            await context.SourceActivities.Where(row => row.ResultingPipelineRecordId == recordId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ResultingPipelineRecordId, (Guid?)null)
                    .SetProperty(row => row.ResultingPipelineRecordRevision, (long?)null));
        }

        var selected = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);

        Assert.Equal(request.SourceRevisionId, selected?.Request.SourceRevisionId);
        Assert.False(selected!.IsLinked);
        Assert.Equal(recordId, selected.Delivery?.RecordId);
        var repaired = await store.RegisterScheduledVisioAsync(selected, default);
        Assert.Equal(recordId, repaired.Work?.Delivery?.RecordId);
        await using var check = await factory.CreateDbContextAsync();
        Assert.Single(await check.PipelineRecords.ToListAsync());
        Assert.Single(await check.Jobs.ToListAsync());
    }

    [NativeSqlServerFact]
    public async Task Scheduled_registration_refusal_preserves_an_exact_receipt_and_advances_after_restart()
        => await AssertScheduledRegistrationRefusalAdvancesAsync(null, null);

    [NativeSqlServerFact]
    public async Task Actual_scheduled_Visio_runner_extracts_the_next_item_after_a_registration_refusal()
    {
        if (Environment.GetEnvironmentVariable("FLUX_KB_RUN_ACTUAL_VISIO") != "1" || !OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "FluxKnowledge", "visio-scheduled-proof", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var input = Path.Combine(root, "public.vsdx");
            await VisioActualComExtractorTests.CreatePublicFixtureAsync(input);
            using var lease = VisioExecutionLease.AcquireForTest(new VisioDocumentExtractor(), Path.Combine(root, "execution.lock"));
            await AssertScheduledRegistrationRefusalAdvancesAsync(await File.ReadAllBytesAsync(input), lease);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private async Task AssertScheduledRegistrationRefusalAdvancesAsync(byte[]? nativeInput, IVisioDocumentExtractor? nativeExtractor)
    {
        var oldest = (await SeedAsync(RetainedProcessorBranchState.Blocked)).Request;
        var factory = SqlTestData.CreateFactory(fixture);
        await CompleteCurrentPreparationAsync(oldest, factory);
        var next = (await SeedAsync(RetainedProcessorBranchState.Blocked, retainedBytes: nativeInput)).Request;
        await CompleteCurrentPreparationAsync(next, factory, nativeInput);
        var rejected = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
        Assert.Equal(oldest.SourceRevisionId, rejected?.Request.SourceRevisionId);
        await using (var context = await factory.CreateDbContextAsync())
            await context.SourceArtifacts.Where(row => row.SourceRevisionId == rejected!.InputId).ExecuteDeleteAsync();

        var attempt = await VisioDocumentPipelineRunner.ExecuteScheduledAsync(rejected!, factory, new PreparedVisioReader(oldest.ExpectedInputSha256),
            new UnavailableVisioExtractor(), TextWriter.Null, default, ".", new FixtureSourceAdmission(factory));

        Assert.Equal(("visio-retained-artifact-binding-invalid", true), attempt);
        var restarted = SqlTestData.CreateFactory(fixture);
        var selected = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(restarted, [], default);
        Assert.Equal(next.SourceRevisionId, selected?.Request.SourceRevisionId);
        await using var check = await restarted.CreateDbContextAsync();
        var refusal = await check.AuditEvents.SingleAsync(row => row.EventType == "desktop_companion.visio_item_refused");
        using var evidence = System.Text.Json.JsonDocument.Parse(refusal.DetailsJson);
        Assert.Equal(rejected!.MemberId, evidence.RootElement.GetProperty("MemberId").GetGuid());
        Assert.Equal(rejected.ActivityId, evidence.RootElement.GetProperty("ActivityId").GetGuid());
        Assert.Equal("attention", evidence.RootElement.GetProperty("disposition").GetString());
        Assert.Empty(await check.PipelineRecords.ToListAsync());

        var extractor = nativeExtractor ?? new PreparedVisioExtractor();
        var extracted = await VisioDocumentPipelineRunner.ExecuteScheduledAsync(selected!, restarted,
            new PreparedVisioReader(next.ExpectedInputSha256, nativeInput), extractor, TextWriter.Null, default, ".", new FixtureSourceAdmission(restarted));

        Assert.Equal(("visio-extracted", false), extracted);
        var text = (await check.Artifacts.SingleAsync()).SearchText;
        if (extractor is PreparedVisioExtractor prepared)
        {
            Assert.Equal(1, prepared.Calls);
            Assert.Equal("Prepared Visio text", text);
        }
        else Assert.Contains("Public data: 42", text, StringComparison.Ordinal);
        Assert.True(await check.Jobs.AnyAsync(job => job.Operation == PipelineOperations.NormaliseText));
    }

    [NativeSqlServerFact]
    public async Task Scheduled_result_after_root_configuration_changes_is_discarded_and_queue_can_continue()
    {
        var oldest = (await SeedAsync(RetainedProcessorBranchState.Blocked)).Request;
        var factory = SqlTestData.CreateFactory(fixture);
        await CompleteCurrentPreparationAsync(oldest, factory);
        var next = (await SeedAsync(RetainedProcessorBranchState.Blocked)).Request;
        await CompleteCurrentPreparationAsync(next, factory);
        var selected = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
        Assert.Equal(oldest.SourceRevisionId, selected?.Request.SourceRevisionId);
        var admission = new SourceWorkAdmission();
        admission.Admit(selected!.RootId, selected.RootConfigurationRevision);
        var extractor = new RootChangingVisioExtractor(factory, selected.RootId);

        var result = await VisioDocumentPipelineRunner.ExecuteScheduledAsync(selected, factory,
            new PreparedVisioReader(oldest.ExpectedInputSha256), extractor, TextWriter.Null, default, ".", admission);

        Assert.Equal(("visio-source-binding-changed", true), result);
        await using var check = await factory.CreateDbContextAsync();
        Assert.Empty(await check.Artifacts.ToListAsync());
        var job = Assert.Single(await check.Jobs.ToListAsync());
        Assert.Equal((int)FluxKnowledge.Domain.Jobs.PublicJobState.WorkerQueued, job.PublicState);
        Assert.Equal("source-work-deferred", job.Reason);
        Assert.Null(job.LeaseOwner);
        var dispatch = Assert.Single(await check.OutboxMessages.ToListAsync());
        Assert.Null(dispatch.LeaseOwner);
        Assert.Null(dispatch.DispatchedAtUtc);
        var evidence = Assert.Single(await check.AuditEvents.Where(row => row.EventType == "desktop_companion.visio_item_refused").ToListAsync());
        using var receipt = System.Text.Json.JsonDocument.Parse(evidence.DetailsJson);
        Assert.Equal("stale", receipt.RootElement.GetProperty("disposition").GetString());
        Assert.Equal(job.Id, receipt.RootElement.GetProperty("jobId").GetGuid());
        var following = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
        Assert.Equal(next.SourceRevisionId, following?.Request.SourceRevisionId);
    }

    [NativeSqlServerFact]
    public async Task Source_removed_during_native_extraction_retires_clean_exact_delivery_without_terminal_activity()
    {
        var (request, _) = await SeedAsync(RetainedProcessorBranchState.Blocked);
        var factory = SqlTestData.CreateFactory(fixture);
        await CompleteCurrentPreparationAsync(request, factory);
        var selected = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
        Assert.NotNull(selected);
        var admission = new FixtureSourceAdmission(factory);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));

        var outcome = await VisioDocumentPipelineRunner.ExecuteScheduledAsync(selected, factory,
            new PreparedVisioReader(request.ExpectedInputSha256), new SuppressingVisioExtractor(factory, request.SourceRevisionId.Value),
            TextWriter.Null, deadline.Token, ".", admission);

        Assert.Equal(("visio-source-binding-changed", true), outcome);
        await using var check = await factory.CreateDbContextAsync();
        var job = await check.Jobs.SingleAsync();
        var delivery = await check.OutboxMessages.SingleAsync();
        var activity = await check.SourceActivities.SingleAsync(row => row.Id == selected.ActivityId);
        Assert.Equal("source-removed", job.Reason);
        Assert.Null(job.LeaseOwner);
        Assert.Null(delivery.LeaseOwner);
        Assert.Null(delivery.DispatchedAtUtc);
        Assert.Equal((int)SourceActivityState.CancelledSuperseded, activity.State);
        Assert.Equal("source-removed", activity.Reason);
        Assert.Empty(await check.Artifacts.ToArrayAsync());
    }

    [NativeSqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scheduled_uncertain_cleanup_marks_only_the_exact_owned_execution(bool replaceOwner)
    {
        var (request, _) = await SeedAsync(RetainedProcessorBranchState.Blocked);
        var factory = SqlTestData.CreateFactory(fixture);
        await CompleteCurrentPreparationAsync(request, factory);
        var later = (await SeedAsync(RetainedProcessorBranchState.Blocked)).Request;
        await CompleteCurrentPreparationAsync(later, factory);
        var selected = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
        Assert.NotNull(selected);
        Assert.Equal(request.SourceRevisionId, selected.Request.SourceRevisionId);
        var admission = new FixtureSourceAdmission(factory);

        var outcome = await VisioDocumentPipelineRunner.ExecuteScheduledAsync(selected, factory,
            new PreparedVisioReader(request.ExpectedInputSha256), new UncertainVisioExtractor(factory, replaceOwner),
            TextWriter.Null, default, ".", admission);

        Assert.Equal(("visio-cleanup-unproven", false), outcome);
        await using var check = await factory.CreateDbContextAsync();
        var job = await check.Jobs.SingleAsync();
        var dispatch = await check.OutboxMessages.SingleAsync();
        Assert.Equal((int)PublicJobState.WorkerProcessing, job.PublicState);
        Assert.Equal(replaceOwner ? null : "visio-cleanup-unproven", job.Reason);
        Assert.Equal(replaceOwner ? "replacement-owner" : dispatch.LeaseOwner, job.LeaseOwner);
        Assert.NotNull(job.LeaseOwner);
        Assert.NotNull(dispatch.LeaseOwner);
        Assert.Null(dispatch.DispatchedAtUtc);
        Assert.Empty(await check.Artifacts.ToArrayAsync());
        var refusal = await check.AuditEvents.SingleAsync(row => row.EventType == "desktop_companion.visio_item_refused");
        using var receipt = JsonDocument.Parse(refusal.DetailsJson);
        Assert.Equal("visio-native-process-attach-failed", receipt.RootElement.GetProperty("nativeReasonCode").GetString());
        Assert.Equal(5, receipt.RootElement.GetProperty("nativeErrorCode").GetInt32());
        var next = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
        Assert.Equal(later.SourceRevisionId, next?.Request.SourceRevisionId);
    }

    [NativeSqlServerTheory]
    [InlineData("visio-private-input-cleanup-failed")]
    [InlineData("visio-private-input-preparation-failed")]
    public async Task Expired_Visio_with_uncertain_private_input_cannot_be_claimed_or_drained(string nativeReason)
    {
        var (request, _) = await SeedAsync(RetainedProcessorBranchState.Blocked);
        var factory = SqlTestData.CreateFactory(fixture);
        var branchId = await CompleteCurrentPreparationAsync(request, factory);
        var later = (await SeedAsync(RetainedProcessorBranchState.Blocked)).Request;
        await CompleteCurrentPreparationAsync(later, factory);
        var selected = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
        Assert.Equal(request.SourceRevisionId, selected?.Request.SourceRevisionId);
        var admission = new FixtureSourceAdmission(factory);
        await VisioDocumentPipelineRunner.ExecuteScheduledAsync(selected!, factory,
            new PreparedVisioReader(request.ExpectedInputSha256), new UncertainVisioExtractor(factory, false, nativeReason),
            TextWriter.Null, default, ".", admission);

        var now = DateTimeOffset.UtcNow;
        await using var check = await factory.CreateDbContextAsync();
        await check.Jobs.ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseExpiresAtUtc, now.AddMinutes(-1)));
        await check.OutboxMessages.ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseExpiresAtUtc, now.AddMinutes(-1)));
        await check.AuditEvents.Where(row => row.EventType == "desktop_companion.visio_item_refused")
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.OccurredAtUtc, now.AddMinutes(-5)));
        var job = await check.Jobs.SingleAsync();
        Assert.Equal(VisioScheduledClaimFence.PrivateInputProofRequired, job.ErrorDetails);
        Assert.Null(await new SqlOutboxStore(factory, sourceAdmission: admission)
            .ClaimVisioDocumentAsync(request, branchId, "probe", now, TimeSpan.FromMinutes(5), default));

        var following = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
        Assert.Equal(later.SourceRevisionId, following?.Request.SourceRevisionId);
        Assert.Null(await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [following!.ActivityId], default));

        await check.SourceRevisions.Where(row => row.Id == request.SourceRevisionId.Value)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.SuppressedAtUtc, now));
        Assert.Null(await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [following.ActivityId], default));
        Assert.False(await VisioDocumentPipelineRunner.TryRecoverExplicitAsync(request, factory, TextWriter.Null, default));
        await check.Entry(job).ReloadAsync();
        Assert.Equal((int)PublicJobState.WorkerProcessing, job.PublicState);
        Assert.NotNull(job.LeaseOwner);
        Assert.Null(await check.OutboxMessages.Select(row => row.DispatchedAtUtc).SingleAsync());
        Assert.Empty(await check.Artifacts.ToArrayAsync());
    }

    [NativeSqlServerTheory]
    [InlineData("completed")]
    [InlineData("interrupted")]
    [InlineData("lost-lease")]
    public async Task Visio_native_entry_is_prearmed_and_only_the_same_live_attempt_can_clear_it(string outcome)
    {
        var (request, _) = await SeedAsync(RetainedProcessorBranchState.Blocked);
        var factory = SqlTestData.CreateFactory(fixture);
        await CompleteCurrentPreparationAsync(request, factory);
        var later = (await SeedAsync(RetainedProcessorBranchState.Blocked)).Request;
        await CompleteCurrentPreparationAsync(later, factory);
        var selected = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
        var admission = new FixtureSourceAdmission(factory);
        var extractor = new ProbeVisioExtractor(async token =>
        {
            await using var context = await factory.CreateDbContextAsync(token);
            // This is the point where the native adapter may create its private input.
            Assert.Equal(VisioScheduledClaimFence.PrivateInputProofRequired, await context.Jobs.Select(row => row.ErrorDetails).SingleAsync(token));
            Assert.Null(await context.Jobs.Select(row => row.Reason).SingleAsync(token));
            if (outcome == "interrupted")
                throw new InvalidOperationException("synthetic-companion-crash");
            if (outcome == "lost-lease")
            {
                await context.OutboxMessages.ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseGeneration,
                    row => row.LeaseGeneration + 1), token);
            }
        });

        if (outcome == "interrupted")
        {
            var fault = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await VisioDocumentPipelineRunner.ExecuteScheduledAsync(selected!, factory, new PreparedVisioReader(request.ExpectedInputSha256),
                    extractor, TextWriter.Null, default, ".", admission));
            Assert.Equal("synthetic-companion-crash", fault.Message);
        }
        else
        {
            var result = await VisioDocumentPipelineRunner.ExecuteScheduledAsync(selected!, factory, new PreparedVisioReader(request.ExpectedInputSha256),
                extractor, TextWriter.Null, default, ".", admission);
            Assert.Equal((outcome == "completed" ? "visio-extracted" : "visio-cleanup-unproven", false), result);
        }

        await using var check = await factory.CreateDbContextAsync();
        var job = await check.Jobs.SingleAsync(row => row.Operation == PipelineOperations.ExtractVisio);
        if (outcome == "completed")
        {
            Assert.Null(job.ErrorDetails);
            Assert.Equal((int)PublicJobState.Completed, job.PublicState);
            Assert.NotNull(await check.Artifacts.SingleAsync());
            return;
        }

        Assert.Equal(VisioScheduledClaimFence.PrivateInputProofRequired, job.ErrorDetails);
        Assert.Equal((int)PublicJobState.WorkerProcessing, job.PublicState);
        Assert.Empty(await check.Artifacts.ToArrayAsync());
        var now = DateTimeOffset.UtcNow;
        await check.Jobs.ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseExpiresAtUtc, now.AddMinutes(-1)));
        await check.OutboxMessages.ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseExpiresAtUtc, now.AddMinutes(-1)));
        await check.AuditEvents.Where(row => row.EventType == "desktop_companion.visio_item_refused")
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.OccurredAtUtc, now.AddMinutes(-5)));
        var restarted = SqlTestData.CreateFactory(fixture);
        var next = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(restarted, [], default);
        Assert.Equal(later.SourceRevisionId, next?.Request.SourceRevisionId);
        Assert.Null(await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(restarted, [next!.ActivityId], default));
        await check.SourceRevisions.Where(row => row.Id == request.SourceRevisionId.Value)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.SuppressedAtUtc, now));
        Assert.False(await VisioDocumentPipelineRunner.TryRecoverExplicitAsync(request, restarted, TextWriter.Null, default));
        Assert.Null(await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(restarted, [next.ActivityId], default));
    }

    private sealed class ProbeVisioExtractor(Func<CancellationToken, Task> onEntry) : IVisioDocumentExtractor
    {
        public string? GetUnavailableReason() => null;

        public async ValueTask<VisioDocumentResult> ExtractAsync(RetainedSourceBytes retained, CancellationToken cancellationToken)
        {
            await onEntry(cancellationToken);
            return await new PreparedVisioExtractor().ExtractAsync(retained, cancellationToken);
        }
    }

    [NativeSqlServerTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Visio_hold_change_refuses_when_a_dispatch_lock_outlasts_the_lease(bool blockArm)
    {
        var (request, _) = await SeedAsync(RetainedProcessorBranchState.Blocked);
        var factory = SqlTestData.CreateFactory(fixture);
        await CompleteCurrentPreparationAsync(request, factory);
        var selected = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
        Assert.NotNull(selected);
        var enteredNative = false;
        var release = Task.CompletedTask;
        var reader = new VisioReadProbe(request.ExpectedInputSha256, blockArm ? HoldDispatchPastExpiryAsync : null);
        var extractor = new ProbeVisioExtractor(async token =>
        {
            enteredNative = true;
            if (!blockArm) await HoldDispatchPastExpiryAsync(token);
        });

        try
        {
            var outcome = await VisioDocumentPipelineRunner.ExecuteScheduledAsync(selected, factory, reader, extractor,
                TextWriter.Null, default, ".", new FixtureSourceAdmission(factory));
            Assert.Equal(("visio-cleanup-unproven", false), outcome);
        }
        finally { await release; }

        Assert.Equal(!blockArm, enteredNative);
        await using var verification = await factory.CreateDbContextAsync();
        var job = await verification.Jobs.SingleAsync();
        Assert.Equal(blockArm ? null : VisioScheduledClaimFence.PrivateInputProofRequired, job.ErrorDetails);
        Assert.Empty(await verification.Artifacts.ToArrayAsync());
        Assert.Null(await verification.OutboxMessages.Select(row => row.DispatchedAtUtc).SingleAsync());

        async Task HoldDispatchPastExpiryAsync(CancellationToken token)
        {
            var context = await factory.CreateDbContextAsync(token);
            var transaction = await context.Database.BeginTransactionAsync(token);
            try
            {
                var expire = DateTimeOffset.UtcNow.AddSeconds(1);
                await context.OutboxMessages.ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseExpiresAtUtc, expire), token);
            }
            catch
            {
                await transaction.DisposeAsync();
                await context.DisposeAsync();
                throw;
            }
            release = ReleaseAsync();

            async Task ReleaseAsync()
            {
                await using (context)
                await using (transaction)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(1500), CancellationToken.None);
                    await transaction.CommitAsync(CancellationToken.None);
                }
            }
        }
    }

    private sealed class VisioReadProbe(string hash, Func<CancellationToken, Task>? beforeRead) : IRetainedSourceReader
    {
        public async ValueTask<RetainedSourceBytes> ReadBytesAsync(SourceRevisionId id, CancellationToken cancellationToken)
        {
            if (beforeRead is not null) await beforeRead(cancellationToken);
            return await new PreparedVisioReader(hash).ReadBytesAsync(id, cancellationToken);
        }

        public ValueTask<Utf8FileSource> ReadUtf8Async(SourceRevisionId id, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Visio must use the retained byte input.");
    }

    private sealed class UncertainVisioExtractor(IDbContextFactory<FluxKnowledgeDbContext> factory, bool replaceOwner,
        string nativeReason = "visio-native-process-attach-failed")
        : IVisioDocumentExtractor
    {
        public string? GetUnavailableReason() => null;

        public async ValueTask<VisioDocumentResult> ExtractAsync(RetainedSourceBytes retained, CancellationToken cancellationToken)
        {
            if (replaceOwner)
            {
                await using var context = await factory.CreateDbContextAsync(cancellationToken);
                await context.Jobs.ExecuteUpdateAsync(set => set.SetProperty(job => job.LeaseOwner, "replacement-owner")
                    .SetProperty(job => job.LeaseGeneration, job => job.LeaseGeneration + 1), cancellationToken);
                await context.OutboxMessages.ExecuteUpdateAsync(set => set.SetProperty(dispatch => dispatch.LeaseOwner, "replacement-owner")
                    .SetProperty(dispatch => dispatch.LeaseGeneration, dispatch => dispatch.LeaseGeneration + 1), cancellationToken);
            }
            throw new RetainedProcessorException("visio-cleanup-unproven",
                innerException: new RetainedProcessorException(nativeReason,
                    innerException: new System.ComponentModel.Win32Exception(5)));
        }
    }

    [NativeSqlServerTheory]
    [InlineData("unchanged", "visio-document-extraction-failed", false, true)]
    [InlineData("suppressed", "source-removed", true, false)]
    [InlineData("configuration", "visio-source-binding-changed", true, false)]
    [InlineData("successful-but-rebound", "visio-source-binding-changed", true, false)]
    [InlineData("existing-session", "visio-existing-session-refused", false, false)]
    public async Task Scheduled_clean_Visio_failure_is_settled_against_its_current_owner(
        string condition, string outcomeCode, bool continueQueue, bool acknowledged)
    {
        var (request, _) = await SeedAsync(RetainedProcessorBranchState.Blocked);
        var factory = SqlTestData.CreateFactory(fixture);
        await CompleteCurrentPreparationAsync(request, factory);
        var selected = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
        Assert.NotNull(selected);
        var admission = new SourceWorkAdmission();
        admission.Admit(selected.RootId, selected.RootConfigurationRevision);
        var extractor = new CleanFailingVisioExtractor(factory, selected, condition);

        var result = await VisioDocumentPipelineRunner.ExecuteScheduledAsync(selected, factory,
            new PreparedVisioReader(request.ExpectedInputSha256), extractor, TextWriter.Null, default, ".", admission);

        Assert.Equal((outcomeCode, continueQueue), result);
        await using var check = await factory.CreateDbContextAsync();
        var job = Assert.Single(await check.Jobs.ToListAsync());
        var dispatch = Assert.Single(await check.OutboxMessages.ToListAsync());
        var activity = await check.SourceActivities.SingleAsync(row => row.Id == selected.ActivityId);
        var deferred = condition is "configuration" or "successful-but-rebound" or "existing-session";
        Assert.Equal(deferred ? (int)FluxKnowledge.Domain.Jobs.PublicJobState.WorkerQueued :
            (int)FluxKnowledge.Domain.Jobs.PublicJobState.Failed, job.PublicState);
        Assert.Equal(deferred ? "source-work-deferred" : outcomeCode, job.Reason);
        Assert.Equal(acknowledged, dispatch.DispatchedAtUtc is not null);
        Assert.Null(job.LeaseOwner);
        Assert.Null(dispatch.LeaseOwner);
        Assert.Equal(condition == "suppressed" ? (int)SourceActivityState.CancelledSuperseded :
            deferred ? (int)SourceActivityState.Running : (int)SourceActivityState.FailedTerminal, activity.State);
        Assert.Empty(await check.Artifacts.ToListAsync());
        if (deferred)
        {
            Assert.True(job.DueAtUtc > DateTimeOffset.UtcNow);
            Assert.Equal(job.DueAtUtc, dispatch.DueAtUtc);
        }
    }

    private sealed class CleanFailingVisioExtractor(IDbContextFactory<FluxKnowledgeDbContext> factory, VisioScheduledWork selected,
        string condition) : IVisioDocumentExtractor
    {
        public string? GetUnavailableReason() => null;

        public async ValueTask<VisioDocumentResult> ExtractAsync(RetainedSourceBytes retained, CancellationToken cancellationToken)
        {
            await using var context = await factory.CreateDbContextAsync(cancellationToken);
            if (condition == "suppressed")
                await context.SourceRevisions.Where(row => row.Id == selected.Request.SourceRevisionId.Value)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.SuppressedAtUtc, DateTimeOffset.UtcNow), cancellationToken);
            if (condition == "configuration")
                await context.SourceRootConfigurations.Where(row => row.Id == selected.RootId)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.ConfigurationRevision, row => row.ConfigurationRevision + 1), cancellationToken);
            if (condition == "successful-but-rebound")
            {
                await context.SourceProcessorBranches.Where(row => row.Id == selected.BranchId)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseGeneration, row => row.LeaseGeneration + 1), cancellationToken);
                return await new PreparedVisioExtractor().ExtractAsync(retained, cancellationToken);
            }
            throw new RetainedProcessorException(condition == "existing-session" ? "visio-existing-session-refused" :
                "visio-document-extraction-failed");
        }
    }

    private sealed class SuppressingVisioExtractor(IDbContextFactory<FluxKnowledgeDbContext> factory, Guid owner) : IVisioDocumentExtractor
    {
        public string? GetUnavailableReason() => null;

        public async ValueTask<VisioDocumentResult> ExtractAsync(RetainedSourceBytes retained, CancellationToken cancellationToken)
        {
            await using var update = await factory.CreateDbContextAsync(cancellationToken);
            await update.SourceRevisions.Where(row => row.Id == owner).ExecuteUpdateAsync(
                set => set.SetProperty(row => row.SuppressedAtUtc, DateTimeOffset.UtcNow), cancellationToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Expected monitor to cancel the withdrawn input.");
        }
    }

    [NativeSqlServerTheory]
    [InlineData(false, "visio-retained-artifact-binding-invalid")]
    [InlineData(true, "visio-input-size-unsupported")]
    public async Task Persistent_Visio_attention_is_stable_until_the_retained_input_changes(bool oversized, string reason)
    {
        var (request, _) = await SeedAsync(RetainedProcessorBranchState.Blocked);
        var factory = SqlTestData.CreateFactory(fixture);
        await CompleteCurrentPreparationAsync(request, factory);
        var selected = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
        Assert.NotNull(selected);
        await using var context = await factory.CreateDbContextAsync();
        var artifact = await context.SourceArtifacts.AsNoTracking().SingleAsync(row => row.SourceRevisionId == selected.InputId);
        var revisions = context.SourceRevisions.Where(row => row.Id == selected.InputId);
        var artifacts = context.SourceArtifacts.Where(row => row.Id == artifact.Id);
        if (oversized)
        {
            const long bytes = 128L * 1024 * 1024 + 1;
            await revisions.ExecuteUpdateAsync(set => set.SetProperty(row => row.ByteLength, bytes));
            await artifacts.ExecuteUpdateAsync(set => set.SetProperty(row => row.ByteLength, bytes));
        }
        else
        {
            await artifacts.ExecuteUpdateAsync(set => set.SetProperty(row => row.StoreRelativePath, "removal-incomplete.bin"));
        }
        var admission = new FixtureSourceAdmission(factory);
        ValueTask<VisioScheduledWork?> ReadCandidateAsync() =>
            VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
        Task<(string Outcome, bool Continue)> ExecuteAsync() =>
            VisioDocumentPipelineRunner.ExecuteScheduledAsync(selected, factory, new PreparedVisioReader(request.ExpectedInputSha256),
                new UnavailableVisioExtractor(), TextWriter.Null, default, ".", admission);

        Assert.All(await Task.WhenAll(ExecuteAsync(), ExecuteAsync()),
            attempt => Assert.Equal((reason, true), attempt));
        var receipts = context.AuditEvents.Where(row => row.EventType == "desktop_companion.visio_item_refused");
        Assert.Equal(1, await receipts.CountAsync());
        await receipts.ExecuteUpdateAsync(set => set.SetProperty(row => row.OccurredAtUtc, DateTimeOffset.UtcNow.AddMinutes(-10)));
        Assert.Null(await ReadCandidateAsync());
        Assert.Equal((reason, true), await ExecuteAsync());
        Assert.Equal(1, await receipts.CountAsync());

        if (oversized)
        {
            await revisions.ExecuteUpdateAsync(set => set.SetProperty(row => row.ByteLength, artifact.ByteLength));
            await artifacts.ExecuteUpdateAsync(set => set.SetProperty(row => row.ByteLength, artifact.ByteLength));
        }
        else
        {
            await artifacts.ExecuteUpdateAsync(set => set.SetProperty(row => row.StoreRelativePath, artifact.StoreRelativePath));
        }

        var repaired = await ReadCandidateAsync();
        Assert.Equal(selected.ActivityId, repaired?.ActivityId);
        Assert.Equal(selected.ActivityGeneration, repaired!.ActivityGeneration);
    }

    private sealed class RootChangingVisioExtractor(IDbContextFactory<FluxKnowledgeDbContext> factory, Guid rootId) : IVisioDocumentExtractor
    {
        public string? GetUnavailableReason() => null;

        public async ValueTask<VisioDocumentResult> ExtractAsync(RetainedSourceBytes retained, CancellationToken cancellationToken)
        {
            await using var context = await factory.CreateDbContextAsync(cancellationToken);
            await context.SourceRootConfigurations.Where(row => row.Id == rootId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ConfigurationRevision, row => row.ConfigurationRevision + 1),
                    cancellationToken);
            return await new PreparedVisioExtractor().ExtractAsync(retained, cancellationToken);
        }
    }

    [NativeSqlServerFact]
    public async Task Unknown_Visio_registration_refusal_can_retry_after_its_cooldown()
    {
        var (request, _) = await SeedAsync(RetainedProcessorBranchState.Blocked);
        var factory = SqlTestData.CreateFactory(fixture);
        await CompleteCurrentPreparationAsync(request, factory);
        var selected = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
        Assert.NotNull(selected);

        var result = await VisioDocumentPipelineRunner.ExecuteScheduledAsync(selected, factory,
            new PreparedVisioReader(request.ExpectedInputSha256), new UnavailableVisioExtractor(), TextWriter.Null,
            default, ".", SourceWorkAdmission.Closed);

        Assert.Equal(("visio-registration-deferred", true), result);
        Assert.Null(await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default));
        await using var context = await factory.CreateDbContextAsync();
        await context.AuditEvents.Where(row => row.EventType == "desktop_companion.visio_item_refused")
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.OccurredAtUtc, DateTimeOffset.UtcNow.AddMinutes(-10)));
        var retried = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
        Assert.Equal(selected.ActivityId, retried?.ActivityId);
    }

    [NativeSqlServerFact]
    public async Task Scheduled_worker_claim_refuses_activity_generation_changed_after_exact_dispatch_claim()
    {
        var (request, _) = await SeedAsync(RetainedProcessorBranchState.Blocked);
        var factory = SqlTestData.CreateFactory(fixture);
        await CompleteCurrentPreparationAsync(request, factory);
        var selected = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
        Assert.NotNull(selected);
        var admission = new FixtureSourceAdmission(factory);
        var registration = await new SqlRetainedTextRegistrationStore(factory, TimeProvider.System, sourceAdmission: admission)
            .RegisterScheduledVisioAsync(selected, default);
        Assert.NotNull(registration.Work);
        var now = DateTimeOffset.UtcNow;
        var lease = TimeSpan.FromMinutes(12);
        var outbox = new SqlOutboxStore(factory, sourceAdmission: admission);
        var dispatch = await outbox.ClaimScheduledVisioAsync(registration.Work, "desktop", now, lease, default);
        Assert.NotNull(dispatch);
        await using var check = await factory.CreateDbContextAsync();
        await check.SourceActivities.Where(row => row.Id == selected.ActivityId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, (int)SourceActivityState.CancelledSuperseded));

        var job = await new SqlJobClaimStore(factory, sourceAdmission: admission)
            .ClaimScheduledVisioAsync(registration.Work, dispatch, "desktop", now, lease, default);

        Assert.Null(job);
        Assert.True(await outbox.TryReleaseAsync(dispatch, now, default));
        Assert.Equal(0, (await check.Jobs.SingleAsync()).AttemptCount);
    }

    [NativeSqlServerTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Expired_removed_Visio_yields_on_a_stale_lease_or_retires_the_exact_delivery_for_return(bool changeLease)
    {
        var (request, _) = await SeedAsync(RetainedProcessorBranchState.Blocked);
        var factory = SqlTestData.CreateFactory(fixture);
        var admission = new FixtureSourceAdmission(factory);
        var branchId = await CompleteCurrentPreparationAsync(request, factory);
        await new SqlRetainedTextRegistrationStore(factory, TimeProvider.System, sourceAdmission: admission)
            .RegisterVisioBranchAsync(request, branchId, default);
        var now = DateTimeOffset.UtcNow.AddSeconds(1);
        var dispatch = await new SqlOutboxStore(factory, sourceAdmission: admission)
            .ClaimVisioDocumentAsync(request, branchId, "previous", now, TimeSpan.FromMinutes(12), default);
        Assert.NotNull(dispatch);
        var job = await new SqlJobClaimStore(factory, sourceAdmission: admission)
            .ClaimForDispatchAsync(dispatch, "previous", now, TimeSpan.FromMinutes(12), default);
        Assert.NotNull(job);
        await using var check = await factory.CreateDbContextAsync();
        var expired = now.AddMinutes(-1);
        await check.SourceRevisions.Where(row => row.Id == request.SourceRevisionId.Value)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.SuppressedAtUtc, expired));
        await check.Jobs.ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseExpiresAtUtc, expired));
        await check.OutboxMessages.ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseExpiresAtUtc, expired));
        var selected = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(factory, [], default);
        Assert.NotNull(selected);
        Assert.True(selected.DrainExpired);
        var raceFactory = new VisioRaceFactory(fixture.ConnectionString, new BeforeDrainTransaction(async () =>
        {
            if (!changeLease) return;
            await using var update = await factory.CreateDbContextAsync();
            await update.OutboxMessages.Where(row => row.Id == dispatch.DispatchMessageId.Value)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseGeneration, row => row.LeaseGeneration + 1));
        }));
        var root = Directory.GetCurrentDirectory();
        using var reader = new SqlRetainedSourceReader(factory, root);

        var result = await VisioDocumentPipelineRunner.ExecuteScheduledAsync(selected, raceFactory, reader,
            new UnavailableVisioExtractor(), TextWriter.Null, default, root);

        Assert.Equal(changeLease ? ("visio-drain-binding-changed", true) : ("visio-expired-execution-cleaned", false), result);
        var finalJob = await check.Jobs.SingleAsync(row => row.Id == job.JobId.Value);
        Assert.Equal((int)(changeLease ? FluxKnowledge.Domain.Jobs.PublicJobState.WorkerProcessing :
            FluxKnowledge.Domain.Jobs.PublicJobState.Failed), finalJob.PublicState);
        if (!changeLease)
        {
            Assert.Equal("source-removed", finalJob.Reason);
            Assert.Null(finalJob.LeaseOwner);
            var child = await check.SourceActivities.SingleAsync(row => row.Id == selected.ActivityId);
            Assert.Equal((int)SourceActivityState.CancelledSuperseded, child.State);
            Assert.Equal("source-removed", child.Reason);
            Assert.True(await check.AuditEvents.AnyAsync(row => row.EventType == "pipeline.removed_visio_claim_drained"));
        }
        Assert.Null((await check.OutboxMessages.SingleAsync(row => row.Id == dispatch.DispatchMessageId.Value)).DispatchedAtUtc);
    }

    private sealed class BeforeDrainTransaction(Func<Task> action) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            await action();
            return result;
        }
    }

    private sealed class VisioRaceFactory(string connection, IInterceptor interceptor) : IDbContextFactory<FluxKnowledgeDbContext>
    {
        public FluxKnowledgeDbContext CreateDbContext() => new(new DbContextOptionsBuilder<FluxKnowledgeDbContext>()
            .UseSqlServer(connection).AddInterceptors(interceptor).Options);
    }

    [NativeSqlServerFact]
    public async Task Expired_paused_execution_recovers_only_after_previous_whole_command_lease_releases()
    {
        if (Environment.GetEnvironmentVariable("FLUX_KB_RUN_ACTUAL_VISIO") != "1" || !OperatingSystem.IsWindows()) return;
        var (request, _) = await SeedAsync(RetainedProcessorBranchState.Blocked);
        var factory = SqlTestData.CreateFactory(fixture);
        var branches = new SqlRetainedProcessorBranchStore(factory, TimeProvider.System, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory));
        var branchId = (await branches.RequestDocumentReprocessAsync(request, default)).SuccessorBranchId!.Value;
        var claim = (await branches.ClaimDocumentBranchAsync(branchId, request.SourceRevisionId,
            request.ExpectedInputSha256, request.ExpectedProcessorFingerprint, "desktop", default))!;
        var child = DocumentProcessingInput.CreateVisioChild(claim,
            new RetainedSourceBytes(request.SourceRevisionId, [1, 2, 3, 4], request.ExpectedInputSha256, 4));
        Assert.True(await branches.CommitAsync(claim, new RetainedProcessorCompletion([child], new string('c', 64)), default));
        await new SqlRetainedTextRegistrationStore(factory, TimeProvider.System, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory)).RegisterVisioBranchAsync(request, branchId, default);
        var now = DateTimeOffset.UtcNow.AddSeconds(1);
        var dispatch = (await new SqlOutboxStore(factory, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory)).ClaimVisioDocumentAsync(request, branchId, "desktop", now, TimeSpan.FromMinutes(12), default))!;
        var job = (await new SqlJobClaimStore(factory, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory)).ClaimForDispatchAsync(dispatch, "desktop", now, TimeSpan.FromMinutes(12), default))!;
        await using var check = await factory.CreateDbContextAsync();
        await check.SourceRootConfigurations.ExecuteUpdateAsync(set => set.SetProperty(row => row.State, (int)SourceRootState.Paused));
        await check.Jobs.ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseExpiresAtUtc, DateTimeOffset.UtcNow.AddMinutes(-1)));
        await check.OutboxMessages.ExecuteUpdateAsync(set => set.SetProperty(row => row.LeaseExpiresAtUtc, DateTimeOffset.UtcNow.AddMinutes(-1)));
        var root = Path.Combine(Path.GetTempPath(), "FluxKnowledge", "visio-recovery-proof", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "execution.lock");
            using (var previousCommand = VisioExecutionLease.AcquireForTest(new VisioDocumentExtractor(), path))
            {
                var busy = Assert.Throws<FluxKnowledge.Application.Sources.RetainedProcessorException>(() =>
                    VisioExecutionLease.AcquireForTest(new VisioDocumentExtractor(), path));
                Assert.Equal("visio-execution-gate-busy", busy.OutcomeCode);
                Assert.Equal((int)FluxKnowledge.Domain.Jobs.PublicJobState.WorkerProcessing,
                    (await check.Jobs.SingleAsync(row => row.Id == job.JobId.Value)).PublicState);
            }
            using var recoveredCommand = VisioExecutionLease.AcquireForTest(new VisioDocumentExtractor(), path);
            using var reader = new SqlRetainedSourceReader(factory, root);
            using var output = new StringWriter();
            Assert.Equal(0, await VisioDocumentCommand.ExecuteAsync(request, factory, reader, recoveredCommand, output, default, root));
            Assert.Contains("visio-expired-execution-cleaned", output.ToString(), StringComparison.Ordinal);
            check.ChangeTracker.Clear();
            Assert.Equal((int)FluxKnowledge.Domain.Jobs.PublicJobState.Failed,
                (await check.Jobs.SingleAsync(row => row.Id == job.JobId.Value)).PublicState);
            Assert.Empty(await check.Artifacts.ToListAsync());
            Assert.Single(await check.Jobs.ToListAsync());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [NativeSqlServerFact]
    public async Task Wrong_hash_and_paused_owner_are_ineligible_and_create_nothing()
    {
        var (request, _) = await SeedAsync(RetainedProcessorBranchState.Blocked);
        var factory = SqlTestData.CreateFactory(fixture);
        var store = new SqlRetainedProcessorBranchStore(factory, TimeProvider.System, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory));
        Assert.False((await store.RequestDocumentReprocessAsync(request with { ExpectedInputSha256 = new string('b', 64) }, default)).Accepted);
        await using var check = await factory.CreateDbContextAsync();
        await check.SourceRootConfigurations.ExecuteUpdateAsync(set => set.SetProperty(r => r.State, (int)SourceRootState.Paused));
        Assert.False((await store.RequestDocumentReprocessAsync(request, default)).Accepted);
        Assert.Single(await check.SourceProcessorBranches.ToListAsync());
        Assert.Empty(await check.SourceActivityRelations.ToListAsync());
    }

    [NativeSqlServerFact]
    public async Task Scheduled_selection_skips_a_terminal_failure_and_selects_the_next_prepared_document()
    {
        var first = (await SeedAsync(RetainedProcessorBranchState.Blocked)).Request;
        var factory = SqlTestData.CreateFactory(fixture);
        var firstBranch = await CompleteCurrentPreparationAsync(first, factory);
        await new SqlRetainedTextRegistrationStore(factory, TimeProvider.System, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory)).RegisterVisioBranchAsync(first, firstBranch, default);
        await using (var fail = await factory.CreateDbContextAsync())
        {
            await fail.Jobs.Where(job => job.Operation == PipelineOperations.ExtractVisio)
                .ExecuteUpdateAsync(set => set.SetProperty(job => job.PublicState, (int)FluxKnowledge.Domain.Jobs.PublicJobState.Failed));
        }

        var second = (await SeedAsync(RetainedProcessorBranchState.Blocked)).Request;
        await CompleteCurrentPreparationAsync(second, factory);

        var selected = await VisioDocumentPipelineRunner.ReadNextRequestAsync(factory, default);

        Assert.NotNull(selected);
        Assert.Equal(second.SourceRevisionId, selected.SourceRevisionId);
    }

    [NativeSqlServerTheory]
    [InlineData("{\"configurationRevision\":1}")]
    [InlineData("{\"configurationRevision\":\"2\"}")]
    [InlineData("invalid-proof")]
    public async Task Scheduled_selection_skips_a_stale_or_unproved_oldest_guided_branch(string evidence)
    {
        var factory = SqlTestData.CreateFactory(fixture);
        var oldest = (await SeedAsync(RetainedProcessorBranchState.Blocked)).Request;
        var oldestBranchId = await CompleteCurrentPreparationAsync(oldest, factory);
        await using (var changed = await factory.CreateDbContextAsync())
        {
            await changed.SourceRootConfigurations.ExecuteUpdateAsync(set => set.SetProperty(root => root.ConfigurationRevision, 2L));
            var activityId = await changed.SourceProcessorBranches.Where(branch => branch.Id == oldestBranchId)
                .Select(branch => branch.SourceActivityId).SingleAsync();
            await changed.SourceActivities.Where(activity => activity.Id == activityId).ExecuteUpdateAsync(set => set
                .SetProperty(activity => activity.DescriptorFingerprint, SqlGuidedRetainedBinding.Fingerprint)
                .SetProperty(activity => activity.AttemptEvidenceJson, evidence));
        }
        Assert.Null(await VisioDocumentPipelineRunner.ReadNextRequestAsync(factory, default));

        var newer = (await SeedAsync(RetainedProcessorBranchState.Blocked)).Request;
        await CompleteCurrentPreparationAsync(newer, factory);
        var selected = await VisioDocumentPipelineRunner.ReadNextRequestAsync(factory, default);

        Assert.Equal(newer.SourceRevisionId, selected?.SourceRevisionId);
    }

    [NativeSqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scheduled_selection_drains_an_expired_execution_for_a_deleting_or_suppressed_source(bool suppressOwner)
    {
        var request = (await SeedAsync(RetainedProcessorBranchState.Blocked)).Request;
        var factory = SqlTestData.CreateFactory(fixture);
        var branchId = await CompleteCurrentPreparationAsync(request, factory);
        await new SqlRetainedTextRegistrationStore(factory, TimeProvider.System, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory)).RegisterVisioBranchAsync(request, branchId, default);
        var now = DateTimeOffset.UtcNow.AddSeconds(1);
        var dispatch = (await new SqlOutboxStore(factory, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory)).ClaimVisioDocumentAsync(
            request, branchId, "desktop", now, TimeSpan.FromMinutes(12), default))!;
        Assert.NotNull(await new SqlJobClaimStore(factory, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory)).ClaimForDispatchAsync(
            dispatch, "desktop", now, TimeSpan.FromMinutes(12), default));
        await using (var drain = await factory.CreateDbContextAsync())
        {
            if (suppressOwner)
            {
                await drain.SourceRevisions.Where(revision => revision.Id == request.SourceRevisionId.Value)
                    .ExecuteUpdateAsync(set => set.SetProperty(revision => revision.SuppressedAtUtc, DateTimeOffset.UtcNow));
            }
            else
            {
                await drain.SourceRootConfigurations.ExecuteUpdateAsync(set => set.SetProperty(
                    root => root.State, (int)SourceRootState.Deleting));
            }
            await drain.Jobs.ExecuteUpdateAsync(set => set.SetProperty(
                job => job.LeaseExpiresAtUtc, DateTimeOffset.UtcNow.AddMinutes(-1)));
            await drain.OutboxMessages.ExecuteUpdateAsync(set => set.SetProperty(
                message => message.LeaseExpiresAtUtc, DateTimeOffset.UtcNow.AddMinutes(-1)));
        }

        var selected = await VisioDocumentPipelineRunner.ReadNextRequestAsync(factory, default);

        Assert.NotNull(selected);
        Assert.Equal(request.SourceRevisionId, selected.SourceRevisionId);
        using var reader = new SqlRetainedSourceReader(factory, Path.GetTempPath());
        Assert.Equal(0, await VisioDocumentPipelineRunner.ExecuteAsync(
            request, factory, reader, new UnavailableVisioExtractor(), TextWriter.Null, default, Path.GetTempPath()));
        await using var settled = await factory.CreateDbContextAsync();
        Assert.Equal((int)FluxKnowledge.Domain.Jobs.PublicJobState.Failed,
            await settled.Jobs.Where(job => job.Operation == PipelineOperations.ExtractVisio)
                .Select(job => job.PublicState).SingleAsync());
    }

    [NativeSqlServerFact]
    public async Task Exact_branch_links_one_document_and_never_claims_a_different_owner_or_branch()
    {
        var (request, _) = await SeedAsync(RetainedProcessorBranchState.Blocked);
        var factory = SqlTestData.CreateFactory(fixture);
        var branches = new SqlRetainedProcessorBranchStore(factory, TimeProvider.System, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory));
        var branchId = (await branches.RequestDocumentReprocessAsync(request, default)).SuccessorBranchId!.Value;
        var claim = (await branches.ClaimDocumentBranchAsync(branchId, request.SourceRevisionId,
            request.ExpectedInputSha256, request.ExpectedProcessorFingerprint, "desktop", default))!;
        var input = DocumentProcessingInput.CreateVisioChild(claim,
            new RetainedSourceBytes(request.SourceRevisionId, [1, 2, 3, 4], request.ExpectedInputSha256, 4));
        Assert.True(await branches.CommitAsync(claim, new RetainedProcessorCompletion([input], new string('c', 64)), default));
        var registration = new SqlRetainedTextRegistrationStore(factory, TimeProvider.System, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory));
        var recordId = await registration.RegisterVisioBranchAsync(request, branchId, default);
        Assert.NotNull(recordId);
        Assert.Equal(recordId, await registration.RegisterVisioBranchAsync(request, branchId, default));
        var outbox = new SqlOutboxStore(factory, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory));
        var now = DateTimeOffset.UtcNow.AddSeconds(1);
        Assert.Null(await outbox.ClaimVisioDocumentAsync(request with { SourceRevisionId = SourceRevisionId.New() },
            branchId, "desktop", now, TimeSpan.FromMinutes(12), default));
        Assert.Null(await outbox.ClaimVisioDocumentAsync(request, Guid.NewGuid(), "desktop", now, TimeSpan.FromMinutes(12), default));
        var dispatch = await outbox.ClaimVisioDocumentAsync(request, branchId, "desktop", now, TimeSpan.FromMinutes(12), default);
        Assert.NotNull(dispatch);
        Assert.Equal(recordId, dispatch.PipelineRecordId.Value);
        Assert.Equal(PipelineOperations.ExtractVisio, dispatch.Operation);
        Assert.Null(await outbox.ClaimVisioDocumentAsync(request, branchId, "other-desktop", now, TimeSpan.FromMinutes(12), default));
        var job = (await new SqlJobClaimStore(factory, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory)).ClaimForDispatchAsync(dispatch, "desktop", now, TimeSpan.FromMinutes(12), default))!;
        await using var check = await factory.CreateDbContextAsync();
        Assert.Equal(2, await check.SourceRevisions.CountAsync());
        Assert.Single(await check.PipelineRecords.ToListAsync());
        Assert.Single(await check.Jobs.ToListAsync());
        await check.SourceRootConfigurations.ExecuteUpdateAsync(set => set.SetProperty(row => row.State, (int)SourceRootState.Paused));
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new SqlStageTransitionStore(factory, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory)).TransitionAsync(new StageTransitionRequest(dispatch, job,
                new StageArtifact(Guid.NewGuid(), PipelineStage.Extract, request.ExpectedInputSha256,
                    "text/plain; charset=utf-8", "must not publish after pause", now),
                PipelineStage.Normalise, PipelineOperations.NormaliseText, "visio-test"), default));
        Assert.Equal("visio-source-unavailable", exception.Message);
        Assert.Empty(await check.Artifacts.ToListAsync());
        Assert.Single(await check.Jobs.ToListAsync());
    }

    private async Task<(DocumentReprocessRequest Request, Guid BranchId)> SeedAsync(RetainedProcessorBranchState state,
        string? physicalRoot = null, SourceFileObservation? physicalFile = null, byte[]? retainedBytes = null)
    {
        var now = DateTimeOffset.UtcNow;
        var rootId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var activityId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var hash = retainedBytes is null ? new string('a', 64) :
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(retainedBytes));
        var byteLength = retainedBytes?.LongLength ?? 4;
        await using var context = await SqlTestData.CreateFactory(fixture).CreateDbContextAsync();
        context.SourceRootConfigurations.Add(new SourceRootConfigurationEntity
        {
            Id = rootId, CanonicalPath = physicalRoot ?? $"C:\\visio-scope\\{rootId:N}", DisplayName = "Visio scope", State = (int)SourceRootState.Enabled,
            Recursive = true, IncludePatternsJson = "[]", ExcludePatternsJson = "[]", AllowedClassificationsJson = "[]",
            MaximumFileBytes = 1024 * 1024, ReconciliationCadenceSeconds = 900, ConfigurationRevision = 1,
            CreatedAtUtc = now, UpdatedAtUtc = now
        });
        context.SourceRevisions.Add(new SourceRevisionEntity
        {
            Id = revisionId, SourceRootId = rootId, StableSourceIdentity = physicalFile?.Identity ?? "visio-public-test", Revision = 1,
            ContentSha256 = hash, CanonicalPath = physicalRoot is null ? "C:\\visio-scope\\public.vsdx" : Path.Combine(physicalRoot, "public.vsdx"), Classification = "VsdxDocumentContainer",
            Extension = ".vsdx", ByteLength = byteLength, DiscoveredAtUtc = now,
            FileLastWriteAtUtc = physicalFile is null ? null : DateTimeOffset.FromFileTime(physicalFile.LastWriteTicks)
        });
        context.SourceArtifacts.Add(new SourceArtifactEntity
        {
            Id = Guid.NewGuid(), SourceRevisionId = revisionId, ContentSha256 = hash,
            StoreRelativePath = Path.Combine("sha256", hash[..2], hash + ".bin"), ByteLength = byteLength
        });
        context.SourceActivities.Add(new SourceActivityEntity
        {
            Id = activityId, SourceRevisionId = revisionId, ActivityKind = (int)SourceActivityKind.TextExtraction,
            ExecutionClass = (int)ExecutionClass.InProcess, ProcessorVersion = "phase-6-vsdx-structural-v1",
            InputFingerprint = hash, State = (int)(state == RetainedProcessorBranchState.Completed ? SourceActivityState.Completed : SourceActivityState.FailedTerminal),
            CreatedAtUtc = now, UpdatedAtUtc = now
        });
        context.SourceProcessorBranches.Add(new SourceProcessorBranchEntity
        {
            Id = branchId, SourceActivityId = activityId, SourceRevisionId = revisionId, InputSha256 = hash,
            ProcessorVersion = "phase-6-vsdx-structural-v1", ProcessorFingerprint = "phase-6-vsdx-retained-structural-v1",
            State = (int)state, CreatedAtUtc = now, UpdatedAtUtc = now
        });
        if (!await context.SourceCapabilities.AnyAsync(row => row.Id == CapabilityId))
        {
            context.SourceCapabilities.Add(new SourceCapabilityEntity
            {
                Id = CapabilityId, ProcessorKind = "document-vsdx-visio-extract", ProcessorVersion = "phase-6-vsdx-visio-v2",
                ProcessorFingerprint = Fingerprint, ExecutionClass = (int)ExecutionClass.InProcess,
                OutputContract = "retained:document-vsdx-visio-extract", IsRunnable = true,
                RegisteredBy = "visio-test", RegisteredAtUtc = now
            });
        }
        await context.SaveChangesAsync();
        return (new DocumentReprocessRequest(new SourceRevisionId(revisionId), hash, Fingerprint), branchId);
    }

    private static async Task<Guid> CompleteCurrentPreparationAsync(
        DocumentReprocessRequest request,
        IDbContextFactory<FluxKnowledgeDbContext> factory,
        byte[]? retainedBytes = null)
    {
        var branches = new SqlRetainedProcessorBranchStore(factory, TimeProvider.System, sourceAdmission: new global::FluxKnowledge.Integration.Tests.Support.FixtureSourceAdmission(factory));
        var branchId = (await branches.RequestDocumentReprocessAsync(request, default)).SuccessorBranchId!.Value;
        var claim = (await branches.ClaimDocumentBranchAsync(branchId, request.SourceRevisionId,
            request.ExpectedInputSha256, request.ExpectedProcessorFingerprint, "desktop", default))!;
        var bytes = retainedBytes ?? [1, 2, 3, 4];
        var child = DocumentProcessingInput.CreateVisioChild(claim,
            new RetainedSourceBytes(request.SourceRevisionId, bytes, request.ExpectedInputSha256, bytes.LongLength));
        Assert.True(await branches.CommitAsync(claim, new RetainedProcessorCompletion([child], new string('c', 64)), default));
        return branchId;
    }

    private sealed class UnavailableVisioExtractor : IVisioDocumentExtractor
    {
        public string? GetUnavailableReason() => "visio-unavailable-for-test";

        public ValueTask<VisioDocumentResult> ExtractAsync(
            RetainedSourceBytes retained,
            CancellationToken cancellationToken) =>
            ValueTask.FromException<VisioDocumentResult>(new InvalidOperationException("Extraction must not run during recovery."));
    }
}
