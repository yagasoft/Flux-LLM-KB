using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Indexing;
using FluxKnowledge.Application.Workers;
using FluxKnowledge.Domain.Jobs;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using FluxKnowledge.Integration.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace FluxKnowledge.Integration.Tests.Sources;

public sealed partial class SourceDeletionIntegrationTests
{
    [NativeSqlServerTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Generation_capture_preserves_membership_owned_overlap_shared_and_format_boundaries(bool membership, bool owned)
    {
        var now = DateTimeOffset.UtcNow;
        var source = await SeedRootAsync("capture-target", SourceRootState.Deleting, now);
        var control = await SeedRootAsync("capture-control", SourceRootState.Enabled, now);
        var operation = await AddDeletionAsync(source, now);
        var target = Guid.NewGuid();
        var unrelated = Guid.NewGuid();
        var format2 = Guid.NewGuid();
        await using (var setup = CreateContext())
        {
            foreach (var id in new[] { target, unrelated, format2 })
                setup.IndexGenerations.Add(new() { Id = id, FormatVersion = id == format2 ? 2 : 1,
                    ModelFingerprint = "source-deletion-test:1", Dimensions = 1, IndexPath = "synthetic-capture-" + id.ToString("N"),
                    MetadataChecksum = new string('a', 64), VectorCount = 0, CreatedAtUtc = now, ValidatedAtUtc = now });
            if (owned)
            {
                var job = await setup.Jobs.SingleAsync(value => value.Id == source.JobId);
                job.Stage = (int)PipelineStage.Embed;
                job.Operation = PipelineOperations.Embed;
                setup.IndexGenerations.Local.Single(value => value.Id == target).EmbeddingJobId = job.Id;
                setup.Artifacts.Add(new() { Id = Guid.NewGuid(), PipelineRecordId = source.RecordId, SourceRevision = 1,
                    Stage = (int)PipelineStage.Embed, ContentHash = new string('a', 64),
                    ContentType = EmbedDraftDefaults.ArtifactContentType, SearchText = target.ToString("D"), CreatedAtUtc = now });
            }
            await setup.SaveChangesAsync();
        }
        var foreign = await AddVectorAsync(control, unrelated, "foreign shared membership", now);
        await using (var setup = CreateContext())
        {
            setup.IndexGenerationVectors.Add(new() { GenerationId = target, VectorId = foreign.VectorId });
            var controlRecord = await setup.PipelineRecords.SingleAsync(value => value.Id == control.RecordId);
            controlRecord.CompletionCriteriaMet = false;
            controlRecord.CurrentStage = 0;
            await setup.SaveChangesAsync();
        }
        if (membership)
        {
            var vector = await AddVectorAsync(source, target, "owned membership", now);
            await using var setup = CreateContext();
            setup.IndexGenerationVectors.AddRange(new IndexGenerationVectorEntity { GenerationId = target, VectorId = vector.VectorId },
                new IndexGenerationVectorEntity { GenerationId = format2, VectorId = vector.VectorId });
            await setup.SaveChangesAsync();
        }
        var store = new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System);
        await AdvanceSqlToFilesAsync(store, operation, stopAtCutover: true);
        await using var check = CreateContext();
        var captured = await check.SourceDeletionCleanupItems.Where(value => value.SourceDeletionOperationId == operation && value.StorageKind == 2)
            .Select(value => value.RelativePath).ToArrayAsync();
        Assert.Equal(membership || owned ? [target.ToString("N")] : Array.Empty<string>(), captured);
        Assert.False(await check.IndexGenerations.Where(value => value.Id == unrelated || value.Id == format2)
            .AnyAsync(value => value.RetiredAtUtc != null));
        Assert.False((await check.Vectors.SingleAsync(value => value.VectorId == foreign.VectorId)).IsDeleted);
    }

