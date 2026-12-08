using System.ComponentModel;
using System.Data;
using System.Text.Json;
using FluxKnowledge.Application.Documents;
using FluxKnowledge.Application.Operations;
using FluxKnowledge.Application.Pipeline;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Application.Workers;
using FluxKnowledge.Domain.Common;
using FluxKnowledge.Domain.Jobs;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using FluxKnowledge.Integrations.Documents;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace FluxKnowledge.Infrastructure.SqlServer.Workers;

/// <summary>Executes one exactly identified VSDX through the interactive Visio pipeline.</summary>
public static class VisioDocumentPipelineRunner
{
    private const string RefusalEvent = "desktop_companion.visio_item_refused";
    private const string SourceRemoved = "source-removed";
    private const string DeploymentHeldOutcome = "deployment-validation-held";
    internal const int ScheduledAttemptBudget = 8;

    internal static async ValueTask<DocumentReprocessRequest?> ReadNextRequestAsync(
        IDbContextFactory<FluxKnowledgeDbContext> factory,
        CancellationToken cancellationToken) =>
        (await ReadNextScheduledWorkAsync(factory, [], cancellationToken).ConfigureAwait(false))?.Request;

    internal static async ValueTask<VisioScheduledWork?> ReadNextScheduledWorkAsync(
        IDbContextFactory<FluxKnowledgeDbContext> factory,
        IReadOnlyCollection<Guid> attemptedActivityIds,
        CancellationToken cancellationToken)
    {
        await using var context = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var retryCutoff = now.AddMinutes(-2);
        var retryReady = context.SourceActivities.FromSqlInterpolated($"""
            SELECT [activity].* FROM [SourceActivities] [activity]
            WHERE NOT EXISTS (
                SELECT 1 FROM [AuditEvents] [event]
                WHERE [event].[EventType] = {RefusalEvent}
                  AND [event].[CorrelationId] = CONCAT(N'visio-activity:', LOWER(CONVERT(nvarchar(36), [activity].[Id]))) COLLATE Latin1_General_100_BIN2
                  AND [event].[OccurredAtUtc] > {retryCutoff}
                  AND JSON_VALUE(CASE WHEN ISJSON([event].[DetailsJson]) = 1 THEN [event].[DetailsJson] END,
                    '$.activityGeneration') = CONVERT(varchar(16), CONVERT(binary(8), [activity].[RowVersion]), 2)
                  AND JSON_VALUE(CASE WHEN ISJSON([event].[DetailsJson]) = 1 THEN [event].[DetailsJson] END,
                    '$.disposition') IN (N'deferred', N'attention'))
            """).AsNoTracking();
        var recovery = await ReadDrainingExecutions(context, now)
            .Where(row => !attemptedActivityIds.Contains(row.Activity.Id) &&
                retryReady.Any(activity => activity.Id == row.Activity.Id))
            .OrderBy(row => row.Job.LeaseExpiresAtUtc).ThenBy(row => row.Job.Id).ThenBy(row => row.Dispatch.Id)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (recovery is not null)
        {
            return new VisioScheduledWork(RequestFor(recovery.OwnerId, recovery.ContentHash), recovery.RootId,
                recovery.RootConfigurationRevision, recovery.BranchId, recovery.BranchGeneration, recovery.MemberId,
                recovery.InputId, recovery.Activity.Id, recovery.Activity.RowVersion, true,
                DeliveryFor(recovery.Job, recovery.Dispatch), DrainExpired: true);
        }

        // Apply the durable guided binding before ordering. A stale prepared branch
        // still exists for history and drain, but must not occupy the next work slot.
        var eligiblePreparation = ReadEligiblePreparations(context);
        var branchInputs = SqlRetainedTextRegistrationStore.ReadVisioBranchInputs(context).AsNoTracking();
        var unchangedAttention = context.SourceProcessorBranchMembers.FromSqlInterpolated($"""
            SELECT [member].* FROM [SourceProcessorBranchMembers] [member]
            INNER JOIN [SourceProcessorBranches] [branch] ON [branch].[Id] = [member].[BranchId]
            INNER JOIN [SourceRevisions] [owner] ON [owner].[Id] = [branch].[SourceRevisionId]
            INNER JOIN [SourceRootConfigurations] [root] ON [root].[Id] = [owner].[SourceRootId]
            INNER JOIN [SourceRevisions] [input] ON [input].[Id] = [member].[ChildSourceRevisionId]
            INNER JOIN [SourceActivities] [activity] ON [activity].[Id] = [member].[ChildSourceActivityId]
            LEFT JOIN [SourceArtifacts] [artifact] ON [artifact].[SourceRevisionId] = [input].[Id]
            WHERE EXISTS (
                SELECT 1 FROM [AuditEvents] [event]
                WHERE [event].[EventType] = {RefusalEvent}
                  AND [event].[CorrelationId] = CONCAT(N'visio-attention:',
                    REPLACE(LOWER(CONVERT(varchar(36), [activity].[Id])), '-', ''), ':',
                    CONVERT(varchar(16), CONVERT(binary(8), [activity].[RowVersion]), 2), ':',
                    REPLACE(LOWER(CONVERT(varchar(36), [root].[Id])), '-', ''), ':', [root].[ConfigurationRevision], ':',
                    REPLACE(LOWER(CONVERT(varchar(36), [branch].[Id])), '-', ''), ':', [branch].[LeaseGeneration], ':',
                    REPLACE(LOWER(CONVERT(varchar(36), [member].[Id])), '-', ''), ':', [input].[ByteLength], ':',
                    COALESCE(CONVERT(varchar(16), CONVERT(binary(8), [artifact].[RowVersion]), 2), '-')) COLLATE Latin1_General_100_BIN2)
            """).AsNoTracking();
        var runnableDeliveries = ReadRunnableDeliveries(context, now);
        var failures = context.AuditEvents.Where(row => row.EventType == RefusalEvent);
        var candidate = await (
            from input in branchInputs
            join delivery in runnableDeliveries on input.InputId equals delivery.Record.SourceRevisionId into deliveries
            from delivery in deliveries.DefaultIfEmpty()
            where !attemptedActivityIds.Contains(input.Activity.Id) &&
                  retryReady.Any(activity => activity.Id == input.Activity.Id) &&
                  !unchangedAttention.Any(member => member.Id == input.MemberId) &&
                  !context.DocumentPublications.Any(publication => publication.OwnerSourceRevisionId == input.OwnerId) &&
                  eligiblePreparation.Any(activity => activity.Id == input.PreparationActivityId && activity.SourceRevisionId == input.OwnerId) &&
                  (input.Activity.ResultingPipelineRecordId == null
                      ? input.Activity.State == (int)SourceActivityState.Pending &&
                        (delivery!.Record != null || !context.PipelineRecords.Any(record => record.SourceRevisionId == input.InputId))
                      : input.Activity.ResultingPipelineRecordId == delivery!.Record.Id &&
                        input.Activity.ResultingPipelineRecordRevision == delivery.Record.Revision &&
                        (input.Activity.State == (int)SourceActivityState.Pending ||
                         input.Activity.State == (int)SourceActivityState.Running ||
                         input.Activity.State == (int)SourceActivityState.FailedRetryable)) &&
                  (delivery!.Record == null ||
                    EF.Functions.Collate(delivery.Record.ContentHash, "Latin1_General_100_BIN2") ==
                    EF.Functions.Collate(input.ContentHash, "Latin1_General_100_BIN2"))
            let lastRefusal = failures.Where(row => row.CorrelationId == "visio-activity:" + input.Activity.Id.ToString().ToLower())
                .Max(row => (DateTimeOffset?)row.OccurredAtUtc)
            orderby lastRefusal, input.OwnerDiscoveredAtUtc, input.OwnerId, input.BranchId, input.Activity.Id,
                delivery!.Job.DueAtUtc, delivery.Dispatch.Id
            select new { Input = input, delivery!.Job, delivery.Dispatch }).AsNoTracking().FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return candidate is null ? null : ForInput(candidate.Input, candidate.Job, candidate.Dispatch);
    }

