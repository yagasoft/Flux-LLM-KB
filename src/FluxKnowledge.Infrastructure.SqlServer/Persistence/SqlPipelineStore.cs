using System.Data;
using System.Text.Json;
using FluxKnowledge.Application.Gpu;
using FluxKnowledge.Application.Indexing;
using FluxKnowledge.Application.Pipeline;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Workers;
using FluxKnowledge.Domain.Common;
using FluxKnowledge.Domain.Jobs;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence;

public sealed class SqlPipelineStore(
    IDbContextFactory<FluxKnowledgeDbContext> contextFactory,
    TimeProvider timeProvider) : IRegistrationStore, IPipelineStageReader, IIndexGenerationStore
{
    public SqlPipelineStore(IDbContextFactory<FluxKnowledgeDbContext> contextFactory)
        : this(contextFactory, TimeProvider.System)
    {
    }

    public async ValueTask<RegistrationReceipt> RegisterAsync(
        Utf8FileRegistration registration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentException.ThrowIfNullOrWhiteSpace(registration.CanonicalPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(registration.RequestedBy);
        ValidateHash(registration.ContentHash);
        if (registration.CanonicalPath.Length > 768)
        {
            throw new ArgumentException(
                "The canonical local source path exceeds the SQL stable-key limit.",
                nameof(registration));
        }

        await using var executionContext = await contextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        var strategy = executionContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(
                async () =>
                {
                    await using var context = await contextFactory
                        .CreateDbContextAsync(cancellationToken)
                        .ConfigureAwait(false);
                    return await RegisterWithinTransactionAsync(
                            context,
                            registration,
                            cancellationToken)
                        .ConfigureAwait(false);
                })
            .ConfigureAwait(false);
    }

    private async Task<RegistrationReceipt> RegisterWithinTransactionAsync(
        FluxKnowledgeDbContext context,
        Utf8FileRegistration registration,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);

        var source = await context.SourceIdentities
            .FromSqlInterpolated(
                $"""
                 SELECT [Id], [SourceKind], [StableKey], [CreatedAtUtc]
                 FROM [SourceIdentities] WITH (UPDLOCK, HOLDLOCK)
                 WHERE [SourceKind] = N'local file'
                   AND [StableKey] = {registration.CanonicalPath}
                 """)
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        if (source is null)
        {
            source = new SourceIdentityEntity
            {
                Id = Guid.NewGuid(),
                SourceKind = "local file",
                StableKey = registration.CanonicalPath,
                CreatedAtUtc = now
            };
            context.SourceIdentities.Add(source);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        var latest = await context.PipelineRecords
            .Where(record => record.SourceIdentityId == source.Id)
            .OrderByDescending(record => record.Revision)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (latest is not null &&
            string.Equals(latest.ContentHash, registration.ContentHash, StringComparison.Ordinal))
        {
            var initialJob = await context.Jobs.SingleAsync(
                    job =>
                        job.PipelineRecordId == latest.Id &&
                        job.SourceRevision == latest.Revision &&
                        job.Stage == (int)PipelineStage.Extract &&
                        job.Operation == PipelineOperations.ExtractUtf8,
                    cancellationToken)
                .ConfigureAwait(false);
            var initialDispatch = await context.OutboxMessages.SingleAsync(
                    message =>
                        message.PipelineRecordId == latest.Id &&
                        message.SourceRevision == latest.Revision &&
                        message.Stage == (int)PipelineStage.Extract &&
                        message.Operation == PipelineOperations.ExtractUtf8 &&
                        message.DispatchGeneration == 0,
                    cancellationToken)
                .ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return CreateReceipt(latest, initialJob.Id, initialDispatch.Id, existing: true);
        }

        var recordId = Guid.NewGuid();
        var revision = latest?.Revision + 1 ?? 1;
        var record = new PipelineRecordEntity
        {
            Id = recordId,
            SourceIdentityId = source.Id,
            Revision = revision,
            ContentHash = registration.ContentHash,
            RootLineageRecordId = latest?.RootLineageRecordId ?? recordId,
            ParentRevisionRecordId = latest?.Id,
            CurrentStage = (int)PipelineStage.Extract,
            RegisteredAtUtc = now
        };
        context.PipelineRecords.Add(record);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var jobId = Guid.NewGuid();
        context.Jobs.Add(
            new JobEntity
            {
                Id = jobId,
                PipelineRecordId = recordId,
                SourceRevision = revision,
                Stage = (int)PipelineStage.Extract,
                Operation = PipelineOperations.ExtractUtf8,
                PublicState = (int)PublicJobState.WorkerQueued,
                DueAtUtc = now
            });
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var dispatchId = Guid.NewGuid();
        context.OutboxMessages.Add(
            new OutboxMessageEntity
            {
                Id = dispatchId,
                JobId = jobId,
                PipelineRecordId = recordId,
                SourceRevision = revision,
                Stage = (int)PipelineStage.Extract,
                Operation = PipelineOperations.ExtractUtf8,
                DispatchGeneration = 0,
                IdempotencyKey = CreateIdempotencyKey(
                    recordId,
                    revision,
                    PipelineStage.Extract,
                    0),
                DueAtUtc = now,
                CreatedAtUtc = now
            });
        context.AuditEvents.Add(new AuditEventEntity
        {
            PipelineRecordId = recordId, EventType = "pipeline record registered", Actor = registration.RequestedBy,
            DetailsJson = JsonSerializer.Serialize(new { registration.CanonicalPath, registration.SourceLabel, registration.ContentHash, Revision = revision }),
            OccurredAtUtc = now
        });
        OperatorEventAppender.Add(context, new OperatorEventDraft(
            "pipeline.registered", "pipeline", "information", registration.RequestedBy, now,
            PipelineRecordId: recordId, CorrelationId: $"pipeline:{recordId:N}:{revision}",
            Details: new { revision }));
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return CreateReceipt(record, jobId, dispatchId, existing: false);
    }

    public async ValueTask<PipelineStageSource> ReadStageSourceAsync(
        PipelineRecordId pipelineRecordId,
        long sourceRevision,
        PipelineStage stage,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipelineRecordId);
        await using var context = await contextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        var source = await (
                from record in context.PipelineRecords.AsNoTracking()
                join identity in context.SourceIdentities.AsNoTracking()
                    on record.SourceIdentityId equals identity.Id
                where record.Id == pipelineRecordId.Value &&
                      record.Revision == sourceRevision &&
                      !record.IsDeleted
                select new
                {
                    identity.StableKey,
                    record.ContentHash,
                    record.SourceRevisionId,
                    SourceClassification = record.SourceRevisionId == null
                        ? null
                        : context.SourceRevisions.Where(revision => revision.Id == record.SourceRevisionId.Value)
                            .Select(revision => revision.Classification).SingleOrDefault(),
                    SourceExtension = record.SourceRevisionId == null
                        ? null
                        : context.SourceRevisions.Where(revision => revision.Id == record.SourceRevisionId.Value)
                            .Select(revision => revision.Extension).SingleOrDefault()
                })
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (source is null)
        {
            throw new InvalidOperationException(
                "The claimed pipeline record revision no longer exists.");
        }

        string? inputText = null;
        string? inputDocumentMetadataJson = null;
        var inputIsNativeTranscript = false;
        if (stage > PipelineStage.Extract)
        {
            var inputStage = (PipelineStage)((int)stage - 1);
            var input = await context.Artifacts.AsNoTracking()
                .Where(
                    artifact =>
                        artifact.PipelineRecordId == pipelineRecordId.Value &&
                        artifact.SourceRevision == sourceRevision &&
                        artifact.Stage == (int)inputStage)
                .Select(artifact => new
                {
                    artifact.SearchText,
                    artifact.DocumentMetadataJson,
                    IsNativeTranscript = inputStage == PipelineStage.Extract && source.SourceRevisionId != null &&
                        context.OutboxMessages.Any(delivery => delivery.CompletedArtifactId == artifact.Id &&
                            delivery.DispatchedAtUtc != null && delivery.PipelineRecordId == artifact.PipelineRecordId &&
                            delivery.SourceRevision == artifact.SourceRevision && delivery.Stage == artifact.Stage &&
                            delivery.Operation == MediaTranscriptionGpuContracts.Operation &&
                            context.Jobs.Any(job => job.Id == delivery.JobId && job.PipelineRecordId == delivery.PipelineRecordId &&
                                job.SourceRevision == delivery.SourceRevision && job.Stage == delivery.Stage &&
                                job.Operation == MediaTranscriptionGpuContracts.Operation && job.PublicState == (int)PublicJobState.Completed))
                })
                .SingleOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            inputText = input?.SearchText;
            inputDocumentMetadataJson = input?.DocumentMetadataJson;
            inputIsNativeTranscript = input?.IsNativeTranscript == true;
        }

        return new PipelineStageSource(
            pipelineRecordId,
            sourceRevision,
            source.StableKey,
            source.ContentHash,
            inputText,
            source.SourceRevisionId is null ? null : new FluxKnowledge.Domain.Sources.SourceRevisionId(source.SourceRevisionId.Value),
            source.SourceClassification,
            source.SourceExtension,
            inputDocumentMetadataJson,
            inputIsNativeTranscript);
    }

    public async ValueTask<IReadOnlyList<CanonicalTextChunk>> ReadChunksAsync(
        PipelineRecordId pipelineRecordId,
        long sourceRevision,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await (
            from chunk in context.TextChunks.AsNoTracking()
            join artifact in context.Artifacts.AsNoTracking() on chunk.ArtifactId equals artifact.Id
            where artifact.PipelineRecordId == pipelineRecordId.Value &&
                  artifact.SourceRevision == sourceRevision &&
                  artifact.Stage == (int)PipelineStage.CanonicalIndex
            orderby chunk.Ordinal
            select new CanonicalTextChunk(chunk.Id, chunk.Ordinal, chunk.StartOffset, chunk.Length,
                chunk.Content, chunk.ContentHash, chunk.PassagePolicyFingerprint, chunk.ContextHeader))
            .ToListAsync(cancellationToken);
    }

    public async ValueTask<IReadOnlyList<CanonicalVector>> ReadVectorsAsync(
        Guid indexGenerationId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await (
            from membership in context.IndexGenerationVectors.AsNoTracking()
            join vector in context.Vectors.AsNoTracking() on membership.VectorId equals vector.VectorId
            where membership.GenerationId == indexGenerationId
            orderby vector.VectorId
            select new CanonicalVector(vector.VectorId, vector.TextChunkId,
                vector.ModelFingerprint, vector.Dimensions, vector.Values,
                vector.TextChunkContentHash, vector.PayloadChecksum,
                vector.SourceRevision))
            .ToListAsync(cancellationToken);
    }

    public async ValueTask<IReadOnlyList<CanonicalVector>> ReadEligibleVectorsAsync(
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await SqlPublishedPassageSelection.ReadVectorsAsync(context, cancellationToken);
    }

    public async ValueTask<IReadOnlyList<CanonicalVector>> ReadPublicationVectorsAsync(
        Guid draftGenerationId, CancellationToken cancellationToken) =>
        (await ReadPublicationSnapshotAsync(draftGenerationId, cancellationToken)).Vectors;

    public async ValueTask<IndexPublicationSnapshot> ReadPublicationSnapshotAsync(
        Guid draftGenerationId, CancellationToken cancellationToken)
    {
        await using var executionContext = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await executionContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
            return await ReadPublicationVectorsWithinTransactionAsync(context, draftGenerationId, cancellationToken);
        });
    }

    private async Task<IndexPublicationSnapshot> ReadPublicationVectorsWithinTransactionAsync(
        FluxKnowledgeDbContext context, Guid draftGenerationId, CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await SqlPublishedPassageSelection.AcquireFenceAsync(context, cancellationToken);
        if (await context.IndexState.Where(value => value.Id == 1).Select(value => value.RequiredIndexFormat).SingleAsync(cancellationToken) != 1)
            throw new InvalidOperationException("legacy-publication-format-not-admitted");
        var expectedStamp = await SqlPublishedPassageSelection.ReadStampAsync(context, cancellationToken);
        var previousMembership = await SqlPublishedPassageSelection.ReadVectorIdsAsync(context, cancellationToken);
        var appendBase = await ReadPublicationBaseAsync(context, expectedStamp, previousMembership, cancellationToken);
        await PreviewDraftAsync(context, draftGenerationId, timeProvider.GetUtcNow(), cancellationToken);
        var vectors = await SqlPublishedPassageSelection.ReadVectorsAsync(context, cancellationToken);
        var publishedStamp = expectedStamp with
        {
            CorpusVersion = checked(expectedStamp.CorpusVersion +
                (previousMembership.SequenceEqual(vectors.Select(vector => vector.VectorId)) ? 0 : 1))
        };
        // Preview invokes the commit selection, including branch precedence and retirement,
        // but rolls back every mutation before returning detached immutable vector data.
        await transaction.RollbackAsync(cancellationToken);
        return new IndexPublicationSnapshot(vectors, expectedStamp, publishedStamp, appendBase);
    }

    internal static async Task PreviewDraftAsync(FluxKnowledgeDbContext context, Guid draftGenerationId,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var origin = await ResolveDraftOriginAsync(context, draftGenerationId, cancellationToken);
        if (origin is { } originId)
        {
            var record = await context.PipelineRecords.SingleAsync(record => record.Id == originId, cancellationToken);
            if (!record.CompletionCriteriaMet)
            {
                if (record.IsDeleted || record.CurrentStage != (int)PipelineStage.Publish)
                    throw new InvalidOperationException("The publication draft is no longer publishable.");
                // Withdrawal may happen after worker preflight. Check the exact source
                // again under the same fence used to select the publication snapshot.
                if (record.RepositoryRecoveryBindingJson is not null || await (from source in context.SourceRevisions
                    join root in context.SourceRootConfigurations on source.SourceRootId equals root.Id
                    where source.Id == record.SourceRevisionId && root.CrawlMode == (int)Domain.Sources.SourceDiscoveryMode.GitTracked
                    select source.Id).AnyAsync(cancellationToken))
                {
                    var draftReference = draftGenerationId.ToString("D");
                    var job = await (from draft in context.IndexGenerations
                        from parent in context.OutboxMessages
                        join completed in context.Artifacts on parent.CompletedArtifactId equals completed.Id
                        join producer in context.Jobs on parent.JobId equals producer.Id
                        join publication in context.OutboxMessages on new { parent.PipelineRecordId, parent.SourceRevision } equals new { publication.PipelineRecordId, publication.SourceRevision }
                        join current in context.Jobs on publication.JobId equals current.Id
                        where draft.Id == draftGenerationId && parent.PipelineRecordId == record.Id && parent.SourceRevision == record.Revision &&
                            (draft.EmbeddingJobId == null || draft.EmbeddingJobId == parent.JobId) && parent.DispatchedAtUtc != null &&
                            completed.PipelineRecordId == record.Id && completed.SourceRevision == record.Revision && completed.Stage == (int)PipelineStage.Embed &&
                            completed.ContentType == EmbedDraftDefaults.ArtifactContentType && completed.SearchText == draftReference &&
                            producer.PipelineRecordId == record.Id && producer.SourceRevision == record.Revision && producer.Stage == (int)PipelineStage.Embed &&
                            producer.Operation == PipelineOperations.Embed && producer.PublicState == (int)Domain.Jobs.PublicJobState.Completed &&
                            parent.Stage == (int)PipelineStage.Embed && parent.Operation == PipelineOperations.Embed &&
                            publication.DispatchGeneration == parent.DispatchGeneration + 1 && publication.Stage == (int)PipelineStage.Publish && publication.Operation == PipelineOperations.Publish &&
                            current.PipelineRecordId == record.Id && current.SourceRevision == record.Revision && current.Stage == (int)PipelineStage.Publish && current.Operation == PipelineOperations.Publish
                        select current).SingleAsync(cancellationToken);
                    await SqlRepositoryWorkRecovery.ValidateAsync(context, job, now, cancellationToken);
                }
                await SqlStageTransitionStore.PublishDocumentIfApplicableAsync(context, record, now, cancellationToken);
                record.CompletionCriteriaMet = true;
                await context.SaveChangesAsync(cancellationToken);
            }
        }
    }

    internal static async Task<Guid?> ResolveDraftOriginAsync(FluxKnowledgeDbContext context, Guid draftGenerationId, CancellationToken cancellationToken)
    {
        var origins = await (from vector in context.Vectors join chunk in context.TextChunks on vector.TextChunkId equals chunk.Id
            join artifact in context.Artifacts on chunk.ArtifactId equals artifact.Id where vector.IndexGenerationId == draftGenerationId
            select artifact.PipelineRecordId).Distinct().ToArrayAsync(cancellationToken);
        if (origins.Length > 1) throw new InvalidOperationException("A publication draft spans multiple pipeline records.");
        if (origins.Length == 1) return origins[0];
        return await EmptyDraftOrigins(context, draftGenerationId).SingleOrDefaultAsync(cancellationToken);
    }

    internal static IQueryable<Guid?> EmptyDraftOrigins(FluxKnowledgeDbContext context, Guid draftGenerationId)
        => EmptyDraftOrigins(context, context.IndexGenerations.Where(draft => draft.Id == draftGenerationId))
            .Select(origin => (Guid?)origin.RecordId);

    internal sealed record EmptyDraftOrigin(Guid DraftId, Guid RecordId);

    internal static IQueryable<EmptyDraftOrigin> EmptyDraftOrigins(FluxKnowledgeDbContext context,
        IQueryable<IndexGenerationEntity> drafts)
    {
        // An empty draft still belongs to a real source. Prove its completed Embed delivery rather than treating it as a general rebuild.
        return (from draft in drafts
            from delivery in context.OutboxMessages join artifact in context.Artifacts on delivery.CompletedArtifactId equals artifact.Id
            join job in context.Jobs on delivery.JobId equals job.Id join record in context.PipelineRecords on artifact.PipelineRecordId equals record.Id
            where draft.VectorCount == 0 && draft.IndexPath == string.Empty && draft.ValidatedAtUtc == null &&
                record.CheckpointSupersededAtUtc == null &&
                artifact.Stage == (int)PipelineStage.Embed && artifact.ContentType == EmbedDraftDefaults.ArtifactContentType &&
                artifact.SearchText == draft.Id.ToString().ToLower() &&
                artifact.ContentHash == EmbedDraftDefaults.EmptyArtifactContentHash && artifact.SourceRevision == record.Revision &&
                delivery.Stage == (int)PipelineStage.Embed && delivery.Operation == PipelineOperations.Embed && delivery.DispatchedAtUtc != null &&
                delivery.PipelineRecordId == record.Id && delivery.SourceRevision == record.Revision &&
                job.PipelineRecordId == record.Id && job.SourceRevision == record.Revision && job.Stage == (int)PipelineStage.Embed &&
                job.Operation == PipelineOperations.Embed && job.PublicState == (int)Domain.Jobs.PublicJobState.Completed &&
                (draft.EmbeddingJobId == null || draft.EmbeddingJobId == job.Id) &&
                !context.TextChunks.Any(chunk => context.Artifacts.Any(canonical => canonical.Id == chunk.ArtifactId &&
                    canonical.PipelineRecordId == record.Id && canonical.SourceRevision == record.Revision && canonical.Stage == (int)PipelineStage.CanonicalIndex))
            select new EmptyDraftOrigin(draft.Id, record.Id)).Distinct();
    }

    private static async Task<IndexGenerationBaseSnapshot?> ReadPublicationBaseAsync(FluxKnowledgeDbContext context,
        CorpusPublicationStamp expectedStamp, IReadOnlyList<long> publishedMembership, CancellationToken cancellationToken)
    {
        var generation = await (from state in context.IndexState.AsNoTracking()
            join candidate in context.IndexGenerations.AsNoTracking() on state.ActiveIndexGenerationId equals (Guid?)candidate.Id
            where state.Id == 1 && state.CorpusRebuildOperationId == null && candidate.RetiredAtUtc == null &&
                candidate.ValidatedAtUtc != null && candidate.IndexPath != string.Empty && candidate.VectorCount > 0 &&
                candidate.CorpusEpoch == expectedStamp.CorpusEpoch && candidate.CorpusVersion == expectedStamp.CorpusVersion
            select candidate).SingleOrDefaultAsync(cancellationToken);
        if (generation is null) return null;
        var membership = await context.IndexGenerationVectors.AsNoTracking().Where(value => value.GenerationId == generation.Id)
            .OrderBy(value => value.VectorId).Select(value => value.VectorId).ToArrayAsync(cancellationToken);
        if (generation.VectorCount != membership.Length || !publishedMembership.SequenceEqual(membership)) return null;
        return new(new(generation.Id, generation.ModelFingerprint, generation.Dimensions, generation.IndexPath,
            generation.MetadataChecksum, generation.VectorCount, expectedStamp), membership);
    }

    public async ValueTask<IndexGenerationDescriptor?> GetGenerationAsync(
        Guid indexGenerationId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.IndexGenerations.AsNoTracking()
            .Where(generation => generation.Id == indexGenerationId && generation.RetiredAtUtc == null)
            .Select(generation => new IndexGenerationDescriptor(generation.Id,
                generation.ModelFingerprint, generation.Dimensions, generation.IndexPath,
                generation.MetadataChecksum, generation.VectorCount,
                generation.CorpusEpoch.HasValue && generation.CorpusVersion.HasValue
                    ? new CorpusPublicationStamp(generation.CorpusEpoch.Value, generation.CorpusVersion.Value) : null,
                generation.FormatVersion, generation.SegmentCount))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async ValueTask<Guid?> GetActiveGenerationIdAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.IndexState.AsNoTracking()
            .Where(state => state.Id == 1)
            .Select(state => state.ActiveIndexGenerationId)
            .SingleAsync(cancellationToken);
    }

    public async ValueTask UpdateGenerationMetadataAsync(
        IndexGenerationDescriptor generation,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.IndexGenerations.SingleOrDefaultAsync(
            candidate => candidate.Id == generation.Id, cancellationToken);
        if (entity is null)
        {
            entity = new IndexGenerationEntity { Id = generation.Id, CreatedAtUtc = timeProvider.GetUtcNow(),
                CorpusEpoch = generation.CorpusStamp?.CorpusEpoch, CorpusVersion = generation.CorpusStamp?.CorpusVersion };
            context.IndexGenerations.Add(entity);
        }
        else if (entity.CorpusEpoch != generation.CorpusStamp?.CorpusEpoch || entity.CorpusVersion != generation.CorpusStamp?.CorpusVersion)
        {
            throw new IndexGenerationStaleException("Generation metadata updates cannot change the immutable corpus stamp.");
        }
        entity.ModelFingerprint = generation.ModelFingerprint;
        entity.Dimensions = generation.Dimensions;
        entity.IndexPath = generation.IndexPath;
        entity.MetadataChecksum = generation.MetadataChecksum;
        entity.VectorCount = generation.VectorCount;
        entity.FormatVersion = generation.FormatVersion;
        entity.SegmentCount = generation.SegmentCount;
        entity.ValidatedAtUtc = timeProvider.GetUtcNow();
        await context.SaveChangesAsync(cancellationToken);
    }

    internal static string CreateIdempotencyKey(
        Guid pipelineRecordId,
        long sourceRevision,
        PipelineStage stage,
        long dispatchGeneration) =>
        $"{pipelineRecordId:N}:{sourceRevision}:{stage}:{dispatchGeneration}";

    private static RegistrationReceipt CreateReceipt(
        PipelineRecordEntity record,
        Guid jobId,
        Guid dispatchId,
        bool existing) =>
        new(
            new PipelineRecordId(record.Id),
            new JobId(jobId),
            new DispatchMessageId(dispatchId),
            record.Revision,
            record.ContentHash,
            new PipelineRecordId(record.RootLineageRecordId),
            record.ParentRevisionRecordId is { } parentId
                ? new PipelineRecordId(parentId)
                : null,
            existing);

    private static void ValidateHash(string contentHash)
    {
        if (contentHash.Length != 64 ||
            contentHash.Any(
                character =>
                    character is not (>= '0' and <= '9') and
                    not (>= 'a' and <= 'f')))
        {
            throw new ArgumentException(
                "Content hash must be a lower-case SHA-256 value.",
                nameof(contentHash));
        }
    }
}
