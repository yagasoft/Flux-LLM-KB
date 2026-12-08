using System.Data;
using System.Text.Json;
using FluxKnowledge.Application.Documents;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Application.Indexing;
using FluxKnowledge.Application.Pipeline;
using FluxKnowledge.Application.Gpu;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Workers;
using FluxKnowledge.Domain.Common;
using FluxKnowledge.Domain.Jobs;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Configurations;
using FluxKnowledge.Infrastructure.SqlServer.Search;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence;

public sealed partial class SqlStageTransitionStore : IStageTransitionStore
{
    public async ValueTask ValidateRepositorySourceAsync(StageWorkItem work, CancellationToken cancellationToken)
    {
        await using var executionContext = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await executionContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        await SqlPublishedPassageSelection.AcquireFenceAsync(context, cancellationToken).ConfigureAwait(false);
        var job = await context.Jobs.AsNoTracking().SingleAsync(value => value.Id == work.Job.JobId.Value, cancellationToken).ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();
        if (job.PipelineRecordId != work.Job.PipelineRecordId.Value || job.SourceRevision != work.Job.SourceRevision ||
            job.Stage != (int)work.Job.Stage || job.Operation != work.Job.Operation ||
            job.PublicState != (int)PublicJobState.WorkerProcessing || job.LeaseOwner != work.Job.LeaseOwner ||
            job.LeaseGeneration != work.Job.LeaseGeneration || job.LeaseExpiresAtUtc is null || job.LeaseExpiresAtUtc <= now ||
            !await context.OutboxMessages.AnyAsync(value => value.Id == work.DispatchMessage.DispatchMessageId.Value &&
                value.JobId == job.Id && value.PipelineRecordId == job.PipelineRecordId && value.SourceRevision == job.SourceRevision &&
                value.Stage == job.Stage && value.Operation == job.Operation && value.DispatchedAtUtc == null &&
                value.IdempotencyKey == work.DispatchMessage.IdempotencyKey && value.DispatchGeneration == work.DispatchMessage.DispatchGeneration &&
                value.LeaseOwner == work.DispatchMessage.LeaseOwner && value.LeaseGeneration == work.DispatchMessage.LeaseGeneration &&
                value.LeaseExpiresAtUtc > now, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Repository preflight lost its worker lease.");
        await SqlRepositoryWorkRecovery.ValidateAsync(context, job, _timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        await SqlRepositoryWorkRecovery.ValidateRecoveredGpuPublicationAsync(context, job, _embeddingRuntime, cancellationToken).ConfigureAwait(false);
        await SqlSourceWorkEligibility.RequireAsync(context, job.PipelineRecordId, cancellationToken, _sourceAdmission).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }
    private readonly IDbContextFactory<FluxKnowledgeDbContext> _contextFactory;
    private readonly IStageTransitionFailureInjector? _failureInjector;
    private readonly TimeProvider _timeProvider;
    private readonly Application.Gpu.EmbeddingGpuRuntime? _embeddingRuntime;
    private readonly ISourceWorkAdmission? _sourceAdmission;
    private readonly ICorpusAnnPreparationSignal? _annPreparation;

    public SqlStageTransitionStore(
        IDbContextFactory<FluxKnowledgeDbContext> contextFactory,
        IStageTransitionFailureInjector? failureInjector,
        TimeProvider timeProvider, Application.Gpu.EmbeddingGpuRuntime? embeddingRuntime = null, ISourceWorkAdmission? sourceAdmission = null,
        ICorpusAnnPreparationSignal? annPreparation = null)
    {
        _contextFactory = contextFactory;
        _failureInjector = failureInjector;
        _timeProvider = timeProvider;
        _embeddingRuntime = embeddingRuntime;
        _sourceAdmission = sourceAdmission;
        _annPreparation = annPreparation;
    }

    public SqlStageTransitionStore(
        IDbContextFactory<FluxKnowledgeDbContext> contextFactory,
        IStageTransitionFailureInjector? failureInjector = null, ISourceWorkAdmission? sourceAdmission = null)
        : this(contextFactory, failureInjector, TimeProvider.System, sourceAdmission: sourceAdmission)
    {
    }

    public async ValueTask<StageTransitionResult> TransitionAsync(
        StageTransitionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);
        await using var executionContext = await _contextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        var strategy = executionContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(
                async () =>
                {
                    await using var context = await _contextFactory
                        .CreateDbContextAsync(cancellationToken)
                        .ConfigureAwait(false);
                    return await TransitionWithinTransactionAsync(
                            context,
                            request,
                            cancellationToken)
                        .ConfigureAwait(false);
                })
            .ConfigureAwait(false);
    }

    private async Task<StageTransitionResult> TransitionWithinTransactionAsync(
        FluxKnowledgeDbContext context,
        StageTransitionRequest request,
        CancellationToken cancellationToken)
    {
        var repositoryWork = await (from record in context.PipelineRecords
            join source in context.SourceRevisions on record.SourceRevisionId equals source.Id
            join root in context.SourceRootConfigurations on source.SourceRootId equals root.Id
            where record.Id == request.CurrentJob.PipelineRecordId.Value &&
                (record.RepositoryRecoveryBindingJson != null || root.CrawlMode == (int)SourceDiscoveryMode.GitTracked)
            select record.Id).AnyAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await context.Database
            .BeginTransactionAsync(
                request.IndexingOutput?.ActivateGeneration is null && request.IndexingOutput?.UsePersistedEmbeddingDraft != true && request.Artifact.Stage != PipelineStage.Publish &&
                request.CurrentJob.Operation != PipelineOperations.ExtractVisio && !repositoryWork
                    ? IsolationLevel.ReadCommitted
                    : IsolationLevel.Serializable,
                cancellationToken)
            .ConfigureAwait(false);

        if (request.Artifact.Stage == PipelineStage.Publish || request.IndexingOutput?.ActivateGeneration is not null)
            await SqlSegmentedIndexStore.AcquireSharedTransactionAsync(context, cancellationToken).ConfigureAwait(false);
        await SqlPublishedPassageSelection.AcquireFenceAsync(context, cancellationToken).ConfigureAwait(false);

        var validated = await ValidateClaimAsync(context, request, cancellationToken)
            .ConfigureAwait(false);
        if (validated.DispatchMessage.DispatchedAtUtc is not null)
        {
            var existing = await ReadExistingTransitionAsync(
                    context,
                    request,
                    cancellationToken)
                .ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return existing;
        }

        await SqlCorpusRebuildStore.ValidateMaintenanceJobAsync(context, request.CurrentJob.JobId.Value, cancellationToken).ConfigureAwait(false);
        await SqlSourceWorkEligibility.RequireAsync(context, request.CurrentJob.PipelineRecordId.Value, cancellationToken, _sourceAdmission).ConfigureAwait(false);

        if (request.IndexingOutput?.UsePersistedEmbeddingDraft == true)
        {
            if (request.Artifact.Stage != PipelineStage.Embed || request.IndexingOutput.IndexGenerationId is not { } draftId ||
                request.IndexingOutput.Vectors is not null || request.IndexingOutput.Chunks is not null ||
                request.Artifact.ContentType != EmbedDraftDefaults.ArtifactContentType || request.Artifact.SearchText != draftId.ToString("D"))
                throw new InvalidOperationException("embedding-checkpoint-seal-invalid");
            var work = new Application.Workers.StageWorkItem(request.DispatchMessage, request.CurrentJob);
            await SqlEmbeddingCheckpointStore.ValidateClaimAsync(context, work, _timeProvider.GetUtcNow(), cancellationToken, _sourceAdmission).ConfigureAwait(false);
            var draft = await context.IndexGenerations.SingleAsync(value => value.Id == draftId, cancellationToken).ConfigureAwait(false);
            var epoch = (await SqlPublishedPassageSelection.ReadStampAsync(context, cancellationToken).ConfigureAwait(false)).CorpusEpoch;
            SqlEmbeddingCheckpointStore.ValidateDraft(draft, work, new(request.IndexingOutput.ModelFingerprint!, draft.Dimensions), epoch);
            if (await SqlEmbeddingCheckpointStore.ReadCompletedChecksumAsync(context, draft, work, cancellationToken).ConfigureAwait(false) != request.Artifact.ContentHash)
                throw new InvalidOperationException("embedding-checkpoint-seal-checksum-invalid");
        }

        IndexStateEntity? publicationState = null;
        IndexPublicationCandidateEntity? segmentedCandidate = null;
        IReadOnlyList<long>? previousPublishedIds = null;
        if (request.Artifact.Stage == PipelineStage.Publish || request.IndexingOutput?.ActivateGeneration is not null)
        {
            publicationState = await context.IndexState.SingleAsync(state => state.Id == 1, cancellationToken).ConfigureAwait(false);
            var stamp = new CorpusPublicationStamp(publicationState.CorpusEpoch, publicationState.CorpusVersion);
            if (request.IndexingOutput?.ActivateGeneration is { } activating &&
                (request.IndexingOutput.ExpectedCorpusStamp is null || activating.CorpusStamp is null))
                throw new PublicationSnapshotConflictException("New generation activation requires expected and publication corpus stamps.");
            if (request.IndexingOutput?.ExpectedCorpusStamp is { } expectedStamp && expectedStamp != stamp)
                throw new PublicationSnapshotConflictException("The corpus epoch or version changed; rebuild the publication candidate.");
            if (publicationState.RequiredIndexFormat == 2)
            {
                if (request.IndexingOutput?.ActivateGeneration is not { FormatVersion: 2 } segmented ||
                    request.IndexingOutput.SegmentedCandidateId is not { } candidateId)
                    throw new InvalidOperationException("segmented-publication-candidate-required");
                segmentedCandidate = await SqlSegmentedIndexStore.ValidateActivationBeforeAsync(context, candidateId, segmented,
                    request.CurrentJob.PipelineRecordId.Value, request.CurrentJob.SourceRevision, cancellationToken).ConfigureAwait(false);
            }
            else if (publicationState.RequiredIndexFormat == 1 && request.IndexingOutput?.ActivateGeneration?.FormatVersion is null or 1)
                previousPublishedIds = await SqlPublishedPassageSelection.ReadVectorIdsAsync(context, cancellationToken).ConfigureAwait(false);
            else throw new InvalidOperationException("index-publication-format-mismatch");
        }

        if (request.CurrentJob.Operation == PipelineOperations.ExtractVisio)
        {
            var now = _timeProvider.GetUtcNow();
            if (validated.DispatchMessage.LeaseExpiresAtUtc <= now ||
                !await context.Jobs.AnyAsync(job => job.Id == request.CurrentJob.JobId.Value &&
                    job.LeaseExpiresAtUtc > now, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("visio-lease-expired");
            }
            var eligible = await (from input in context.SourceRevisions
                join owner in context.SourceRevisions on input.ParentSourceRevisionId equals owner.Id
                join root in context.SourceRootConfigurations on owner.SourceRootId equals root.Id
                where input.Id == validated.PipelineRecord.SourceRevisionId && input.SourceRootId == owner.SourceRootId &&
                    input.SuppressedAtUtc == null && owner.SuppressedAtUtc == null &&
                    root.State == (int)SourceRootState.Enabled
                select input.Id).AnyAsync(cancellationToken).ConfigureAwait(false);
            if (!eligible)
            {
                throw new InvalidOperationException("visio-source-unavailable");
            }
            if (RevalidateVisioBinding is not null &&
                !await RevalidateVisioBinding(context, cancellationToken).ConfigureAwait(false))
                throw new SourceWorkDeferredException();
        }

        var artifact = new ArtifactEntity
        {
            Id = request.Artifact.Id,
            PipelineRecordId = request.CurrentJob.PipelineRecordId.Value,
            SourceRevision = request.CurrentJob.SourceRevision,
            Stage = (int)request.Artifact.Stage,
            ContentHash = request.Artifact.ContentHash,
            ContentType = request.Artifact.ContentType,
            SearchText = request.Artifact.SearchText,
            DocumentMetadataJson = request.Artifact.DocumentMetadataJson,
            CreatedAtUtc = request.Artifact.CreatedAtUtc
        };
        context.Artifacts.Add(artifact);
        await WriteIndexingOutputAsync(context, request, artifact, validated.PipelineRecord.RepositoryRecoveryBindingJson is not null, cancellationToken).ConfigureAwait(false);
        if (request.IndexingOutput?.DisclosureProof is { } proof)
        {
            if (request.Artifact.Stage != PipelineStage.CanonicalIndex)
                throw new InvalidOperationException("code-disclosure-proof-stage-invalid");
            SqlCodeDisclosureProofStore.Validate(proof, request.Artifact.Id, request.Artifact.ContentHash,
                request.Artifact.SearchText.Length, request.Artifact.SearchText);
            SqlCodeDisclosureProofStore.Append(context, proof);
        }
        context.AuditEvents.Add(
            new AuditEventEntity
            {
                PipelineRecordId = request.CurrentJob.PipelineRecordId.Value,
                EventType = "pipeline stage completed",
                Actor = request.Actor,
                DetailsJson = JsonSerializer.Serialize(
                    new
                    {
                        Stage = request.Artifact.Stage.ToString(),
                        request.DispatchMessage.IdempotencyKey,
                        ArtifactId = request.Artifact.Id
                    }),
                OccurredAtUtc = _timeProvider.GetUtcNow()
            });
        OperatorEventAppender.Add(context, new OperatorEventDraft(
            "pipeline.stage_completed", "pipeline", "information", request.Actor, _timeProvider.GetUtcNow(),
            PipelineRecordId: request.CurrentJob.PipelineRecordId.Value,
            CorrelationId: $"pipeline:{request.CurrentJob.PipelineRecordId.Value:N}:{request.CurrentJob.SourceRevision}",
            Details: new { stage = request.Artifact.Stage.ToString() }));
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        if (_failureInjector is not null)
        {
            await _failureInjector.AfterArtifactWrittenAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var completed = await context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 UPDATE [Jobs]
                 SET [PublicState] = {(int)PublicJobState.Completed},
                     [LeaseOwner] = NULL,
                     [LeaseExpiresAtUtc] = NULL,
                     [Reason] = NULL,
                     [ErrorDetails] = NULL
                 WHERE [Id] = {request.CurrentJob.JobId.Value}
                   AND [PipelineRecordId] = {request.CurrentJob.PipelineRecordId.Value}
                   AND [SourceRevision] = {request.CurrentJob.SourceRevision}
                   AND [PublicState] = {(int)PublicJobState.WorkerProcessing}
                   AND [LeaseOwner] = {request.CurrentJob.LeaseOwner}
                   AND [LeaseGeneration] = {request.CurrentJob.LeaseGeneration};
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (completed != 1)
        {
            throw new InvalidOperationException(
                "The current Job lease was lost before the stage transition completed.");
        }

        if (request.Artifact.Stage == PipelineStage.Publish && request.NextStage is null)
        {
            var now = _timeProvider.GetUtcNow();
            await PublishDocumentIfApplicableAsync(context, validated.PipelineRecord, now, cancellationToken).ConfigureAwait(false);
            var completingActivities = await context.SourceActivities
                .Include(value => value.SourceRevision)
                .Where(value => value.ResultingPipelineRecordId == request.CurrentJob.PipelineRecordId.Value &&
                    value.ResultingPipelineRecordRevision == request.CurrentJob.SourceRevision &&
                    (value.State == (int)SourceActivityState.Pending || value.State == (int)SourceActivityState.Running ||
                     value.State == (int)SourceActivityState.FailedRetryable || value.State == (int)SourceActivityState.DeferredUnsupported))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 UPDATE [SourceActivities]
                 SET [State] = {(int)SourceActivityState.Completed},
                     [Reason] = NULL,
                     [UpdatedAtUtc] = {now}
                 WHERE [ResultingPipelineRecordId] = {request.CurrentJob.PipelineRecordId.Value}
                   AND [ResultingPipelineRecordRevision] = {request.CurrentJob.SourceRevision}
                   AND [State] IN (
                       {(int)SourceActivityState.Pending},
                       {(int)SourceActivityState.Running},
                       {(int)SourceActivityState.FailedRetryable},
                       {(int)SourceActivityState.DeferredUnsupported});
                 """, cancellationToken).ConfigureAwait(false);
            foreach (var activity in completingActivities)
            {
                OperatorEventAppender.Add(context, new OperatorEventDraft(
                    "activity.completed", "activity", "information", request.Actor, now,
                    PipelineRecordId: request.CurrentJob.PipelineRecordId.Value, SourceRootId: activity.SourceRevision.SourceRootId,
                    SourceRevisionId: activity.SourceRevisionId, SourceActivityId: activity.Id,
                    CorrelationId: $"source:{activity.SourceRevisionId:N}", Details: new { stage = "Publish" }));
            }
        }

        if (request.NextStage is null && request.Artifact.Stage == PipelineStage.Extract &&
            request.CurrentJob.Operation == MediaTranscriptionGpuContracts.Operation &&
            request.Artifact.ContentType == MediaTranscriptionGpuContracts.SidecarReceiptContentType)
        {
            var now = _timeProvider.GetUtcNow();
            await context.SourceActivities.Where(activity =>
                activity.ResultingPipelineRecordId == request.CurrentJob.PipelineRecordId.Value &&
                activity.ResultingPipelineRecordRevision == request.CurrentJob.SourceRevision &&
                activity.SourceRevisionId == validated.PipelineRecord.SourceRevisionId &&
                activity.ActivityKind == (int)SourceActivityKind.MediaTranscription &&
                activity.ProcessorVersion == MediaTranscriptionDiscoveryOptions.ProcessorVersion &&
                activity.DescriptorFingerprint == MediaTranscriptionDiscoveryOptions.DescriptorFingerprint &&
                activity.InputFingerprint == request.Artifact.ContentHash &&
                (activity.State == (int)SourceActivityState.Pending ||
                 activity.State == (int)SourceActivityState.Running ||
                 activity.State == (int)SourceActivityState.FailedRetryable))
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.State, (int)SourceActivityState.Completed)
                    .SetProperty(row => row.Reason, "transcription-sidecar-saved")
                    .SetProperty(row => row.UpdatedAtUtc, now), cancellationToken).ConfigureAwait(false);
        }

        JobId? nextJobId = null;
        DispatchMessageId? nextDispatchMessageId = null;
        if (request.NextStage is { } nextStage)
        {
            var nextJobGuid = Guid.NewGuid();
            nextJobId = new JobId(nextJobGuid);
            context.Jobs.Add(
                new JobEntity
                {
                    Id = nextJobGuid,
                    PipelineRecordId = request.CurrentJob.PipelineRecordId.Value,
                    SourceRevision = request.CurrentJob.SourceRevision,
                    Stage = (int)nextStage,
                    Operation = request.NextOperation!,
                    PublicState = (int)PublicJobState.WorkerQueued,
                    DueAtUtc = _timeProvider.GetUtcNow()
                });
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            var nextDispatchGuid = Guid.NewGuid();
            nextDispatchMessageId = new DispatchMessageId(nextDispatchGuid);
            var nextGeneration = request.DispatchMessage.DispatchGeneration + 1;
            context.OutboxMessages.Add(
                new OutboxMessageEntity
                {
                    Id = nextDispatchGuid,
                    JobId = nextJobGuid,
                    PipelineRecordId = request.CurrentJob.PipelineRecordId.Value,
                    SourceRevision = request.CurrentJob.SourceRevision,
                    Stage = (int)nextStage,
                    Operation = request.NextOperation!,
                    DispatchGeneration = nextGeneration,
                    IdempotencyKey = SqlPipelineStore.CreateIdempotencyKey(
                        request.CurrentJob.PipelineRecordId.Value,
                        request.CurrentJob.SourceRevision,
                        nextStage,
                        nextGeneration),
                    DueAtUtc = _timeProvider.GetUtcNow(),
                    CreatedAtUtc = _timeProvider.GetUtcNow()
                });
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            validated.PipelineRecord.CurrentStage = (int)nextStage;
        }
        else
        {
            validated.PipelineRecord.CurrentStage = (int)request.Artifact.Stage;
        }
        if (PipelineCompletionCriteria.IsMet(request.Artifact.Stage, request.NextStage))
        {
            validated.PipelineRecord.CompletionCriteriaMet = true;
        }

        if (segmentedCandidate is not null)
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await SqlSegmentedIndexStore.ActivateAsync(context, segmentedCandidate, publicationState!, _timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        }
        else if (publicationState is not null)
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var publishedIds = await SqlPublishedPassageSelection.ReadVectorIdsAsync(context, cancellationToken).ConfigureAwait(false);
            if (!previousPublishedIds!.SequenceEqual(publishedIds))
            {
                publicationState.CorpusVersion = checked(publicationState.CorpusVersion + 1);
                publicationState.UpdatedAtUtc = _timeProvider.GetUtcNow();
            }
        }

        if (segmentedCandidate is null && request.IndexingOutput?.ActivateGeneration is { } activeGeneration)
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var expectedMembership = request.IndexingOutput.ActivateMembership
                ?? throw new ArgumentException("An active generation requires an immutable vector membership snapshot.", nameof(request));
            var currentMembership = await SqlPublishedPassageSelection.ReadVectorsAsync(context, cancellationToken)
                .ConfigureAwait(false);
            if (activeGeneration.CorpusStamp is { } generationStamp && generationStamp !=
                    new CorpusPublicationStamp(publicationState!.CorpusEpoch, publicationState.CorpusVersion) ||
                !SameSnapshot(expectedMembership, currentMembership) ||
                !string.Equals(activeGeneration.MetadataChecksum,
                    ComputeSnapshotChecksum(activeGeneration.ModelFingerprint, activeGeneration.Dimensions, expectedMembership),
                    StringComparison.Ordinal))
            {
                throw new PublicationSnapshotConflictException("The publication snapshot changed; rebuild the candidate before committing.");
            }

            await EnsureGenerationExistsAsync(context, activeGeneration, cancellationToken)
                .ConfigureAwait(false);
            var existingGeneration = await context.IndexGenerations.AsNoTracking()
                .SingleAsync(generation => generation.Id == activeGeneration.Id, cancellationToken)
                .ConfigureAwait(false);
            if (!SameGeneration(existingGeneration, activeGeneration))
            {
                throw new IndexGenerationStaleException(
                    "The immutable generation ID already has incompatible SQL metadata.");
            }

            var existingMembership = await context.IndexGenerationVectors.AsNoTracking()
                .Where(membership => membership.GenerationId == activeGeneration.Id)
                .Select(membership => membership.VectorId).OrderBy(vectorId => vectorId)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            if (existingMembership.Count > 0 && !existingMembership.SequenceEqual(currentMembership.Select(vector => vector.VectorId)))
            {
                throw new IndexGenerationStaleException(
                    "The immutable generation ID already has incompatible SQL membership.");
            }

            await EnsureMembershipExistsAsync(context, activeGeneration.Id, currentMembership, cancellationToken)
                .ConfigureAwait(false);
            var state = await context.IndexState.SingleAsync(state => state.Id == 1, cancellationToken)
                .ConfigureAwait(false);
            state.ActiveIndexGenerationId = activeGeneration.Id;
            state.EmptyCatalogueValidatedAtUtc = null;
            state.UpdatedAtUtc = _timeProvider.GetUtcNow();
        }

        if (request.Artifact.Stage == PipelineStage.Publish && request.NextStage is null)
            await SqlCorpusRebuildStore.CompletePublishedItemAsync(context, request.CurrentJob.JobId.Value,
                request.IndexingOutput?.ActivateGeneration, _timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await MarkDispatchCompleteAsync(context, request, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (segmentedCandidate is not null) _annPreparation?.RequestPreparation();
        return new StageTransitionResult(
            request.Artifact.Id,
            nextJobId,
            nextDispatchMessageId,
            ExistingTransition: false);
    }

    public async ValueTask FailAsync(
        StageFailureRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Reason);
        await using var executionContext = await _contextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        var strategy = executionContext.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(
                async () =>
                {
                    await using var context = await _contextFactory
                        .CreateDbContextAsync(cancellationToken)
                        .ConfigureAwait(false);
                    await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                        .ConfigureAwait(false);
                    await PersistFailureAsync(context, request, cancellationToken)
                        .ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                })
            .ConfigureAwait(false);
    }

    internal Func<FluxKnowledgeDbContext, CancellationToken, Task<bool>>? RevalidateVisioBinding { get; init; }

    internal async ValueTask<bool> TryFailOwnedVisioAsync(
        Func<FluxKnowledgeDbContext, CancellationToken, Task<(StageFailureRequest Request, SourceActivityEntity Activity,
            JobEntity Job, OutboxMessageEntity Delivery, bool SourceRemoved)?>> revalidate,
        CancellationToken cancellationToken)
    {
        await using var execution = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await execution.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                .ConfigureAwait(false);
            await SqlPublishedPassageSelection.AcquireFenceAsync(context, cancellationToken).ConfigureAwait(false);
            // Decide removal versus ordinary failure while holding the exact source, job and delivery.
            if (await revalidate(context, cancellationToken).ConfigureAwait(false) is not { } candidate)
                return false;
            if (candidate.SourceRemoved)
                await RetireDrainedVisioAsync(context, candidate.Activity, candidate.Job, candidate.Delivery, cancellationToken).ConfigureAwait(false);
            else
                await PersistFailureAsync(context, candidate.Request, cancellationToken, candidate.Activity.Id).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
    }

    private async Task RetireDrainedVisioAsync(FluxKnowledgeDbContext context, SourceActivityEntity activity,
        JobEntity job, OutboxMessageEntity delivery, CancellationToken token)
    {
        var now = _timeProvider.GetUtcNow();
        const string removed = "source-removed";
        await context.JobAttempts.Where(attempt => attempt.JobId == job.Id && attempt.CompletedAtUtc == null &&
                attempt.AttemptNumber == job.AttemptCount && attempt.LeaseOwner == job.LeaseOwner &&
                attempt.LeaseGeneration == job.LeaseGeneration)
            .ExecuteUpdateAsync(set => set.SetProperty(attempt => attempt.CompletedAtUtc, now)
                .SetProperty(attempt => attempt.Outcome, removed), token).ConfigureAwait(false);
        job.PublicState = (int)PublicJobState.Failed;
        job.Reason = removed;
        job.ErrorDetails = null;
        job.LeaseOwner = null;
        job.LeaseExpiresAtUtc = null;
        delivery.LeaseOwner = null;
        delivery.LeaseExpiresAtUtc = null;
        activity.State = (int)SourceActivityState.CancelledSuperseded;
        activity.Reason = removed;
        activity.UpdatedAtUtc = now;
        OperatorEventAppender.Add(context, new OperatorEventDraft("pipeline.removed_visio_claim_drained", "pipeline",
            "information", "desktop-companion", now, PipelineRecordId: job.PipelineRecordId,
            SourceRevisionId: activity.SourceRevisionId, SourceActivityId: activity.Id,
            Details: new { jobId = job.Id, deliveryId = delivery.Id, jobLeaseGeneration = job.LeaseGeneration,
                deliveryLeaseGeneration = delivery.LeaseGeneration }));
        await context.SaveChangesAsync(token).ConfigureAwait(false);
    }

    private async Task PersistFailureAsync(
        FluxKnowledgeDbContext context,
        StageFailureRequest request,
        CancellationToken cancellationToken,
        Guid? selectedActivityId = null)
    {
        var dispatch = await context.OutboxMessages.SingleOrDefaultAsync(
                message =>
                    message.Id == request.DispatchMessage.DispatchMessageId.Value &&
                    message.JobId == request.CurrentJob.JobId.Value &&
                    message.PipelineRecordId == request.CurrentJob.PipelineRecordId.Value &&
                    message.SourceRevision == request.CurrentJob.SourceRevision &&
                    message.IdempotencyKey == request.DispatchMessage.IdempotencyKey,
                cancellationToken)
            .ConfigureAwait(false);
        if (dispatch is null)
        {
            throw new InvalidOperationException(
                "The claimed DispatchMessage does not match a durable delivery.");
        }

        if (dispatch.DispatchedAtUtc is not null) return;

        ValidateDispatchLease(dispatch, request.DispatchMessage);
        var failed = await context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 UPDATE [Jobs]
                 SET [PublicState] = {(int)PublicJobState.Failed},
                     [LeaseOwner] = NULL,
                     [LeaseExpiresAtUtc] = NULL,
                     [Reason] = {request.Reason},
                     [ErrorDetails] = {request.ErrorDetails}
                 WHERE [Id] = {request.CurrentJob.JobId.Value}
                   AND [PipelineRecordId] = {request.CurrentJob.PipelineRecordId.Value}
                   AND [SourceRevision] = {request.CurrentJob.SourceRevision}
                   AND [PublicState] = {(int)PublicJobState.WorkerProcessing}
                   AND [LeaseOwner] = {request.CurrentJob.LeaseOwner}
                   AND [LeaseGeneration] = {request.CurrentJob.LeaseGeneration};
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (failed != 1)
        {
            throw new InvalidOperationException(
                "The current Job lease was lost before failure could be persisted.");
        }

        var terminalReason = SanitiseSourceActivityReason(request.Reason);
        var terminalAtUtc = _timeProvider.GetUtcNow();
        var terminalEvidence = JsonSerializer.Serialize(new { terminalStageFailure = terminalReason });
        var failingActivities = await context.SourceActivities
            .Include(value => value.SourceRevision)
            .Where(value => value.ResultingPipelineRecordId == request.CurrentJob.PipelineRecordId.Value &&
                value.ResultingPipelineRecordRevision == request.CurrentJob.SourceRevision &&
                (selectedActivityId == null || value.Id == selectedActivityId) &&
                (value.State == (int)SourceActivityState.Pending || value.State == (int)SourceActivityState.Running ||
                 value.State == (int)SourceActivityState.FailedRetryable || value.State == (int)SourceActivityState.DeferredUnsupported))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
             UPDATE [SourceActivities]
             SET [State] = {(int)SourceActivityState.FailedTerminal},
                 [Reason] = {terminalReason},
                 [AttemptEvidenceJson] = {terminalEvidence},
                 [UpdatedAtUtc] = {terminalAtUtc}
             WHERE [ResultingPipelineRecordId] = {request.CurrentJob.PipelineRecordId.Value}
               AND [ResultingPipelineRecordRevision] = {request.CurrentJob.SourceRevision}
               AND ({selectedActivityId} IS NULL OR [Id] = {selectedActivityId})
               AND [State] IN (
                   {(int)SourceActivityState.Pending},
                   {(int)SourceActivityState.Running},
                   {(int)SourceActivityState.FailedRetryable},
                   {(int)SourceActivityState.DeferredUnsupported});
             """, cancellationToken).ConfigureAwait(false);
        foreach (var activity in failingActivities)
        {
            OperatorEventAppender.Add(context, new OperatorEventDraft(
                "activity.failed", "activity", "error", request.Actor, terminalAtUtc,
                PipelineRecordId: request.CurrentJob.PipelineRecordId.Value, SourceRootId: activity.SourceRevision.SourceRootId,
                SourceRevisionId: activity.SourceRevisionId, SourceActivityId: activity.Id,
                CorrelationId: $"source:{activity.SourceRevisionId:N}", Details: new { reasonCode = terminalReason }));
        }

        context.AuditEvents.Add(
            new AuditEventEntity
            {
                PipelineRecordId = request.CurrentJob.PipelineRecordId.Value,
                EventType = "pipeline stage failed",
                Actor = request.Actor,
                DetailsJson = JsonSerializer.Serialize(
                    new
                    {
                        request.Reason,
                        request.ErrorDetails,
                        request.DispatchMessage.IdempotencyKey
                    }),
                OccurredAtUtc = _timeProvider.GetUtcNow()
            });
        OperatorEventAppender.Add(context, new OperatorEventDraft(
            "pipeline.failed", "pipeline", "error", request.Actor, _timeProvider.GetUtcNow(),
            PipelineRecordId: request.CurrentJob.PipelineRecordId.Value,
            CorrelationId: $"pipeline:{request.CurrentJob.PipelineRecordId.Value:N}:{request.CurrentJob.SourceRevision}",
            Details: new { stage = request.CurrentJob.Stage.ToString(), reason = terminalReason }));
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await MarkDispatchCompleteAsync(
                context,
                request.DispatchMessage,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<ValidatedClaim> ValidateClaimAsync(
        FluxKnowledgeDbContext context,
        StageTransitionRequest request,
        CancellationToken cancellationToken)
    {
        var record = await context.PipelineRecords.SingleOrDefaultAsync(
                candidate =>
                    candidate.Id == request.CurrentJob.PipelineRecordId.Value &&
                    candidate.Revision == request.CurrentJob.SourceRevision &&
                    !candidate.IsDeleted,
                cancellationToken)
            .ConfigureAwait(false);
        if (record is null)
        {
            throw new InvalidOperationException(
                "The PipelineRecord revision does not match the claimed stage work.");
        }

        var dispatch = await context.OutboxMessages.SingleOrDefaultAsync(
                message =>
                    message.Id == request.DispatchMessage.DispatchMessageId.Value &&
                    message.JobId == request.CurrentJob.JobId.Value &&
                    message.PipelineRecordId == request.CurrentJob.PipelineRecordId.Value &&
                    message.SourceRevision == request.CurrentJob.SourceRevision &&
                    message.IdempotencyKey == request.DispatchMessage.IdempotencyKey,
                cancellationToken)
            .ConfigureAwait(false);
        if (dispatch is null ||
            dispatch.Stage != (int)request.CurrentJob.Stage ||
            !string.Equals(
                dispatch.Operation,
                request.CurrentJob.Operation,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The DispatchMessage idempotency key does not match the claimed stage work.");
        }

        if (dispatch.DispatchedAtUtc is null)
        {
            ValidateDispatchLease(dispatch, request.DispatchMessage);
            var jobMatches = await context.Jobs.AsNoTracking().AnyAsync(
                    job =>
                        job.Id == request.CurrentJob.JobId.Value &&
                        job.PipelineRecordId == request.CurrentJob.PipelineRecordId.Value &&
                        job.SourceRevision == request.CurrentJob.SourceRevision &&
                        job.Stage == (int)request.CurrentJob.Stage &&
                        job.Operation == request.CurrentJob.Operation &&
                        job.PublicState == (int)PublicJobState.WorkerProcessing &&
                        job.LeaseOwner == request.CurrentJob.LeaseOwner &&
                        job.LeaseGeneration == request.CurrentJob.LeaseGeneration,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!jobMatches)
            {
                throw new InvalidOperationException(
                    "The Job lease does not match the claimed stage work.");
            }
            var currentJob = await context.Jobs.SingleAsync(value => value.Id == request.CurrentJob.JobId.Value, cancellationToken).ConfigureAwait(false);
            await SqlRepositoryWorkRecovery.ValidateAsync(context, currentJob, _timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            await SqlRepositoryWorkRecovery.ValidateRecoveredGpuPublicationAsync(context, currentJob, _embeddingRuntime, cancellationToken).ConfigureAwait(false);
        }

        return new ValidatedClaim(record, dispatch);
    }

    private static string SanitiseSourceActivityReason(string reason)
    {
        var sanitised = string.Concat(reason.Where(character => !char.IsControl(character))).Trim();
        return sanitised.Length == 0
            ? "terminal-stage-failure"
            : sanitised[..Math.Min(sanitised.Length, 128)];
    }

    private static void ValidateDispatchLease(
        OutboxMessageEntity durable,
        Application.Workers.ClaimedDispatchMessage claim)
    {
        if (!string.Equals(durable.LeaseOwner, claim.LeaseOwner, StringComparison.Ordinal) ||
            durable.LeaseGeneration != claim.LeaseGeneration)
        {
            throw new InvalidOperationException(
                "The DispatchMessage lease does not match the claimed delivery.");
        }
    }

    private static async Task<StageTransitionResult> ReadExistingTransitionAsync(
        FluxKnowledgeDbContext context,
        StageTransitionRequest request,
        CancellationToken cancellationToken)
    {
        var artifact = await context.Artifacts.AsNoTracking().SingleOrDefaultAsync(
                candidate =>
                    candidate.PipelineRecordId == request.CurrentJob.PipelineRecordId.Value &&
                    candidate.SourceRevision == request.CurrentJob.SourceRevision &&
                    candidate.Stage == (int)request.Artifact.Stage,
                cancellationToken)
            .ConfigureAwait(false);
        if (artifact is null)
        {
            throw new InvalidOperationException(
                "The durable delivery completed without the expected stage artefact.");
        }

        var completedArtifactId = await context.OutboxMessages.AsNoTracking()
            .Where(message => message.Id == request.DispatchMessage.DispatchMessageId.Value &&
                message.JobId == request.CurrentJob.JobId.Value)
            .Select(message => message.CompletedArtifactId).SingleAsync(cancellationToken).ConfigureAwait(false);
        if (completedArtifactId != artifact.Id)
            throw new InvalidOperationException("completed-delivery-artifact-replaced");

        JobId? nextJobId = null;
        DispatchMessageId? nextDispatchMessageId = null;
        if (request.NextStage is { } nextStage)
        {
            var nextDispatch = await context.OutboxMessages.AsNoTracking().SingleAsync(
                    message =>
                        message.PipelineRecordId == request.CurrentJob.PipelineRecordId.Value &&
                        message.SourceRevision == request.CurrentJob.SourceRevision &&
                        message.Stage == (int)nextStage &&
                        message.Operation == request.NextOperation &&
                        message.DispatchGeneration ==
                        request.DispatchMessage.DispatchGeneration + 1,
                    cancellationToken)
                .ConfigureAwait(false);
            var nextJob = await context.Jobs.AsNoTracking().SingleAsync(
                    job => job.Id == nextDispatch.JobId &&
                        job.PipelineRecordId == request.CurrentJob.PipelineRecordId.Value &&
                        job.SourceRevision == request.CurrentJob.SourceRevision &&
                        job.Stage == (int)nextStage && job.Operation == request.NextOperation,
                    cancellationToken)
                .ConfigureAwait(false);
            nextJobId = new JobId(nextJob.Id);
            nextDispatchMessageId = new DispatchMessageId(nextDispatch.Id);
        }

        return new StageTransitionResult(
            artifact.Id,
            nextJobId,
            nextDispatchMessageId,
            ExistingTransition: true);
    }

    internal static async ValueTask PublishDocumentIfApplicableAsync(
        FluxKnowledgeDbContext context,
        PipelineRecordEntity record,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (await SqlCorpusRebuildStore.PreserveCapturedPublicationAsync(context, record, cancellationToken).ConfigureAwait(false))
            return;
        await SqlGitTextSelection.PublishAsync(context, record, now, cancellationToken).ConfigureAwait(false);
        var binding = await SqlRetainedPublicationBinding.ReadAsync(context, record, cancellationToken).ConfigureAwait(false);
        if (binding is null) return;
        var input = binding.Input;
        var inputRevisionId = input.Id;
        var ownerRevisionId = binding.Owner.Id;
        var branch = binding.Branch;
        var isDocumentInput = DocumentProcessingInput.TryGetContract(input.Classification, input.Extension, out var documentContract);

        var existing = await context.DocumentPublications.FromSqlInterpolated($"""
            SELECT * FROM [DocumentPublications] WITH (UPDLOCK, HOLDLOCK)
            WHERE [OwnerSourceRevisionId] = {ownerRevisionId}
            """).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            var existingBranch = await context.SourceProcessorBranches.SingleOrDefaultAsync(
                value => value.Id == existing.SourceProcessorBranchId,
                cancellationToken).ConfigureAwait(false);
            var existingInput = await context.SourceRevisions.SingleOrDefaultAsync(
                value => value.Id == existing.DocumentInputSourceRevisionId, cancellationToken).ConfigureAwait(false);
            var existingPriority = existingInput?.OriginKind == 3 ? 1 : 2;
            var candidatePriority = input.OriginKind == 3 ? 1 : 2;
            if (existingBranch is not null &&
                (existingPriority > candidatePriority ||
                 existingPriority == candidatePriority &&
                 (existingBranch.CreatedAtUtc > branch.CreatedAtUtc ||
                  existingBranch.CreatedAtUtc == branch.CreatedAtUtc &&
                  (string.CompareOrdinal(existingBranch.Id.ToString("N"), branch.Id.ToString("N")) > 0 ||
                   existingBranch.Id == branch.Id && existing.PipelineRecordRevision >= record.Revision))))
            {
                return;
            }
        }

        if (existing is null)
        {
            context.DocumentPublications.Add(new DocumentPublicationEntity
            {
                OwnerSourceRevisionId = ownerRevisionId,
                DocumentInputSourceRevisionId = inputRevisionId,
                SourceProcessorBranchId = branch.Id,
                PipelineRecordId = record.Id,
                PipelineRecordRevision = record.Revision,
                ProcessorFingerprint = branch.ProcessorFingerprint,
                PublishedAtUtc = now
            });
        }
        else
        {
            existing.DocumentInputSourceRevisionId = inputRevisionId;
            existing.SourceProcessorBranchId = branch.Id;
            existing.PipelineRecordId = record.Id;
            existing.PipelineRecordRevision = record.Revision;
            existing.ProcessorFingerprint = branch.ProcessorFingerprint;
            existing.PublishedAtUtc = now;
        }

        var retiresLegacyArchiveMembers = isDocumentInput &&
            documentContract is not null &&
            (documentContract == DocumentProcessingInput.Vsdx ||
             documentContract == DocumentProcessingInput.Visio ||
             documentContract == DocumentProcessingInput.Pdf);
        if (!retiresLegacyArchiveMembers)
        {
            return;
        }

        var retiredMemberRevisionIds = await context.SourceRevisions
            .Where(value => value.ParentSourceRevisionId == ownerRevisionId && value.OriginKind == 1 && value.SuppressedAtUtc == null)
            .Select(value => value.Id).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        if (retiredMemberRevisionIds.Length == 0)
        {
            return;
        }

        await context.SourceRevisions.Where(value => retiredMemberRevisionIds.Contains(value.Id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(value => value.SuppressedAtUtc, now), cancellationToken).ConfigureAwait(false);
        var retiredPipelineRecordIds = await context.PipelineRecords
            .Where(value => value.SourceRevisionId.HasValue && retiredMemberRevisionIds.Contains(value.SourceRevisionId.Value))
            .Select(value => value.Id).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        await context.PipelineRecords.Where(value => retiredPipelineRecordIds.Contains(value.Id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(value => value.IsDeleted, true), cancellationToken).ConfigureAwait(false);
        await context.Vectors.Where(vector => context.TextChunks.Any(chunk => chunk.Id == vector.TextChunkId &&
                context.Artifacts.Any(artifact => artifact.Id == chunk.ArtifactId &&
                    artifact.SourceRevision == chunk.SourceRevision && retiredPipelineRecordIds.Contains(artifact.PipelineRecordId))))
            .ExecuteUpdateAsync(setters => setters.SetProperty(value => value.IsDeleted, true), cancellationToken).ConfigureAwait(false);
    }

    private async Task MarkDispatchCompleteAsync(
        FluxKnowledgeDbContext context,
        StageTransitionRequest request,
        CancellationToken cancellationToken) =>
        await MarkDispatchCompleteAsync(
                context,
                request.DispatchMessage,
                cancellationToken,
                request.Artifact.Id)
            .ConfigureAwait(false);

    private async Task MarkDispatchCompleteAsync(
        FluxKnowledgeDbContext context,
        Application.Workers.ClaimedDispatchMessage claim,
        CancellationToken cancellationToken,
        Guid? completedArtifactId = null)
    {
        var dispatchedAt = _timeProvider.GetUtcNow();
        var acknowledged = await context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 UPDATE [OutboxMessages]
                 SET [DispatchedAtUtc] = {dispatchedAt},
                     [CompletedArtifactId] = {completedArtifactId},
                     [LeaseOwner] = NULL,
                     [LeaseExpiresAtUtc] = NULL
                 WHERE [Id] = {claim.DispatchMessageId.Value}
                   AND [DispatchedAtUtc] IS NULL
                   AND [LeaseOwner] = {claim.LeaseOwner}
                   AND [LeaseGeneration] = {claim.LeaseGeneration};
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (acknowledged != 1)
        {
            throw new InvalidOperationException(
                "The DispatchMessage lease was lost before commit.");
        }
    }

    private static void ValidateRequest(StageTransitionRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Actor);
        if ((request.NextStage is null) != (request.NextOperation is null))
        {
            throw new ArgumentException(
                "Next stage and next operation must either both be present or both be absent.",
                nameof(request));
        }

        if (request.Artifact.Stage != request.CurrentJob.Stage ||
            request.DispatchMessage.Stage != request.CurrentJob.Stage ||
            request.DispatchMessage.PipelineRecordId != request.CurrentJob.PipelineRecordId ||
            request.DispatchMessage.SourceRevision != request.CurrentJob.SourceRevision)
        {
            throw new ArgumentException(
                "Stage transition inputs must describe the same record revision and stage.",
                nameof(request));
        }
    }

    private async Task WriteIndexingOutputAsync(FluxKnowledgeDbContext context, StageTransitionRequest request, ArtifactEntity artifact,
        bool enrolledRepositoryWork, CancellationToken cancellationToken)
    {
        var output = request.IndexingOutput;
        if (output is null)
        {
            return;
        }

        if (output.Chunks is not null)
        {
            foreach (var chunk in output.Chunks)
            {
                var entity = new TextChunkEntity
                {
                    ArtifactId = request.Artifact.Id,
                    SourceRevision = request.CurrentJob.SourceRevision,
                    Ordinal = chunk.Ordinal,
                    StartOffset = chunk.StartOffset,
                    Length = chunk.Length,
                    Content = chunk.Content,
                    ContentHash = chunk.ContentHash,
                    PassagePolicyFingerprint = chunk.PassagePolicyFingerprint,
                    ContextHeader = chunk.ContextHeader,
                    SearchInputHash = chunk.SearchInputHash
                };
                entity.WindowEligibility = CanonicalWindowEligibility.Bind(entity, artifact, _timeProvider.GetUtcNow());
                context.TextChunks.Add(entity);
            }
        }

        if (!output.UsePersistedEmbeddingDraft && output.IndexGenerationId is { } generationId)
        {
            var stamp = enrolledRepositoryWork ? await SqlPublishedPassageSelection.ReadStampAsync(context, cancellationToken).ConfigureAwait(false) : null;
            var inputs = enrolledRepositoryWork ? await SqlEmbeddingCheckpointStore.Chunks(context, request.CurrentJob.PipelineRecordId.Value,
                request.CurrentJob.SourceRevision).AsNoTracking().ToDictionaryAsync(value => value.Id, cancellationToken).ConfigureAwait(false) : null;
            if (inputs is not null && (output.Vectors is null || output.Vectors.Count != inputs.Count ||
                output.Vectors.Select(value => value.TextChunkId).Distinct().Count() != inputs.Count))
                throw new InvalidOperationException("repository-ordinary-embedding-membership-invalid");
            context.IndexGenerations.Add(new IndexGenerationEntity
            {
                Id = generationId,
                CorpusEpoch = stamp?.CorpusEpoch,
                CorpusVersion = stamp?.CorpusVersion,
                ModelFingerprint = output.ModelFingerprint!,
                Dimensions = output.Vectors?.FirstOrDefault()?.Dimensions ?? EmbedDraftDefaults.Dimensions,
                IndexPath = string.Empty,
                MetadataChecksum = EmbedDraftDefaults.MetadataChecksum,
                VectorCount = output.Vectors?.Count ?? 0,
                CreatedAtUtc = _timeProvider.GetUtcNow()
            });
            foreach (var vector in output.Vectors ?? [])
            {
                string? searchInputHash = null;
                if (inputs is not null)
                {
                    if (!inputs.TryGetValue(vector.TextChunkId, out var input) || input.ContentHash != vector.TextChunkContentHash ||
                        vector.SourceRevision != request.CurrentJob.SourceRevision || vector.ModelFingerprint != output.ModelFingerprint ||
                        new CanonicalTextChunk(input.Id, input.Ordinal, input.StartOffset, input.Length, input.Content, input.ContentHash,
                            input.PassagePolicyFingerprint, input.ContextHeader).SearchInputHash != input.SearchInputHash)
                        throw new InvalidOperationException("repository-ordinary-embedding-input-binding-invalid");
                    searchInputHash = input.SearchInputHash;
                }
                context.Vectors.Add(new VectorEntity
                {
                    TextChunkId = vector.TextChunkId,
                    ModelFingerprint = vector.ModelFingerprint,
                    Dimensions = vector.Dimensions,
                    Values = vector.Values,
                    TextChunkContentHash = vector.TextChunkContentHash,
                    PayloadChecksum = vector.PayloadChecksum,
                    SearchInputHash = searchInputHash,
                    SourceRevision = vector.SourceRevision,
                    IsDeleted = false,
                    IndexGenerationId = generationId,
                    CreatedAtUtc = _timeProvider.GetUtcNow()
                });
            }
        }
    }

    private static bool SameSnapshot(
        IReadOnlyList<CanonicalVector> expected,
        IReadOnlyList<CanonicalVector> actual) =>
        expected.Count == actual.Count && expected.Zip(actual, static (left, right) =>
            left.VectorId == right.VectorId && left.TextChunkId == right.TextChunkId &&
            left.SourceRevision == right.SourceRevision && left.Values.AsSpan().SequenceEqual(right.Values) &&
            left.Dimensions == right.Dimensions &&
            string.Equals(left.ModelFingerprint, right.ModelFingerprint, StringComparison.Ordinal) &&
            string.Equals(left.TextChunkContentHash, right.TextChunkContentHash, StringComparison.Ordinal) &&
            string.Equals(left.PayloadChecksum, right.PayloadChecksum, StringComparison.Ordinal))
            .All(static equal => equal);

    private async Task EnsureGenerationExistsAsync(
        FluxKnowledgeDbContext context,
        IndexGenerationDescriptor generation,
        CancellationToken cancellationToken)
    {
        await context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 INSERT INTO [IndexGenerations]
                     ([Id], [ModelFingerprint], [Dimensions], [IndexPath], [MetadataChecksum], [VectorCount], [CreatedAtUtc], [ValidatedAtUtc], [CorpusEpoch], [CorpusVersion])
                 SELECT {generation.Id}, {generation.ModelFingerprint}, {generation.Dimensions}, {generation.IndexPath},
                        {generation.MetadataChecksum}, {generation.VectorCount}, {_timeProvider.GetUtcNow()}, {_timeProvider.GetUtcNow()},
                        {generation.CorpusStamp?.CorpusEpoch}, {generation.CorpusStamp?.CorpusVersion}
                 WHERE NOT EXISTS
                 (
                     SELECT 1
                     FROM [IndexGenerations] WITH (UPDLOCK, HOLDLOCK)
                     WHERE [Id] = {generation.Id}
                 );
                 """,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task EnsureMembershipExistsAsync(
        FluxKnowledgeDbContext context,
        Guid generationId,
        IReadOnlyList<CanonicalVector> vectors,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Membership is already checked against the exact fenced snapshot above.
        // Insert the set in one round trip instead of holding the publication fence
        // across one client/server exchange for every vector in the entire corpus.
        var members = JsonSerializer.Serialize(vectors.Select(vector => vector.VectorId));
        await context.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO [IndexGenerationVectors] ([GenerationId], [VectorId])
                SELECT @generationId, [source].[VectorId]
                FROM OPENJSON(@members) WITH ([VectorId] bigint '$') AS [source]
                WHERE NOT EXISTS
                (
                    SELECT 1
                    FROM [IndexGenerationVectors] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [GenerationId] = @generationId AND [VectorId] = [source].[VectorId]
                );
                """,
                new object[]
                {
                    new SqlParameter("@generationId", SqlDbType.UniqueIdentifier) { Value = generationId },
                    new SqlParameter("@members", SqlDbType.NVarChar, -1) { Value = members }
                }, cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool SameGeneration(
        IndexGenerationEntity actual,
        IndexGenerationDescriptor expected) =>
        string.Equals(actual.ModelFingerprint, expected.ModelFingerprint, StringComparison.Ordinal) &&
        actual.Dimensions == expected.Dimensions &&
        string.Equals(actual.IndexPath, expected.IndexPath, StringComparison.Ordinal) &&
        string.Equals(actual.MetadataChecksum, expected.MetadataChecksum, StringComparison.Ordinal) &&
        actual.VectorCount == expected.VectorCount &&
        actual.CorpusEpoch == expected.CorpusStamp?.CorpusEpoch && actual.CorpusVersion == expected.CorpusStamp?.CorpusVersion;

    private static string ComputeSnapshotChecksum(
        string fingerprint,
        int dimensions,
        IReadOnlyList<CanonicalVector> vectors)
    {
        var material = $"{fingerprint}|cos|{dimensions}|{string.Join(',', vectors.Select(vector => $"{vector.VectorId}:{vector.PayloadChecksum}"))}";
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(material)));
    }

    private sealed record ValidatedClaim(
        PipelineRecordEntity PipelineRecord,
        OutboxMessageEntity DispatchMessage);
}