    private static VisioScheduledWork ForInput(SqlRetainedTextRegistrationStore.VisioBranchInput selected,
        JobEntity? job, OutboxMessageEntity? dispatch) =>
        new(RequestFor(selected.OwnerId, selected.ContentHash), selected.RootId,
            selected.RootConfigurationRevision, selected.BranchId, selected.BranchGeneration, selected.MemberId,
            selected.InputId, selected.Activity.Id, selected.Activity.RowVersion, selected.Activity.ResultingPipelineRecordId is not null,
            job is not null && dispatch is not null ? DeliveryFor(job, dispatch) : null);

    private static IQueryable<ClaimableVisioDelivery> ReadRunnableDeliveries(FluxKnowledgeDbContext context, DateTimeOffset now) =>
        from record in context.PipelineRecords
        join job in VisioScheduledClaimFence.WithNativeCleanupProof(context) on record.Id equals job.PipelineRecordId
        join dispatch in context.OutboxMessages on job.Id equals dispatch.JobId
        where record.CurrentStage == (int)PipelineStage.Extract && !record.IsDeleted &&
              job.SourceRevision == record.Revision && job.Stage == (int)PipelineStage.Extract &&
              job.Operation == PipelineOperations.ExtractVisio &&
              ((job.PublicState == (int)PublicJobState.WorkerQueued && (job.LeaseExpiresAtUtc == null || job.LeaseExpiresAtUtc <= now)) ||
               (job.PublicState == (int)PublicJobState.WorkerProcessing && job.LeaseExpiresAtUtc <= now)) && job.DueAtUtc <= now &&
              dispatch.PipelineRecordId == record.Id && dispatch.SourceRevision == record.Revision &&
              dispatch.Stage == (int)PipelineStage.Extract && dispatch.Operation == PipelineOperations.ExtractVisio &&
              dispatch.DispatchedAtUtc == null && dispatch.DueAtUtc <= now &&
              (dispatch.LeaseExpiresAtUtc == null || dispatch.LeaseExpiresAtUtc <= now)
        select new ClaimableVisioDelivery { Record = record, Job = job, Dispatch = dispatch };

    private sealed class ClaimableVisioDelivery
    {
        public required PipelineRecordEntity Record { get; init; }
        public required JobEntity Job { get; init; }
        public required OutboxMessageEntity Dispatch { get; init; }
    }

    private static DocumentReprocessRequest RequestFor(Guid ownerId, string hash) =>
        new(new SourceRevisionId(ownerId), hash, VisioDocumentInputProcessor.Capability.ProcessorFingerprint);

    private static VisioScheduledDelivery DeliveryFor(JobEntity job, OutboxMessageEntity dispatch) =>
        new(job.PipelineRecordId, job.SourceRevision, job.Id, job.LeaseGeneration, dispatch.Id,
            dispatch.DispatchGeneration, dispatch.LeaseGeneration);

    private static VisioScheduledWork WithClaimedLeases(VisioScheduledWork selected, ClaimedDispatchMessage dispatch, ClaimedJob job) =>
        selected with
        {
            Delivery = selected.Delivery! with
            {
                JobLeaseGeneration = job.LeaseGeneration,
                DispatchLeaseGeneration = dispatch.LeaseGeneration
            }
        };

    internal static IQueryable<SourceActivityEntity> ReadEligiblePreparations(FluxKnowledgeDbContext context) =>
        context.SourceActivities.FromSqlInterpolated($"""
            SELECT [activity].* FROM [SourceActivities] AS [activity]
            INNER JOIN [SourceRevisions] AS [revision] ON [revision].[Id] = [activity].[SourceRevisionId]
            INNER JOIN [SourceRootConfigurations] AS [root] ON [root].[Id] = [revision].[SourceRootId]
            WHERE [activity].[DescriptorFingerprint] <> {SqlGuidedRetainedBinding.Fingerprint} OR
                ([root].[FollowLinks] = 0 AND [root].[ConfigurationRevision] > 0 AND
                 [activity].[InputFingerprint] COLLATE Latin1_General_100_BIN2 = [revision].[ContentSha256] COLLATE Latin1_General_100_BIN2 AND EXISTS (
                    SELECT 1 FROM OPENJSON(CASE WHEN ISJSON([activity].[AttemptEvidenceJson]) = 1 THEN [activity].[AttemptEvidenceJson] END) [proof]
                    WHERE [proof].[key] = N'configurationRevision'
                    HAVING COUNT(*) = 1 AND MIN([proof].[type]) = 2 AND
                        MIN(TRY_CONVERT(bigint, [proof].[value])) = [root].[ConfigurationRevision]))
            """).AsNoTracking();