    [NativeSqlServerTheory]
    [InlineData("foreign-vectors")]
    [InlineData("foreign-stale-membership")]
    [InlineData("mixed-vectors")]
    [InlineData("owned-vectors")]
    [InlineData("foreign-empty")]
    [InlineData("ambiguous-empty")]
    [InlineData("owned-empty")]
    public async Task An_embed_artifact_alone_cannot_grant_cleanup_of_another_roots_draft(string draftShape)
    {
        var now = DateTimeOffset.UtcNow;
        var deleting = await SeedRootAsync("draft-pointer-owner", SourceRootState.Deleting, now);
        var foreign = await SeedRootAsync("draft-pointer-foreign", SourceRootState.Enabled, now);
        var operationId = await AddDeletionAsync(deleting, now);
        var generationId = Guid.NewGuid();
        var staleMembership = draftShape == "foreign-stale-membership";
        var otherGenerationId = Guid.NewGuid();
        var hasVectors = draftShape is "foreign-vectors" or "mixed-vectors" or "owned-vectors" || staleMembership;
        var owned = draftShape is "owned-empty" or "owned-vectors";
        await using (var seed = CreateContext())
        {
            seed.IndexGenerations.Add(new() { Id = generationId, ModelFingerprint = "source-deletion-test:1", Dimensions = 1,
                MetadataChecksum = new string('a', 64), VectorCount = draftShape == "mixed-vectors" ? 2 : hasVectors ? 1 : 0,
                CreatedAtUtc = now });
            if (staleMembership)
                seed.IndexGenerations.Add(new() { Id = otherGenerationId, ModelFingerprint = "source-deletion-test:1", Dimensions = 1,
                    MetadataChecksum = new string('b', 64), VectorCount = 1, CreatedAtUtc = now });
            await SaveEmbedPointerAsync(seed, deleting, draftShape is "owned-empty" or "ambiguous-empty");
            if (draftShape is "foreign-empty" or "ambiguous-empty")
                await SaveEmbedPointerAsync(seed, foreign, completed: true);
            await seed.SaveChangesAsync();
        }
        if (hasVectors)
        {
            if (draftShape is "mixed-vectors" or "owned-vectors")
                await AddVectorAsync(deleting, generationId, "owned draft vectors", now);
            if (!owned)
                await AddVectorAsync(foreign, generationId, "foreign draft vectors", now);
            var staleVector = staleMembership ? await AddVectorAsync(deleting, otherGenerationId, "stale member", now) : null;
            await using var seed = CreateContext();
            if (staleVector is not null)
            {
                seed.IndexGenerationVectors.Add(new() { GenerationId = generationId, VectorId = staleVector.VectorId });
                await seed.SaveChangesAsync();
            }
            await seed.PipelineRecords.Where(value => value.Id == foreign.RecordId)
                .ExecuteUpdateAsync(update => update.SetProperty(value => value.CompletionCriteriaMet, false));
        }

        var store = new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), TimeProvider.System);
        await AdvanceSqlToFilesAsync(store, operationId, stopAtCutover: true);
        await using var check = CreateContext();
        Assert.Equal(owned, await check.SourceDeletionCleanupItems.AnyAsync(target => target.SourceDeletionOperationId == operationId &&
            target.StorageKind == 2 && target.RelativePath == generationId.ToString("N")));
        if (!owned)
        {
            Assert.True(await check.IndexGenerations.AnyAsync(generation => generation.Id == generationId && generation.RetiredAtUtc == null));
            Assert.True(await check.PipelineRecords.AnyAsync(record => record.Id == foreign.RecordId && !record.IsDeleted));
        }

        async Task SaveEmbedPointerAsync(FluxKnowledgeDbContext context, SeededRoot source, bool completed)
        {
            var artifact = new ArtifactEntity { Id = Guid.NewGuid(), PipelineRecordId = source.RecordId, SourceRevision = 1,
                Stage = (int)PipelineStage.Embed, ContentHash = EmbedDraftDefaults.EmptyArtifactContentHash,
                ContentType = EmbedDraftDefaults.ArtifactContentType, SearchText = generationId.ToString("D"), CreatedAtUtc = now };
            context.Artifacts.Add(artifact);
            if (!completed) return;
            var job = await context.Jobs.SingleAsync(value => value.Id == source.JobId);
            job.Stage = (int)PipelineStage.Embed;
            job.Operation = PipelineOperations.Embed;
            job.PublicState = (int)PublicJobState.Completed;
            var delivery = await context.OutboxMessages.SingleAsync(value => value.JobId == job.Id);
            delivery.Stage = (int)PipelineStage.Embed;
            delivery.Operation = PipelineOperations.Embed;
            delivery.CompletedArtifactId = artifact.Id;
            delivery.DispatchedAtUtc = now;
        }
    }
}
