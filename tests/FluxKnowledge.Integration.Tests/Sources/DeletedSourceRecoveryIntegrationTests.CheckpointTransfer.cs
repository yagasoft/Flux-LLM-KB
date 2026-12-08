using FluxKnowledge.Application.Indexing;
using FluxKnowledge.Application.Pipeline;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Application.Visibility;
using FluxKnowledge.Application.Workers;
using FluxKnowledge.Domain.Common;
using FluxKnowledge.Domain.Jobs;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.Inference;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using FluxKnowledge.Infrastructure.SqlServer.Visibility;
using FluxKnowledge.Infrastructure.SqlServer.Workers;
using FluxKnowledge.Integration.Tests.Support;
using FluxKnowledge.Integrations.Files;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace FluxKnowledge.Integration.Tests.Sources;

public sealed partial class DeletedSourceRecoveryIntegrationTests
{
    [NativeSqlServerTheory]
    [InlineData("embed-receipt", PipelineStage.Embed)]
    [InlineData("embed-checksum", PipelineStage.Embed)]
    [InlineData("foreign-draft", PipelineStage.Embed)]
    [InlineData("foreign-empty-draft", PipelineStage.Embed)]
    [InlineData("extract-ooxml", PipelineStage.Extract)]
    [InlineData("embed-checksum-ooxml", PipelineStage.Embed)]
    [InlineData("legacy", PipelineStage.Embed)]
    [InlineData("empty", PipelineStage.Embed)]
    [InlineData("empty-blank", PipelineStage.Embed)]
    [InlineData("code-proof", PipelineStage.Embed)]
    [InlineData("missing-chunk", PipelineStage.CanonicalIndex)]
    [InlineData("chunk-ordinal", PipelineStage.CanonicalIndex)]
    [InlineData("chunk-offset", PipelineStage.CanonicalIndex)]
    [InlineData("chunk-body", PipelineStage.CanonicalIndex)]
    [InlineData("chunk-hash", PipelineStage.CanonicalIndex)]
    [InlineData("chunk-search-input", PipelineStage.CanonicalIndex)]
    [InlineData("chunk-policy", PipelineStage.CanonicalIndex)]
    [InlineData("code-span-digest", PipelineStage.CanonicalIndex)]
    public async Task Checkpoint_rewind_carries_only_a_verified_canonical_prefix(string damage, PipelineStage expectedStage)
    {
        var ooxml = damage.EndsWith("-ooxml", StringComparison.Ordinal);
        await using var scenario = await Scenario.CreateAsync(fixture.ConnectionString, maximumFileBytes: ooxml ? 16384 : 1024, seed: false);
        var code = damage is "code-proof" or "code-span-digest";
        var name = ooxml ? "checkpoint.docx" : code ? "checkpoint.cs" : "checkpoint.txt";
        var text = code ? "public class Checkpoint { public void Run() { } }" :
            damage == "empty" ? "" : damage is "empty-blank" or "foreign-empty-draft" ? " \n \n " :
                string.Join(" ", Enumerable.Repeat("Checkpoint recovery keeps intact text.", 120));
        var path = Path.Combine(scenario.Files, name);
        var bytes = ooxml ? OoxmlReplayIntegrationTests.CreateOfficePackage(".docx", text) : System.Text.Encoding.UTF8.GetBytes(text);
        await File.WriteAllBytesAsync(path, bytes);
        await scenario.ScanFilesystemAsync();
        await using var db = scenario.Factory.CreateDbContext();
        var physicalSource = await db.SourceRevisions.AsNoTracking().SingleAsync(row => row.CanonicalPath == path);
        var source = physicalSource;
        var activities = new SqlSourceActivityStore(scenario.Factory, TimeProvider.System);
        SourceActivity activity;
        if (ooxml)
        {
            await using var writer = new SqlRetainedArtifactWriter(scenario.Factory, scenario.Retained);
            var processor = new OoxmlStructuralTextProcessor(writer);
            var capability = await new SourceCapabilityService(activities, new LocalSourceCapabilityHandlerRegistry([processor]))
                .RegisterAsync(processor.Descriptor, default);
            Assert.True(capability.IsRunnable);
            var branches = new SqlRetainedProcessorBranchStore(scenario.Factory, TimeProvider.System, sourceAdmission: scenario.Admission);
            var promotion = Assert.Single(await branches.ReadPromotionCandidatesAsync(1, processor.Descriptor, default));
            Assert.True(await branches.PromoteAsync(promotion, processor.Descriptor, default));
            var claim = Assert.Single(await branches.ClaimAsync("checkpoint-ooxml", 1, processor.Descriptor.ProcessorFingerprint, default));
            var completion = await processor.ProcessAsync(claim, new(claim.SourceRevisionId, bytes, physicalSource.ContentSha256, bytes.Length), new(), default);
            Assert.True(await branches.CommitAsync(claim, completion, default));
            source = await db.SourceRevisions.AsNoTracking().SingleAsync(row => row.ParentSourceRevisionId == physicalSource.Id);
            Assert.Equal(".txt", source.Extension);
            var input = await db.SourceActivities.AsNoTracking().SingleAsync(row => row.SourceRevisionId == source.Id);
            activity = SourceActivity.Restore(new(input.Id), new(input.SourceRevisionId), (SourceActivityKind)input.ActivityKind,
                (ExecutionClass)input.ExecutionClass, input.ProcessorVersion, input.InputFingerprint, input.RequiredCapability,
                (SourceActivityState)input.State, input.Reason, descriptorFingerprint: input.DescriptorFingerprint);
        }
        else
            activity = await activities.FindOrCreateAsync(new(new SourceRevisionId(source.Id), SourceActivityKind.TextExtraction,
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
        var passageBuilder = damage == "legacy" ? null : new PassageBuilder(new CheckpointTestTokenizer());
        IStageWorker[] workers = [
            new ExtractUtf8StageWorker(new Utf8FileSourceReader(new LocalIngressOptions([scenario.Files])), retained, pipeline, transitions, clock),
            new NormaliseTextStageWorker(pipeline, transitions, clock),
            new CanonicalIndexStageWorker(code ? new CheckpointPathReader(pipeline, path) : pipeline, transitions, clock, passageBuilder,
                new CsharpDisclosureProofBuilder(new LocalPrivateContentDisclosure())),
            new EmbedStageWorker(pipeline, new DeterministicTokenHashEmbeddingProvider(), transitions, clock)
        ];

        foreach (var worker in damage == "missing-chunk" ? workers.Take(3) : workers)
            await RunStageAsync(worker, "original-worker");

        var original = await db.PipelineRecords.AsNoTracking().SingleAsync(row => row.SourceRevisionId == source.Id);
        string? foreignDraft = null;
        Guid? foreignOwner = null;
        if (damage is "foreign-draft" or "foreign-empty-draft")
        {
            var otherPath = Path.Combine(scenario.Files, "other-checkpoint.txt");
            await File.WriteAllTextAsync(otherPath, damage == "foreign-empty-draft" ? "\t\n" : text.Replace("intact", "stable", StringComparison.Ordinal));
            await scenario.ScanFilesystemAsync();
            var other = await db.SourceRevisions.AsNoTracking().SingleAsync(row => row.CanonicalPath == otherPath);
            var otherActivity = await activities.FindOrCreateAsync(new(new SourceRevisionId(other.Id), SourceActivityKind.TextExtraction,
                ExecutionClass.InProcess, SourceScanWorker.TextProcessorVersion, other.ContentSha256, null, null), default);
            Assert.True(await new SqlRetainedTextRegistrationStore(scenario.Factory, TimeProvider.System, scenario.Retained,
                sourceAdmission: scenario.Admission).RegisterAsync(otherActivity, default));
            foreach (var worker in workers) await RunStageAsync(worker, "other-worker");
            var foreignRecord = await db.PipelineRecords.AsNoTracking().SingleAsync(row => row.SourceRevisionId == other.Id);
            foreignOwner = foreignRecord.Id;
            foreignDraft = await db.Artifacts.Where(row => row.PipelineRecordId == foreignRecord.Id && row.Stage == (int)PipelineStage.Embed)
                .Select(row => row.SearchText).SingleAsync();
            var counts = await db.IndexGenerations.Select(row => row.VectorCount).ToArrayAsync();
            Assert.Equal(2, counts.Length);
            Assert.Equal(damage == "foreign-empty-draft", counts[0] == 0);
            Assert.Equal(counts[0], counts[1]);
        }
        var canonical = await db.Artifacts.AsNoTracking().SingleAsync(row =>
            row.PipelineRecordId == original.Id && row.Stage == (int)PipelineStage.CanonicalIndex);
        var chunks = db.TextChunks.Where(row => row.ArtifactId == canonical.Id);
        var retainedChunks = await chunks.AsNoTracking().Include(row => row.WindowEligibility)
            .OrderBy(row => row.Ordinal).ToArrayAsync();
        var windowProofs = retainedChunks.Select(row => row.WindowEligibility).ToArray();
        Assert.All(windowProofs, Assert.NotNull);
        if (code)
            Assert.True(await db.CanonicalCodeDisclosureSpans.AnyAsync(row => row.ArtifactId == canonical.Id));

        var observations = new WindowsSourceObservationReader();
        var removals = new SqlSourceRemovalReconciler(scenario.Factory, TimeProvider.System, observations);
        var retirement = new SqlSourceWorkRetirement(scenario.Factory, TimeProvider.System);
        File.Delete(path);
        await scenario.PendingAsync(name, subtree: false, removalOnly: true);
        Assert.Equal(1, await removals.ReconcileAsync(default));
        Assert.Equal(1, await retirement.RetireAsync(default));

        var first = chunks.Where(row => row.Ordinal == 0);
        var extracts = db.Artifacts.Where(row => row.PipelineRecordId == original.Id && row.Stage == (int)PipelineStage.Extract);
        var forgedExtract = ooxml ? new string('x', (await extracts.Select(row => row.SearchText).SingleAsync()).Length) : null;
        var corruptRows = damage switch
        {
            "extract-ooxml" => await extracts.ExecuteUpdateAsync(set => set.SetProperty(row => row.SearchText, forgedExtract!)),
            "missing-chunk" => await chunks.Where(row => row.Ordinal == retainedChunks.Length - 1).ExecuteDeleteAsync(),
            "chunk-ordinal" => await first.ExecuteUpdateAsync(set => set.SetProperty(row => row.Ordinal, retainedChunks.Length + 1)),
            "chunk-offset" => await first.ExecuteUpdateAsync(set => set.SetProperty(row => row.StartOffset, -1)),
            "chunk-body" => await first.ExecuteUpdateAsync(set => set.SetProperty(row => row.Content, "forged body")),
            "chunk-hash" => await first.ExecuteUpdateAsync(set => set.SetProperty(row => row.ContentHash, new string('b', 64))),
            "chunk-search-input" => await first.ExecuteUpdateAsync(set => set.SetProperty(row => row.SearchInputHash, new string('b', 64))),
            "chunk-policy" => await chunks.ExecuteUpdateAsync(set => set.SetProperty(row => row.PassagePolicyFingerprint, new string('c', 64))),
            "code-span-digest" => await db.CanonicalCodeDisclosureSpans.Where(row => row.ArtifactId == canonical.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Checksum, new string('d', 64))),
            "embed-checksum" or "embed-checksum-ooxml" => await db.Artifacts.Where(row => row.PipelineRecordId == original.Id && row.Stage == (int)PipelineStage.Embed)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ContentHash, new string('e', 64))),
            "foreign-draft" or "foreign-empty-draft" => await db.Artifacts.Where(row => row.PipelineRecordId == original.Id && row.Stage == (int)PipelineStage.Embed)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.SearchText, foreignDraft!)),
            _ => await db.Artifacts.Where(row => row.PipelineRecordId == original.Id && row.Stage == (int)PipelineStage.Embed)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.SearchText, "missing-draft-identity"))
        };
        Assert.True(corruptRows > 0);
        await File.WriteAllBytesAsync(path, bytes);
        await scenario.ScanFilesystemAsync();
        if (ooxml)
        {
            var rebound = await db.SourceRevisions.AsNoTracking().SingleAsync(row => row.Id == physicalSource.Id);
            Assert.Null(rebound.SuppressedAtUtc);
            Assert.NotNull(rebound.CurrentDiscoveryEvidenceJson);
            var retiredInput = await db.SourceActivities.AsNoTracking().SingleAsync(row => row.Id == activity.Id.Value);
            Assert.Equal("source-removed", retiredInput.Reason);
            var binding = await SqlRetainedPublicationBinding.ReadAsync(db, original, default);
            Assert.Equal(physicalSource.Id, binding?.Owner.Id);
            Assert.True(await SqlSourceWorkEligibility.Records(db, scenario.Admission, includePending: false)
                .AnyAsync(row => row.Id == original.Id));
        }
        clock.Now = DateTimeOffset.UtcNow.AddSeconds(1);
        var recovery = new SqlSourceWorkRecovery(scenario.Factory, scenario.Admission, removals, observations, clock, retirement,
            passageBuilder: passageBuilder);
        await recovery.AdvanceAsync(default);
        await recovery.AdvanceAsync(default);

        var executions = await db.PipelineRecords.AsNoTracking().Where(row => row.SourceRevisionId == source.Id)
            .OrderBy(row => row.Revision).ToArrayAsync();
        Assert.Equal(2, executions.Length);
        var successor = executions[1];
        Assert.Equal(original.Id, successor.ParentRevisionRecordId);
        Assert.Equal((int)expectedStage, successor.CurrentStage);
        if (foreignDraft is not null)
            Assert.Equal(foreignOwner, await SqlPipelineStore.ResolveDraftOriginAsync(db, Guid.Parse(foreignDraft), default));
        var scheduled = await db.OutboxMessages.AsNoTracking()
            .Where(row => row.PipelineRecordId == successor.Id && row.DispatchedAtUtc == null).ToArrayAsync();
        Assert.Equal((int)expectedStage, Assert.Single(scheduled).Stage);
        var copied = await db.Artifacts.AsNoTracking().SingleOrDefaultAsync(row =>
            row.PipelineRecordId == successor.Id && row.Stage == (int)PipelineStage.CanonicalIndex);
        if (expectedStage < PipelineStage.Embed)
        {
            Assert.Null(copied);
            return;
        }

        Assert.NotNull(copied);
        Assert.NotEqual(canonical.Id, copied.Id);
        Assert.Equal(canonical.SearchText, copied.SearchText);
        Assert.Equal(canonical.ContentHash, copied.ContentHash);
        var copiedChunks = await db.TextChunks.AsNoTracking().Where(row => row.ArtifactId == copied.Id)
            .Include(row => row.WindowEligibility).OrderBy(row => row.Ordinal).ToArrayAsync();
        Assert.Equal(retainedChunks.Length, copiedChunks.Length);
        Assert.All(copiedChunks.Zip(retainedChunks), pair =>
        {
            var (newChunk, oldChunk) = pair;
            Assert.NotEqual(oldChunk.Id, newChunk.Id);
            Assert.Equal(successor.Revision, newChunk.SourceRevision);
            Assert.Equal((oldChunk.Ordinal, oldChunk.StartOffset, oldChunk.Length, oldChunk.Content, oldChunk.ContentHash,
                    oldChunk.PassagePolicyFingerprint, oldChunk.SearchInputHash),
                (newChunk.Ordinal, newChunk.StartOffset, newChunk.Length, newChunk.Content, newChunk.ContentHash,
                    newChunk.PassagePolicyFingerprint, newChunk.SearchInputHash));
            var proof = Assert.IsType<TextChunkWindowEligibilityEntity>(newChunk.WindowEligibility);
            Assert.Equal(newChunk.Id, proof.TextChunkId);
            Assert.Equal(copied.Id, proof.ArtifactId);
            Assert.Equal(successor.Revision, proof.CanonicalSourceRevision);
            Assert.Equal(oldChunk.WindowEligibility!.Available, proof.Available);
        });
        if (code)
        {
            var proof = await db.CanonicalCodeDisclosureProofs.AsNoTracking().SingleAsync(row => row.ArtifactId == copied.Id);
            var spans = await db.CanonicalCodeDisclosureSpans.AsNoTracking().Where(row => row.ArtifactId == copied.Id)
                .OrderBy(row => row.Start).ThenBy(row => row.End).ThenBy(row => row.Kind).ToArrayAsync();
            Assert.NotEmpty(spans);
            Assert.All(spans, span => Assert.Equal(CodeDisclosureIntegrity.SpanChecksum(copied.Id, copied.ContentHash,
                proof.Fingerprint, span.Start, span.End, (CodeDisclosureSpanKind)span.Kind), span.Checksum));
            Assert.Equal(CodeDisclosureIntegrity.ProofChecksum(copied.Id, copied.ContentHash, proof.Fingerprint,
                CodeDisclosureProofState.Ready, copied.SearchText.Length, spans.Select(span => new CodeDisclosureSpan(
                    span.Start, span.End, (CodeDisclosureSpanKind)span.Kind, span.Checksum)).ToArray()), proof.Checksum);
        }

        await RunStageAsync(workers[3], "successor-worker");
        Assert.Equal((int)PipelineStage.Publish, await db.PipelineRecords.AsNoTracking().Where(row => row.Id == successor.Id)
            .Select(row => row.CurrentStage).SingleAsync());

        async Task RunStageAsync(IStageWorker worker, string owner)
        {
            var delivery = Assert.IsType<ClaimedDispatchMessage>(await outbox.ClaimNextDueAsync(owner, clock.Now,
                TimeSpan.FromMinutes(2), [worker.Operation], default));
            var job = Assert.IsType<ClaimedJob>(await jobs.ClaimForDispatchAsync(delivery, owner, clock.Now,
                TimeSpan.FromMinutes(2), default));
            await worker.ExecuteAsync(new(delivery, job), default);
        }
    }

    private sealed class CheckpointTestTokenizer : IPassageTokenizer
    {
        public string Fingerprint => "checkpoint-test-utf16-tokenizer";
        public int CountTokens(string text) => text.Length;
    }

    // Retained pipeline identity uses a synthetic key instead of the captured physical path.
    // Exercise the canonical worker's C# proof-writing branch with the captured extension.
    private sealed class CheckpointPathReader(IPipelineStageReader inner, string path) : IPipelineStageReader
    {
        public async ValueTask<PipelineStageSource> ReadStageSourceAsync(PipelineRecordId pipelineRecordId,
            long sourceRevision, PipelineStage stage, CancellationToken cancellationToken)
        {
            var source = await inner.ReadStageSourceAsync(pipelineRecordId, sourceRevision, stage, cancellationToken);
            return source with { CanonicalPath = path };
        }
    }
}