    internal static async Task<(string Outcome, bool Continue)> ExecuteScheduledAsync(
        VisioScheduledWork selected, IDbContextFactory<FluxKnowledgeDbContext> factory, IRetainedSourceReader sourceReader,
        IVisioDocumentExtractor extractor, TextWriter output, CancellationToken cancellationToken, string retainedRoot,
        ISourceWorkAdmission? admittedSource = null, IDeploymentValidationHold? deploymentHold = null)
    {
        if (deploymentHold?.IsHeld == true) return (DeploymentHeldOutcome, false);
        if (selected.DrainExpired)
        {
            var recovered = await RecoverDrainingExecutionAsync(selected.Request,
                new SqlStageTransitionStore(factory), cancellationToken, selected).ConfigureAwait(false);
            return recovered ? ("visio-expired-execution-cleaned", false) : await RefuseAsync("visio-drain-binding-changed", "stale").ConfigureAwait(false);
        }

        ISourceWorkAdmission admission;
        try
        {
            admission = admittedSource ?? await SourceCommandAdmission.PrepareAsync(factory, selected.Request.SourceRevisionId,
                selected.Request.ExpectedInputSha256, retainedRoot, cancellationToken).ConfigureAwait(false);
        }
        catch (SourceWorkDeferredException)
        {
            return await RefuseCurrentAsync("source-work-not-admitted").ConfigureAwait(false);
        }

        if (!selected.IsLinked)
        {
            var registration = await new SqlRetainedTextRegistrationStore(factory, TimeProvider.System, retainedRoot, sourceAdmission: admission)
                .RegisterScheduledVisioAsync(selected, cancellationToken).ConfigureAwait(false);
            if (registration.Work is null)
                return await RefuseAsync(registration.Reason, registration.Disposition, retainedInput: registration.RetainedInput).ConfigureAwait(false);
            selected = registration.Work;
        }
        var owner = $"visio-desktop:{Environment.ProcessId}:{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var leaseDuration = TimeSpan.FromMinutes(12);
        var outbox = new SqlOutboxStore(factory, deploymentValidationHold: deploymentHold, sourceAdmission: admission);
        var dispatch = await outbox.ClaimScheduledVisioAsync(selected, owner, now, leaseDuration, cancellationToken).ConfigureAwait(false);
        if (dispatch is null)
            return deploymentHold?.IsHeld == true ? (DeploymentHeldOutcome, false) :
                await RefuseCurrentAsync("visio-dispatch-deferred").ConfigureAwait(false);
        var job = await new SqlJobClaimStore(factory, deploymentValidationHold: deploymentHold, sourceAdmission: admission)
            .ClaimScheduledVisioAsync(selected, dispatch, owner, now, leaseDuration, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            await outbox.TryReleaseAsync(dispatch, now, CancellationToken.None).ConfigureAwait(false);
            return deploymentHold?.IsHeld == true ? (DeploymentHeldOutcome, false) :
                await RefuseCurrentAsync("visio-job-deferred").ConfigureAwait(false);
        }
        if (deploymentHold?.IsHeld == true)
        {
            await DeferForValidationHoldAsync(factory, admission, dispatch, job, now).ConfigureAwait(false);
            return (DeploymentHeldOutcome, false);
        }
        selected = WithClaimedLeases(selected, dispatch, job);

        try
        {
            var worker = await ExecuteClaimedAsync(selected.Request, factory, sourceReader, extractor, dispatch, job, selected.BranchId,
                admission, output, cancellationToken, selected).ConfigureAwait(false);
            if (worker.OutcomeCode is ExtractVisioStageWorker.StaleSourceOutcome or SourceRemoved)
                return await RefuseAsync(worker.OutcomeCode, "stale").ConfigureAwait(false);
            if (ExtractVisioStageWorker.IsNativeContention(worker.OutcomeCode))
                return await RefuseAsync(worker.OutcomeCode, "deferred", continueQueue: false).ConfigureAwait(false);
            return (worker.OutcomeCode, false);
        }
        catch (RetainedProcessorException failure) when (!cancellationToken.IsCancellationRequested &&
            failure.OutcomeCode == ExtractVisioStageWorker.CleanupUnprovenOutcome)
        {
            return await RefuseAsync(failure.OutcomeCode, "attention", continueQueue: false, nativeFailure: failure).ConfigureAwait(false);
        }

        async Task<(string, bool)> RefuseAsync(string reasonCode, string disposition, bool continueQueue = true,
            VisioRetainedInputRefusal? retainedInput = null, RetainedProcessorException? nativeFailure = null)
        {
            await RecordRefusalAsync(factory, selected, reasonCode, disposition, retainedInput, nativeFailure, cancellationToken)
                .ConfigureAwait(false);
            return (reasonCode, continueQueue);
        }

        async Task<(string, bool)> RefuseCurrentAsync(string deferredReason)
        {
            await using var context = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var current = await SqlRetainedTextRegistrationStore.ReadVisioBranchInputs(context)
                .AnyAsync(input => input.OwnerId == selected.Request.SourceRevisionId.Value &&
                    input.RootId == selected.RootId && input.RootConfigurationRevision == selected.RootConfigurationRevision &&
                    input.BranchId == selected.BranchId && input.BranchGeneration == selected.BranchGeneration &&
                    input.MemberId == selected.MemberId && input.InputId == selected.InputId &&
                    input.Activity.Id == selected.ActivityId && input.Activity.RowVersion == selected.ActivityGeneration,
                    cancellationToken).ConfigureAwait(false);
            return current
                ? await RefuseAsync(deferredReason, "deferred").ConfigureAwait(false)
                : await RefuseAsync("visio-binding-changed", "stale").ConfigureAwait(false);
        }
    }

    private static async Task RecordRefusalAsync(IDbContextFactory<FluxKnowledgeDbContext> factory, VisioScheduledWork selected,
        string reasonCode, string disposition, VisioRetainedInputRefusal? retainedInput, RetainedProcessorException? nativeFailure,
        CancellationToken cancellationToken)
    {
        await using var context = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        // Keep exact evidence even if the selected source rows were concurrently removed.
        var activityGeneration = Convert.ToHexString(selected.ActivityGeneration);
        var artifactGeneration = retainedInput?.ArtifactGeneration is { } generation ? Convert.ToHexString(generation) : null;
        var correlationId = retainedInput is null ? $"visio-activity:{selected.ActivityId:D}" :
            FormattableString.Invariant($"visio-attention:{selected.ActivityId:N}:{activityGeneration}:{selected.RootId:N}:{selected.RootConfigurationRevision}:{selected.BranchId:N}:{selected.BranchGeneration}:{selected.MemberId:N}:{retainedInput.ByteLength}:{artifactGeneration ?? "-"}");
        var receipt = OperatorEventAppender.Create(new OperatorEventDraft(
            RefusalEvent, "desktop_companion", disposition == "attention" ? "warning" : "information",
            "desktop-companion", DateTimeOffset.UtcNow, CorrelationId: correlationId));
        var (nativeReasonCode, nativeErrorCode, nativeHResult) = ReadNativeFailure(nativeFailure);
        receipt.DetailsJson = JsonSerializer.Serialize(new
        {
            reasonCode, disposition, ownerId = selected.Request.SourceRevisionId.Value, selected.RootId, selected.RootConfigurationRevision,
            selected.BranchId, selected.BranchGeneration, selected.MemberId, selected.InputId, selected.ActivityId,
            activityGeneration, recordId = selected.Delivery?.RecordId,
            jobId = selected.Delivery?.JobId, dispatchId = selected.Delivery?.DispatchId,
            jobLeaseGeneration = selected.Delivery?.JobLeaseGeneration,
            dispatchGeneration = selected.Delivery?.DispatchGeneration, dispatchLeaseGeneration = selected.Delivery?.DispatchLeaseGeneration,
            retainedInputBytes = retainedInput?.ByteLength, artifactId = retainedInput?.ArtifactId, artifactGeneration,
            nativeReasonCode, nativeErrorCode, nativeHResult
        });
        if (retainedInput is not null)
        {
            // The correlation key includes every observed generation. Keep one attention receipt even on overlap.
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO [AuditEvents] ([CorrelationId], [EventFamily], [Severity], [EventType], [Actor], [DetailsJson], [OccurredAtUtc])
                SELECT {receipt.CorrelationId}, {receipt.EventFamily}, {receipt.Severity}, {receipt.EventType}, {receipt.Actor},
                    {receipt.DetailsJson}, {receipt.OccurredAtUtc}
                WHERE NOT EXISTS (SELECT 1 FROM [AuditEvents] WITH (UPDLOCK, HOLDLOCK)
                    WHERE [CorrelationId] = {receipt.CorrelationId} AND [EventType] = {receipt.EventType})
                """, cancellationToken).ConfigureAwait(false);
            return;
        }
        context.AuditEvents.Add(receipt);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private static (string? Reason, int? ErrorCode, int? HResult) ReadNativeFailure(RetainedProcessorException? failure)
    {
        string? reason = null;
        int? errorCode = null;
        int? hresult = null;
        for (var cause = failure?.InnerException; cause is not null; cause = cause.InnerException)
        {
            if (cause is RetainedProcessorException retained)
            {
                var code = retained.OutcomeCode;
                if (code.Length <= 128 && code.StartsWith("visio-", StringComparison.Ordinal) &&
                    code.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-'))
                    reason ??= code;
            }
            else
                hresult = cause.HResult;
            if (cause is Win32Exception win32)
                errorCode = win32.NativeErrorCode;
        }
        return (reason, errorCode, hresult);
    }

    public static async Task<int> ExecuteAsync(
        DocumentReprocessRequest request,
        IDbContextFactory<FluxKnowledgeDbContext> factory,
        IRetainedSourceReader sourceReader,
        IVisioDocumentExtractor extractor,
        TextWriter output,
        CancellationToken cancellationToken,
        string retainedRoot, IDeploymentValidationHold? deploymentHold = null)
    {
        if (deploymentHold?.IsHeld == true) return await WriteHeldAsync(output).ConfigureAwait(false);
        if (await TryRecoverExplicitAsync(request, factory, output, cancellationToken).ConfigureAwait(false)) return 0;
        if (extractor.GetUnavailableReason() is { } reason) throw new RetainedProcessorException(reason);
        SourceWorkAdmission admission;
        try
        {
            admission = await SourceCommandAdmission.PrepareAsync(factory, request.SourceRevisionId,
                request.ExpectedInputSha256, retainedRoot, cancellationToken).ConfigureAwait(false);
        }
        catch (SourceWorkDeferredException)
        {
            await output.WriteLineAsync("{\"outcomeCode\":\"source-work-not-admitted\"}").ConfigureAwait(false);
            return 1;
        }
        await using var branchContext = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var branchId = await branchContext.SourceProcessorBranches.AsNoTracking()
            .Where(branch => branch.SourceRevisionId == request.SourceRevisionId.Value &&
                branch.InputSha256 == request.ExpectedInputSha256 &&
                branch.ProcessorFingerprint == request.ExpectedProcessorFingerprint &&
                branch.ProcessorVersion == DocumentProcessingInput.Visio.ParentProcessorVersion &&
                branch.State == (int)RetainedProcessorBranchState.Completed)
            .Select(branch => (Guid?)branch.Id)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (branchId is null) throw new RetainedProcessorException("visio-preparation-pending");
        if (deploymentHold?.IsHeld == true) return await WriteHeldAsync(output).ConfigureAwait(false);
        var recordId = await new SqlRetainedTextRegistrationStore(factory, TimeProvider.System, retainedRoot, sourceAdmission: admission)
            .RegisterVisioBranchAsync(request, branchId.Value, cancellationToken).ConfigureAwait(false);
        if (recordId is null) throw new RetainedProcessorException("visio-registration-unavailable");
        return await ExecuteRegisteredAsync(request, branchId.Value, recordId.Value, factory, sourceReader,
            extractor, admission, output, cancellationToken, deploymentHold).ConfigureAwait(false);
    }

    /// <summary>Queues one explicit retry of a positively settled extraction, then uses the ordinary exact claim path.</summary>
    public static async Task<int> ExecuteTerminalRetryAsync(DocumentReprocessRequest request,
        IDbContextFactory<FluxKnowledgeDbContext> factory, IRetainedSourceReader sourceReader, IVisioDocumentExtractor extractor,
        TextWriter output, CancellationToken cancellationToken, string retainedRoot, IDeploymentValidationHold deploymentHold)
    {
        if (deploymentHold.IsHeld) return await WriteHeldAsync(output).ConfigureAwait(false);
        if (extractor.GetUnavailableReason() is { } unavailable) throw new RetainedProcessorException(unavailable);
        SourceWorkAdmission admission;
        try
        {
            admission = await SourceCommandAdmission.PrepareAsync(factory, request.SourceRevisionId,
                request.ExpectedInputSha256, retainedRoot, cancellationToken).ConfigureAwait(false);
        }
        catch (SourceWorkDeferredException)
        {
            await output.WriteLineAsync("{\"outcomeCode\":\"source-work-not-admitted\"}").ConfigureAwait(false);
            return 1;
        }
        var queued = await SqlVisioTerminalRetry.TryQueueAsync(factory, request, admission, deploymentHold, cancellationToken).ConfigureAwait(false);
        if (queued is null)
        {
            if (deploymentHold.IsHeld) return await WriteHeldAsync(output).ConfigureAwait(false);
            await output.WriteLineAsync("{\"outcomeCode\":\"visio-terminal-retry-not-eligible\"}").ConfigureAwait(false);
            return 1;
        }

        return await ExecuteRegisteredAsync(request, queued.BranchId, queued.RecordId, factory, sourceReader,
            extractor, admission, output, cancellationToken, deploymentHold).ConfigureAwait(false);
    }

    private static async Task<int> WriteHeldAsync(TextWriter output)
    {
        await output.WriteLineAsync(JsonSerializer.Serialize(new { outcomeCode = DeploymentHeldOutcome })).ConfigureAwait(false);
        return 1;
    }

    /// <summary>Drains exactly owned expired work after the caller has verified that no previous native session remains.</summary>
    public static async Task<bool> TryRecoverExplicitAsync(DocumentReprocessRequest request,
        IDbContextFactory<FluxKnowledgeDbContext> factory, TextWriter output, CancellationToken cancellationToken)
    {
        if (!await RecoverDrainingExecutionAsync(request, new SqlStageTransitionStore(factory), cancellationToken).ConfigureAwait(false))
            return false;
        await output.WriteLineAsync("{\"outcomeCode\":\"visio-expired-execution-cleaned\"}").ConfigureAwait(false);
        return true;
    }

    /// <summary>Runs only the registered extraction owned by the explicit request and prepared branch.</summary>
    public static async Task<int> ExecuteRegisteredAsync(DocumentReprocessRequest request, Guid branchId, Guid recordId,
        IDbContextFactory<FluxKnowledgeDbContext> factory, IRetainedSourceReader sourceReader, IVisioDocumentExtractor extractor,
        ISourceWorkAdmission admission, TextWriter output, CancellationToken cancellationToken,
        IDeploymentValidationHold? deploymentHold = null)
    {
        if (deploymentHold?.IsHeld == true) return await WriteHeldAsync(output).ConfigureAwait(false);
        var owner = $"visio-desktop:{Environment.ProcessId}:{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        await using var context = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var bindings = SqlRetainedTextRegistrationStore.ReadVisioBranchInputs(context).AsNoTracking();
        var current = await (
            from input in bindings
            join delivery in ReadRunnableDeliveries(context, now) on input.Activity.ResultingPipelineRecordId equals delivery.Record.Id
            where input.OwnerId == request.SourceRevisionId.Value && input.ContentHash == request.ExpectedInputSha256 &&
                  input.BranchId == branchId && delivery.Record.Id == recordId && delivery.Record.SourceRevisionId == input.InputId &&
                  delivery.Record.Revision == input.Activity.ResultingPipelineRecordRevision
            orderby delivery.Job.DueAtUtc, delivery.Dispatch.Id
            select new { Input = input, delivery.Job, delivery.Dispatch }).AsNoTracking().FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var selected = current is null ? null : ForInput(current.Input, current.Job, current.Dispatch) with { Request = request };
        var leaseDuration = TimeSpan.FromMinutes(12);
        var outbox = new SqlOutboxStore(factory, deploymentValidationHold: deploymentHold, sourceAdmission: admission);
        var dispatch = selected is null ? null :
            await outbox.ClaimScheduledVisioAsync(selected, owner, now, leaseDuration, cancellationToken).ConfigureAwait(false);
        if (dispatch is null)
        {
            if (deploymentHold?.IsHeld == true) return await WriteHeldAsync(output).ConfigureAwait(false);
            var jobState = await context.Jobs.AsNoTracking().Where(j => j.PipelineRecordId == recordId && j.Operation == PipelineOperations.ExtractVisio)
                .Select(j => new { j.PublicState, j.Reason }).SingleAsync(cancellationToken).ConfigureAwait(false);
            var complete = jobState.PublicState == (int)PublicJobState.Completed;
            await output.WriteLineAsync(JsonSerializer.Serialize(new { branchId, pipelineRecordId = recordId,
                outcomeCode = complete ? "visio-already-extracted" : jobState.Reason ?? "visio-not-claimed" })).ConfigureAwait(false);
            return complete ? 0 : 1;
        }
        var job = await new SqlJobClaimStore(factory, deploymentValidationHold: deploymentHold, sourceAdmission: admission)
            .ClaimScheduledVisioAsync(selected!, dispatch, owner, now, leaseDuration, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            await outbox.TryReleaseAsync(dispatch, now, CancellationToken.None).ConfigureAwait(false);
            if (deploymentHold?.IsHeld == true) return await WriteHeldAsync(output).ConfigureAwait(false);
            throw new RetainedProcessorException("visio-job-not-claimed");
        }
        if (deploymentHold?.IsHeld == true)
        {
            await DeferForValidationHoldAsync(factory, admission, dispatch, job, now).ConfigureAwait(false);
            return await WriteHeldAsync(output).ConfigureAwait(false);
        }
        var worker = await ExecuteClaimedAsync(request, factory, sourceReader, extractor, dispatch, job, branchId,
            admission, output, cancellationToken, WithClaimedLeases(selected!, dispatch, job)).ConfigureAwait(false);
        return worker.Result is not null ? 0 : 1;
    }

    private static async ValueTask DeferForValidationHoldAsync(IDbContextFactory<FluxKnowledgeDbContext> factory,
        ISourceWorkAdmission admission, ClaimedDispatchMessage dispatch, ClaimedJob job, DateTimeOffset now)
    {
        try
        {
            await new SqlStageTransitionStore(factory, sourceAdmission: admission).RetryAsync(
                new StageRetryRequest(dispatch, job, now, "source-work-deferred", nameof(VisioDocumentPipelineRunner)),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (InvalidOperationException failure) when (IsLostRetryOwnership(failure))
        {
            // A concurrent source change or settlement owns any remaining cleanup.
        }
    }

    private static bool IsLostRetryOwnership(InvalidOperationException failure) => failure.Message is
        "The retry no longer owns the exact durable stage delivery." or
        "The retry Job or DispatchMessage lease was lost." or
        "The source admission deferral no longer owns live source-linked work.";

    private static async Task<ExtractVisioStageWorker> ExecuteClaimedAsync(DocumentReprocessRequest request,
        IDbContextFactory<FluxKnowledgeDbContext> factory, IRetainedSourceReader sourceReader, IVisioDocumentExtractor extractor,
        ClaimedDispatchMessage dispatch, ClaimedJob job, Guid branchId,
        ISourceWorkAdmission admission, TextWriter output, CancellationToken cancellationToken, VisioScheduledWork exactWork)
    {
        var transitions = new SqlStageTransitionStore(factory, sourceAdmission: admission)
        {
            RevalidateVisioBinding = (context, token) => HasCurrentVisioBindingAsync(context, request, branchId, exactWork, job, token)
        };
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var monitorStop = new CancellationTokenSource();
        var monitor = MonitorSourceAsync(factory, request, job, run, monitorStop.Token);
        var fencedExtractor = new CleanupFencedVisioExtractor(extractor, factory, job, dispatch);
        var worker = new ExtractVisioStageWorker(sourceReader, new SqlPipelineStore(factory), fencedExtractor, transitions,
            TimeProvider.System, isMonitorCancellation: () => !cancellationToken.IsCancellationRequested,
            settleFailure: (failure, token) => SettleVisioFailureAsync(request, branchId, exactWork, admission,
                transitions, failure, token));
        try { await worker.ExecuteAsync(new StageWorkItem(dispatch, job), run.Token).ConfigureAwait(false); }
        catch (RetainedProcessorException failure) when (failure.OutcomeCode == ExtractVisioStageWorker.CleanupUnprovenOutcome)
        {
            await MarkCleanupUnprovenAsync(factory, job, dispatch).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await monitorStop.CancelAsync().ConfigureAwait(false);
            await monitor.ConfigureAwait(false);
        }
        if ((worker.OutcomeCode == ExtractVisioStageWorker.StaleSourceOutcome || ExtractVisioStageWorker.IsNativeContention(worker.OutcomeCode)) &&
            !await RecoverDrainingExecutionAsync(request, transitions, CancellationToken.None,
                exactWork, cleanedActive: new StageWorkItem(dispatch, job), activeBranchId: branchId).ConfigureAwait(false))
        {
            try
            {
                await transitions.RetryAsync(new StageRetryRequest(dispatch, job, DateTimeOffset.UtcNow.AddMinutes(2),
                    "source-work-deferred", nameof(VisioDocumentPipelineRunner)), CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidOperationException failure) when (IsLostRetryOwnership(failure))
            {
                // A concurrent settlement or lost lease leaves this old extraction with no authority to mutate the job.
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        await output.WriteLineAsync(JsonSerializer.Serialize(new
        {
            branchId, pipelineRecordId = job.PipelineRecordId.Value, worker.OutcomeCode,
            pageCount = worker.Result?.Extraction.Pages.Count, worker.Result?.ShapeCount,
            worker.Result?.ConnectionCount, worker.Result?.ElapsedMilliseconds, worker.Result?.PrivateBytes
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web))).ConfigureAwait(false);
        return worker;
    }

    private static async Task MarkCleanupUnprovenAsync(IDbContextFactory<FluxKnowledgeDbContext> factory,
        ClaimedJob job, ClaimedDispatchMessage dispatch)
    {
        await using var context = await factory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
        // The prearmed hold survives regardless of whether this diagnostic update succeeds.
        await ReadExactVisioClaim(context, job, dispatch, requireLive: false)
            .Where(row => row.ErrorDetails == VisioScheduledClaimFence.PrivateInputProofRequired)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Reason, ExtractVisioStageWorker.CleanupUnprovenOutcome))
            .ConfigureAwait(false);
    }

    private static IQueryable<JobEntity> ReadExactVisioClaim(FluxKnowledgeDbContext context,
        ClaimedJob job, ClaimedDispatchMessage dispatch, bool requireLive) =>
        context.Jobs.Where(row => row.Id == job.JobId.Value && row.PipelineRecordId == job.PipelineRecordId.Value &&
                row.SourceRevision == job.SourceRevision && row.Stage == (int)PipelineStage.Extract &&
                row.Operation == PipelineOperations.ExtractVisio && row.PublicState == (int)PublicJobState.WorkerProcessing &&
                EF.Functions.Collate(row.LeaseOwner!, "Latin1_General_100_BIN2") == job.LeaseOwner &&
                row.LeaseGeneration == job.LeaseGeneration && (!requireLive || row.LeaseExpiresAtUtc > DateTimeOffset.UtcNow) &&
                context.OutboxMessages.Any(delivery => delivery.Id == dispatch.DispatchMessageId.Value &&
                    delivery.JobId == row.Id && delivery.PipelineRecordId == row.PipelineRecordId &&
                    delivery.SourceRevision == row.SourceRevision && delivery.Stage == row.Stage &&
                    delivery.Operation == PipelineOperations.ExtractVisio && delivery.DispatchGeneration == dispatch.DispatchGeneration &&
                    delivery.IdempotencyKey == dispatch.IdempotencyKey && delivery.DispatchedAtUtc == null &&
                    delivery.CompletedArtifactId == null && delivery.LeaseGeneration == dispatch.LeaseGeneration &&
                    EF.Functions.Collate(delivery.LeaseOwner!, "Latin1_General_100_BIN2") == dispatch.LeaseOwner &&
                    (!requireLive || delivery.LeaseExpiresAtUtc > DateTimeOffset.UtcNow)));

    private sealed class CleanupFencedVisioExtractor(IVisioDocumentExtractor inner,
        IDbContextFactory<FluxKnowledgeDbContext> factory, ClaimedJob job, ClaimedDispatchMessage dispatch) : IVisioDocumentExtractor
    {
        public string? GetUnavailableReason() => inner.GetUnavailableReason();

        public async ValueTask<VisioDocumentResult> ExtractAsync(RetainedSourceBytes retained, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Persist before COM or scratch creation. A crash or missing SQL acknowledgement leaves the hold in place.
            await SetCleanupHoldAsync(armed: true).ConfigureAwait(false);
            VisioDocumentResult result;
            try
            {
                result = await inner.ExtractAsync(retained, cancellationToken).ConfigureAwait(false);
            }
            catch (RetainedProcessorException failure) when (failure.OutcomeCode != ExtractVisioStageWorker.CleanupUnprovenOutcome)
            {
                await SetCleanupHoldAsync(armed: false).ConfigureAwait(false);
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await SetCleanupHoldAsync(armed: false).ConfigureAwait(false);
                throw;
            }
            catch (Exception failure) when (failure is not RetainedProcessorException &&
                failure is IOException or UnauthorizedAccessException)
            {
                throw Unproven("visio-native-cleanup-outcome-unconfirmed", failure);
            }
            await SetCleanupHoldAsync(armed: false).ConfigureAwait(false);
            return result;
        }

        private async Task SetCleanupHoldAsync(bool armed)
        {
            const string hold = VisioScheduledClaimFence.PrivateInputProofRequired;
            var expected = armed ? null : hold;
            var replacement = armed ? hold : null;
            await using var execution = await factory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
            var changed = await execution.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var context = await factory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
                await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted).ConfigureAwait(false);
                await SqlPublishedPassageSelection.AcquireFenceAsync(context, CancellationToken.None).ConfigureAwait(false);
                // Match the ordinary transition's dispatch-before-job lock order. A
                // blocked read can outlast the lease, so sample SQL time after both locks.
                var lockedDispatch = await context.OutboxMessages.FromSqlInterpolated($"""
                    SELECT * FROM [OutboxMessages] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {dispatch.DispatchMessageId.Value}
                    """).Select(row => row.Id).SingleOrDefaultAsync().ConfigureAwait(false);
                var lockedJob = await context.Jobs.FromSqlInterpolated($"""
                    SELECT * FROM [Jobs] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {job.JobId.Value}
                    """).Select(row => row.Id).SingleOrDefaultAsync().ConfigureAwait(false);
                if (lockedDispatch == Guid.Empty || lockedJob == Guid.Empty) return false;

                var updated = await ReadExactVisioClaim(context, job, dispatch, requireLive: true)
                    .Where(row => row.ErrorDetails == expected)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.ErrorDetails, replacement))
                    .ConfigureAwait(false);
                if (updated != 1) return false;
                await transaction.CommitAsync().ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
            if (!changed)
                throw Unproven(armed ? "visio-native-cleanup-arm-unconfirmed" : "visio-native-cleanup-settlement-unconfirmed");
        }

        private static RetainedProcessorException Unproven(string reason, Exception? inner = null) =>
            new(ExtractVisioStageWorker.CleanupUnprovenOutcome, innerException: new RetainedProcessorException(reason, innerException: inner));
    }

    private static async Task MonitorSourceAsync(
        IDbContextFactory<FluxKnowledgeDbContext> factory,
        DocumentReprocessRequest request,
        ClaimedJob job,
        CancellationTokenSource run,
        CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await using var context = await factory.CreateDbContextAsync(stop).ConfigureAwait(false);
                var now = DateTimeOffset.UtcNow;
                var eligible = await (from owner in context.SourceRevisions
                                      join root in context.SourceRootConfigurations on owner.SourceRootId equals root.Id
                                      where owner.Id == request.SourceRevisionId.Value && owner.ContentSha256 == request.ExpectedInputSha256 &&
                                            owner.SuppressedAtUtc == null && root.State == (int)SourceRootState.Enabled
                                      select owner.Id).AnyAsync(stop).ConfigureAwait(false);
                eligible &= await context.Jobs.AnyAsync(j => j.Id == job.JobId.Value && j.LeaseOwner == job.LeaseOwner &&
                    j.LeaseGeneration == job.LeaseGeneration && j.LeaseExpiresAtUtc > now && j.PublicState == (int)PublicJobState.WorkerProcessing, stop).ConfigureAwait(false);
                if (!eligible) { await run.CancelAsync().ConfigureAwait(false); return; }
                await Task.Delay(TimeSpan.FromSeconds(1), stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException)
        {
            await run.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async ValueTask<string> SettleVisioFailureAsync(DocumentReprocessRequest request, Guid branchId,
        VisioScheduledWork exactWork, ISourceWorkAdmission admission, SqlStageTransitionStore transitions,
        StageFailureRequest failure, CancellationToken cancellationToken)
    {
        var (job, delivery) = (failure.CurrentJob, failure.DispatchMessage);
        var outcome = failure.Reason;
        var settled = await transitions.TryFailOwnedVisioAsync(async (context, token) =>
        {
            var now = DateTimeOffset.UtcNow;
            var owned = ReadOwnedVisioExecutions(context, now, request, branchId, job, delivery, includeEnabled: true);
            owned = owned.Where(row => row.RootId == exactWork.RootId && row.BranchGeneration == exactWork.BranchGeneration &&
                row.MemberId == exactWork.MemberId && row.InputId == exactWork.InputId && row.Activity.Id == exactWork.ActivityId);
            var candidates = await owned.Take(2).ToArrayAsync(token).ConfigureAwait(false);
            if (candidates.Length != 1) return null;
            var current = candidates[0];
            if (current.SourceRemoved)
            {
                outcome = SourceRemoved;
                return (failure, current.Activity, current.Job, current.Dispatch, true);
            }

            if (current.Job.LeaseExpiresAtUtc <= now || current.Dispatch.LeaseExpiresAtUtc <= now ||
                !await HasCurrentVisioBindingAsync(context, request, branchId, exactWork, job, token).ConfigureAwait(false) ||
                !await SqlSourceWorkEligibility.IsAvailableAsync(context, job.PipelineRecordId.Value, token, admission).ConfigureAwait(false))
                return null;
            outcome = failure.Reason;
            return (failure, current.Activity, current.Job, current.Dispatch, false);
        }, cancellationToken).ConfigureAwait(false);
        return settled ? outcome : ExtractVisioStageWorker.StaleSourceOutcome;
    }

    private static Task<bool> HasCurrentVisioBindingAsync(FluxKnowledgeDbContext context, DocumentReprocessRequest request,
        Guid branchId, VisioScheduledWork exactWork, ClaimedJob job, CancellationToken token)
    {
        var claim = FormattableString.Invariant($"{{\"claimLeaseGeneration\":{job.LeaseGeneration}}}");
        var inputs = SqlRetainedTextRegistrationStore.ReadVisioBranchInputs(context).Where(input =>
            input.OwnerId == request.SourceRevisionId.Value && input.ContentHash == request.ExpectedInputSha256 &&
            input.BranchId == branchId && input.Activity.ResultingPipelineRecordId == job.PipelineRecordId.Value &&
            input.Activity.ResultingPipelineRecordRevision == job.SourceRevision && input.Activity.State == (int)SourceActivityState.Running &&
            input.Activity.AttemptEvidenceJson == claim &&
            !context.DocumentPublications.Any(publication => publication.OwnerSourceRevisionId == input.OwnerId) &&
            context.PipelineRecords.Any(record => record.Id == job.PipelineRecordId.Value && record.Revision == job.SourceRevision &&
                record.SourceRevisionId == input.InputId && record.ContentHash == request.ExpectedInputSha256 &&
                record.CurrentStage == (int)PipelineStage.Extract && !record.IsDeleted) &&
            ReadEligiblePreparations(context).Any(preparation => preparation.Id == input.PreparationActivityId && preparation.SourceRevisionId == input.OwnerId));
        return inputs.AnyAsync(input => input.RootId == exactWork.RootId && input.RootConfigurationRevision == exactWork.RootConfigurationRevision &&
                input.BranchGeneration == exactWork.BranchGeneration && input.MemberId == exactWork.MemberId &&
                input.InputId == exactWork.InputId && input.Activity.Id == exactWork.ActivityId, token);
    }

    private static IQueryable<DrainingExecution> ReadOwnedVisioExecutions(FluxKnowledgeDbContext context, DateTimeOffset now,
        DocumentReprocessRequest request, Guid? branchId, ClaimedJob job, ClaimedDispatchMessage delivery, bool includeEnabled) =>
        ReadDrainingExecutions(context, now, expiredOnly: false, includeEnabled: includeEnabled).Where(row =>
            row.OwnerId == request.SourceRevisionId.Value && row.ContentHash == request.ExpectedInputSha256 && row.BranchId == branchId &&
            row.Job.Id == job.JobId.Value && row.Job.PipelineRecordId == job.PipelineRecordId.Value &&
            row.Job.SourceRevision == job.SourceRevision && row.Job.LeaseOwner == job.LeaseOwner &&
            row.Job.LeaseGeneration == job.LeaseGeneration && row.Dispatch.Id == delivery.DispatchMessageId.Value &&
            row.Dispatch.IdempotencyKey == delivery.IdempotencyKey && row.Dispatch.DispatchGeneration == delivery.DispatchGeneration &&
            row.Dispatch.LeaseOwner == delivery.LeaseOwner && row.Dispatch.LeaseGeneration == delivery.LeaseGeneration);

    private static ValueTask<bool> RecoverDrainingExecutionAsync(
        DocumentReprocessRequest request,
        SqlStageTransitionStore transitions,
        CancellationToken cancellationToken,
        VisioScheduledWork? exactWork = null, StageWorkItem? cleanedActive = null, Guid? activeBranchId = null)
    {
        if (request.ExpectedProcessorFingerprint != DocumentProcessingInput.Visio.ParentProcessorFingerprint)
            return ValueTask.FromResult(false);
        return transitions.TryFailOwnedVisioAsync(async (context, token) =>
        {
            var now = DateTimeOffset.UtcNow;
            var executions = cleanedActive is { Job: var activeJob, DispatchMessage: var activeDelivery }
                ? ReadOwnedVisioExecutions(context, now, request, activeBranchId, activeJob, activeDelivery, includeEnabled: false).Where(row => row.SourceRemoved)
                : ReadDrainingExecutions(context, now).Where(row => row.OwnerId == request.SourceRevisionId.Value &&
                    row.ContentHash == request.ExpectedInputSha256);
            if (exactWork?.Delivery is { } delivery)
            {
                executions = executions.Where(row => row.RootId == exactWork.RootId && row.BranchId == exactWork.BranchId &&
                    row.BranchGeneration == exactWork.BranchGeneration && row.MemberId == exactWork.MemberId &&
                    row.InputId == exactWork.InputId && row.Activity.Id == exactWork.ActivityId &&
                    row.Job.Id == delivery.JobId &&
                    row.Job.PipelineRecordId == delivery.RecordId && row.Job.SourceRevision == delivery.RecordRevision &&
                    row.Job.LeaseGeneration == delivery.JobLeaseGeneration && row.Dispatch.Id == delivery.DispatchId &&
                    row.Dispatch.DispatchGeneration == delivery.DispatchGeneration &&
                    row.Dispatch.LeaseGeneration == delivery.DispatchLeaseGeneration);
                if (cleanedActive is null)
                    executions = executions.Where(row => row.RootConfigurationRevision == exactWork.RootConfigurationRevision &&
                        row.Activity.RowVersion == exactWork.ActivityGeneration);
            }
            var candidate = await executions.OrderBy(row => row.Job.LeaseExpiresAtUtc).ThenBy(row => row.Job.Id)
                .ThenBy(row => row.Dispatch.Id).FirstOrDefaultAsync(token).ConfigureAwait(false);
            if (candidate is null) return null;
            var j = candidate.Job;
            var d = candidate.Dispatch;
            var failure = new StageFailureRequest(
                new ClaimedDispatchMessage(new DispatchMessageId(d.Id), new PipelineRecordId(d.PipelineRecordId), d.SourceRevision,
                    (PipelineStage)d.Stage, d.Operation, d.DispatchGeneration, d.IdempotencyKey, d.DueAtUtc, d.LeaseOwner!, d.LeaseExpiresAtUtc!.Value, d.LeaseGeneration),
                new ClaimedJob(new JobId(j.Id), new PipelineRecordId(j.PipelineRecordId), j.SourceRevision, (PipelineStage)j.Stage,
                    j.Operation, (PublicJobState)j.PublicState, j.DueAtUtc, j.AttemptCount, j.LeaseOwner!, j.LeaseExpiresAtUtc!.Value, j.LeaseGeneration),
                "visio-expired-execution-cleaned", null, nameof(VisioDocumentPipelineRunner));
            return (failure, candidate.Activity, j, d, candidate.SourceRemoved);
        }, cancellationToken);
    }

    private static IQueryable<DrainingExecution> ReadDrainingExecutions(FluxKnowledgeDbContext context, DateTimeOffset now,
        bool expiredOnly = true, bool includeEnabled = false) =>
                              from owner in context.SourceRevisions
                               join root in context.SourceRootConfigurations on owner.SourceRootId equals root.Id
                               join branch in context.SourceProcessorBranches on owner.Id equals branch.SourceRevisionId
                               join member in context.SourceProcessorBranchMembers on branch.Id equals member.BranchId
                               join input in context.SourceRevisions on member.ChildSourceRevisionId equals input.Id
                               join activity in context.SourceActivities on member.ChildSourceActivityId equals activity.Id
                               join record in context.PipelineRecords on input.Id equals record.SourceRevisionId
                               join job in VisioScheduledClaimFence.WithNativeCleanupProof(context) on record.Id equals job.PipelineRecordId
                               join dispatch in context.OutboxMessages on job.Id equals dispatch.JobId
                               where owner.OriginKind == 0 && owner.Extension == ".vsdx" &&
                                     (includeEnabled || root.State != (int)SourceRootState.Enabled || owner.SuppressedAtUtc != null) &&
                                     branch.InputSha256 == owner.ContentSha256 &&
                                     branch.ProcessorFingerprint == DocumentProcessingInput.Visio.ParentProcessorFingerprint &&
                                     branch.ProcessorVersion == DocumentProcessingInput.Visio.ParentProcessorVersion &&
                                     member.Disposition == "completed" && activity.SourceRevisionId == input.Id &&
                                     activity.ResultingPipelineRecordId == record.Id && activity.ResultingPipelineRecordRevision == record.Revision &&
                                     input.Classification == DocumentProcessingInput.VisioClassification && input.ParentSourceRevisionId == owner.Id &&
                                     input.SourceRootId == owner.SourceRootId && input.ContentSha256 == owner.ContentSha256 &&
                                     job.SourceRevision == record.Revision && job.Stage == (int)PipelineStage.Extract &&
                                     job.Operation == PipelineOperations.ExtractVisio && job.PublicState == (int)PublicJobState.WorkerProcessing &&
                                     job.LeaseOwner != null && job.LeaseExpiresAtUtc != null && (!expiredOnly || job.LeaseExpiresAtUtc < now) &&
                                     dispatch.Operation == PipelineOperations.ExtractVisio && dispatch.DispatchedAtUtc == null &&
                                     dispatch.CompletedArtifactId == null &&
                                     dispatch.PipelineRecordId == job.PipelineRecordId && dispatch.SourceRevision == job.SourceRevision &&
                                     dispatch.Stage == job.Stage && dispatch.LeaseExpiresAtUtc != null && (!expiredOnly || dispatch.LeaseExpiresAtUtc < now) &&
                                     EF.Functions.Collate(dispatch.LeaseOwner, "Latin1_General_100_BIN2") ==
                                     EF.Functions.Collate(job.LeaseOwner, "Latin1_General_100_BIN2")
                               select new DrainingExecution
                               {
                                   RootId = root.Id, RootConfigurationRevision = root.ConfigurationRevision, OwnerId = owner.Id,
                                   ContentHash = owner.ContentSha256, BranchId = branch.Id, BranchGeneration = branch.LeaseGeneration,
                                   MemberId = member.Id, InputId = input.Id, Activity = activity, Job = job, Dispatch = dispatch,
                                   SourceRemoved = owner.SuppressedAtUtc != null
                               };

    private sealed class DrainingExecution
    {
        public Guid RootId { get; init; }
        public long RootConfigurationRevision { get; init; }
        public Guid OwnerId { get; init; }
        public required string ContentHash { get; init; }
        public Guid BranchId { get; init; }
        public long BranchGeneration { get; init; }
        public Guid MemberId { get; init; }
        public Guid InputId { get; init; }
        public required SourceActivityEntity Activity { get; init; }
        public required JobEntity Job { get; init; }
        public required OutboxMessageEntity Dispatch { get; init; }
        public bool SourceRemoved { get; init; }
    }
}
