using System.Security.Cryptography;
using System.Threading.Channels;
using FluxKnowledge.Application.Contracts;
using FluxKnowledge.Application.Indexing;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Pipeline;
using FluxKnowledge.Application.Sources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FluxKnowledge.Infrastructure.Usearch;

public sealed class DerivedIndexRecoveryCoordinator : IDerivedIndexRecoveryStatus, IDerivedIndexRecoverySignal
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly InvalidOperationException? _configurationFailure;
    private readonly DerivedIndexFileSystem? _fileSystem;
    private readonly IStatusEventPublisher? _statusPublisher;
    private readonly IDeploymentValidationHold? _deploymentHold;
    private readonly ILogger<DerivedIndexRecoveryCoordinator>? _logger;
    private readonly TimeProvider _timeProvider;
    private readonly DerivedIndexRecoveryOptions _options;
    private readonly Func<string, FileAttributes> _getActivePathAttributes;
    private readonly Channel<DerivedIndexRecoveryFault> _signals = Channel.CreateBounded<DerivedIndexRecoveryFault>(1);
    private DerivedIndexRecoverySnapshot _snapshot = new(DerivedIndexRecoveryState.Starting, null, null, null, null, 0);
    private int _attempts;
    private int _episodeDetectionRecorded;

    public DerivedIndexRecoveryCoordinator(IServiceScopeFactory scopeFactory,
        UsearchIndexConfiguration configuration, TimeProvider timeProvider, IStatusEventPublisher? statusPublisher = null,
        DerivedIndexRecoveryOptions? options = null, Func<string, FileAttributes>? getActivePathAttributes = null,
        IDeploymentValidationHold? deploymentHold = null, ILogger<DerivedIndexRecoveryCoordinator>? logger = null)
    {
        _scopeFactory = scopeFactory; _configurationFailure = configuration.Failure; _timeProvider = timeProvider; _statusPublisher = statusPublisher;
        _deploymentHold = deploymentHold;
        _logger = logger;
        _options = options ?? DerivedIndexRecoveryOptions.Default;
        _getActivePathAttributes = getActivePathAttributes ?? File.GetAttributes;
    }

    public DerivedIndexRecoveryCoordinator(IServiceScopeFactory scopeFactory,
        DerivedIndexFileSystem fileSystem, TimeProvider timeProvider, IStatusEventPublisher? statusPublisher = null,
        DerivedIndexRecoveryOptions? options = null, Func<string, FileAttributes>? getActivePathAttributes = null,
        IDeploymentValidationHold? deploymentHold = null, ILogger<DerivedIndexRecoveryCoordinator>? logger = null)
    {
        _scopeFactory = scopeFactory; _timeProvider = timeProvider; _statusPublisher = statusPublisher;
        _deploymentHold = deploymentHold;
        _logger = logger;
        _options = options ?? DerivedIndexRecoveryOptions.Default;
        _fileSystem = fileSystem;
        _getActivePathAttributes = getActivePathAttributes ?? File.GetAttributes;
    }

    public DerivedIndexRecoverySnapshot Snapshot => Volatile.Read(ref _snapshot);

    public void Notify(DerivedIndexRecoveryFault fault)
    {
        while (true)
        {
            var current = Snapshot;
            if (current.State is DerivedIndexRecoveryState.RetryScheduled or DerivedIndexRecoveryState.OperatorActionRequired)
            {
                return;
            }
            if (current.State == DerivedIndexRecoveryState.Recovering)
            {
                return;
            }

            var recovering = new DerivedIndexRecoverySnapshot(DerivedIndexRecoveryState.Recovering,
                fault.ActiveGenerationId ?? current.ActiveGenerationId, null, null, fault.Category, 0);
            if (!ReferenceEquals(Interlocked.CompareExchange(ref _snapshot, recovering, current), current)) continue;
            PublishSynchronously();
            _signals.Writer.TryWrite(fault);
            return;
        }
    }

    public ValueTask<DerivedIndexRecoveryFault> WaitAsync(CancellationToken cancellationToken) =>
        _signals.Reader.ReadAsync(cancellationToken);

    public async ValueTask RunOnceAsync(CancellationToken cancellationToken, bool retryDueWaited = false)
    {
        var beforeAttempt = Snapshot;
        if (beforeAttempt.State == DerivedIndexRecoveryState.OperatorActionRequired ||
            !retryDueWaited && beforeAttempt.State == DerivedIndexRecoveryState.RetryScheduled &&
            beforeAttempt.NextRetryAtUtc is { } retryAt && retryAt > _timeProvider.GetUtcNow())
        {
            return;
        }

        if (_configurationFailure is { } configurationFailure)
        {
            await RecordConfigurationFailureAsync(configurationFailure, cancellationToken);
            return;
        }

        IDerivedIndexRecoveryStore? recoveryStore = null;
        DerivedIndexFileSystem? fileSystem = null;
        Guid? activeId = beforeAttempt.ActiveGenerationId;
        string? replacementPath = null;
        var sqlUpdated = false;
        var recoveryEpisode = IsRecoveryEpisode(beforeAttempt);
        var detectionRecorded = Volatile.Read(ref _episodeDetectionRecorded) != 0;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            recoveryStore = scope.ServiceProvider.GetRequiredService<IDerivedIndexRecoveryStore>();
            if (scope.ServiceProvider.GetService<ISegmentedIndexStore>() is { } segmented &&
                await segmented.IsRequiredAsync(cancellationToken))
            {
                try { await ProbeSegmentedAsync(scope.ServiceProvider, segmented, beforeAttempt, cancellationToken); }
                catch (PublicationSnapshotConflictException)
                {
                    // A canonical mutation can invalidate capture or a native query
                    // lease during startup. Re-probe fresh state without treating
                    // normal contention as a permanent configuration failure.
                    var updating = new DerivedIndexRecoverySnapshot(DerivedIndexRecoveryState.IndexUpdating,
                        beforeAttempt.ActiveGenerationId, beforeAttempt.LastCompletedAtUtc, null, null, 0,
                        IsProjectionUnavailable: true);
                    if (ReferenceEquals(Interlocked.CompareExchange(ref _snapshot, updating, beforeAttempt), beforeAttempt))
                        await PublishAsync(cancellationToken);
                }
                return;
            }
            if (beforeAttempt.State == DerivedIndexRecoveryState.Healthy)
            {
                if (await TryCompleteHealthyProbeAsync(scope.ServiceProvider, recoveryStore, beforeAttempt, cancellationToken)) return;
                // Shared ownership has ended. Recovery always uses fresh SQL under Exclusive.
                beforeAttempt = Snapshot;
                activeId = beforeAttempt.ActiveGenerationId;
                recoveryEpisode = IsRecoveryEpisode(beforeAttempt);
                detectionRecorded = Volatile.Read(ref _episodeDetectionRecorded) != 0;
            }
            var started = _timeProvider.GetUtcNow();
            if (recoveryEpisode)
            {
                await EnsureDetectionAsync(recoveryStore, activeId, beforeAttempt.FailureCategory, cancellationToken);
                detectionRecorded = true;
            }
            await using var lease = await recoveryStore.TryAcquireExclusiveLeaseAsync(TimeSpan.Zero, cancellationToken);
            if (lease is null)
            {
                if (recoveryEpisode)
                {
                    await recoveryStore.AppendAuditAsync(new("recovery_lock_contended", activeId, beforeAttempt.FailureCategory, _attempts,
                        TimeSpan.Zero, null, 0), cancellationToken);
                    if (detectionRecorded) await MarkRecoveringAsync(activeId, beforeAttempt.FailureCategory ?? DerivedIndexRecoveryFailureCategory.TransientIo, cancellationToken);
                }
                return;
            }

            var sql = await recoveryStore.ReadActiveAsync(cancellationToken);
            activeId = sql.ActiveGenerationId;
            if (sql.IsPublicationLag && _deploymentHold?.IsHeld != true)
            {
                var publisher = scope.ServiceProvider.GetRequiredService<UsearchGenerationBuilder>();
                try
                {
                    var candidate = await publisher.BuildAndPlaceAsync(Guid.NewGuid(), cancellationToken);
                    scope.ServiceProvider.GetRequiredService<UsearchGenerationValidator>()
                        .Validate(candidate.Generation.IndexPath, candidate.Generation, candidate.Vectors);
                    if (await recoveryStore.TryActivatePublicationCandidateAsync(candidate, cancellationToken))
                    {
                        sqlUpdated = true;
                        sql = await recoveryStore.ReadActiveAsync(cancellationToken);
                        activeId = sql.ActiveGenerationId;
                    }
                }
                catch (NoEligibleVectorsException)
                {
                    // Suppressed vectors may still exist in SQL; this is not a validated empty catalogue.
                }
            }
            if (sql.IsProjectionUnavailable)
            {
                if (sql.IsValidatedEmptyCatalogue) throw new SqlMembershipValidationException();
                var updating = new DerivedIndexRecoverySnapshot(DerivedIndexRecoveryState.IndexUpdating, activeId,
                    beforeAttempt.LastCompletedAtUtc, null, null, 0, IsProjectionUnavailable: true);
                if (ReferenceEquals(Interlocked.CompareExchange(ref _snapshot, updating, beforeAttempt), beforeAttempt))
                {
                    _attempts = 0;
                    Volatile.Write(ref _episodeDetectionRecorded, 0);
                    await PublishAsync(cancellationToken);
                }
                return;
            }
            if (sql.IsValidatedEmptyCatalogue)
            {
                ValidateValidatedEmptyCatalogue(sql);
                if (recoveryEpisode)
                {
                    await recoveryStore.AppendAuditAsync(new("recovery_attempt", null, null, _attempts + 1,
                        TimeSpan.Zero, null, 0), cancellationToken);
                    await recoveryStore.AppendAuditAsync(new("recovery_validation_succeeded", null, null, _attempts + 1,
                        _timeProvider.GetUtcNow() - started, null, 0), cancellationToken);
                    await CompleteAsync(recoveryStore, null, started, 0, cancellationToken, isValidatedEmptyCatalogue: true);
                }
                else
                {
                    await CompleteProbeAsync(beforeAttempt, null, cancellationToken, isValidatedEmptyCatalogue: true);
                }

                return;
            }

            fileSystem = _fileSystem ?? scope.ServiceProvider.GetRequiredService<DerivedIndexFileSystem>();
            var builder = scope.ServiceProvider.GetRequiredService<UsearchGenerationBuilder>();
            var validator = scope.ServiceProvider.GetRequiredService<UsearchGenerationValidator>();
            var detectedCategory = ValidateProjection(sql, fileSystem, validator);

            if (detectedCategory is null)
            {
                if (recoveryEpisode)
                {
                    await recoveryStore.AppendAuditAsync(new("recovery_attempt", activeId, null, _attempts + 1,
                        TimeSpan.Zero, null, 0), cancellationToken);
                    await recoveryStore.AppendAuditAsync(new("recovery_validation_succeeded", activeId, null, _attempts + 1,
                        _timeProvider.GetUtcNow() - started, null, 0), cancellationToken);
                    await CompleteAsync(recoveryStore, activeId, started, 0, cancellationToken);
                }
                else
                {
                    await CompleteProbeAsync(beforeAttempt, activeId, cancellationToken);
                }
                return;
            }

            if (!detectionRecorded)
            {
                await EnsureDetectionAsync(recoveryStore, activeId, detectedCategory, cancellationToken);
                detectionRecorded = true;
            }
            await MarkRecoveringAsync(activeId, detectedCategory.Value, cancellationToken);
            await recoveryStore.AppendAuditAsync(new("recovery_attempt", activeId, detectedCategory, _attempts + 1,
                TimeSpan.Zero, null, 0), cancellationToken);

            var oldPath = sql.Generation!.IndexPath;
            var replacement = await builder.BuildRecoveryCandidateAsync(sql.Generation, sql.Membership, cancellationToken);
            replacementPath = replacement.IndexPath;
            if (!await recoveryStore.TryUpdateRecoveryPathAsync(activeId!.Value, oldPath, replacement.IndexPath,
                    _timeProvider.GetUtcNow(), cancellationToken))
            {
                throw new DerivedIndexRecoveryActiveGenerationChangedException();
            }
            sqlUpdated = true;
            await recoveryStore.AppendAuditAsync(new("recovery_rebuild_succeeded", activeId, null, _attempts + 1,
                _timeProvider.GetUtcNow() - started, null, 0), cancellationToken);

            var fresh = await recoveryStore.ReadActiveAsync(cancellationToken);
            if (fresh.ActiveGenerationId != activeId || fresh.Generation is null ||
                !string.Equals(fresh.Generation.IndexPath, replacement.IndexPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new DerivedIndexRecoveryActiveGenerationChangedException();
            }
            if (!fileSystem.AreAllReferencedGenerationPathsSafe(fresh.ReferencedIndexPaths))
            {
                throw new InvalidOperationException("The derived-index path configuration is invalid.");
            }
            var cleaned = 0;
            var cleanupSucceeded = true;
            try
            {
                fileSystem.TryQuarantine(oldPath, fresh.ReferencedIndexPaths);
                cleaned = fileSystem.Cleanup("staging", _options.StagingRetention, _timeProvider.GetUtcNow(), fresh.ReferencedIndexPaths) +
                    fileSystem.Cleanup("quarantine", _options.QuarantineRetention, _timeProvider.GetUtcNow(), fresh.ReferencedIndexPaths);
            }
            catch (Exception) when (sqlUpdated)
            {
                cleanupSucceeded = false;
            }
            await recoveryStore.AppendAuditAsync(new(cleanupSucceeded ? "recovery_cleanup_completed" : "recovery_cleanup_retained",
                activeId, null, _attempts + 1, _timeProvider.GetUtcNow() - started, null, cleaned), cancellationToken);
            await CompleteAsync(recoveryStore, activeId, started, cleaned, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (!sqlUpdated && exception is RecoveryCandidatePlacementException placement) replacementPath = placement.Path;
            if (!sqlUpdated && replacementPath is not null && recoveryStore is not null && fileSystem is not null)
            {
                try { fileSystem.TryQuarantine(replacementPath, (await recoveryStore.ReadActiveAsync(cancellationToken)).ReferencedIndexPaths); }
                catch (Exception) { }
            }
            await RecordFaultAsync(recoveryStore, exception, activeId, detectionRecorded, cancellationToken);
        }
    }

    private async ValueTask ProbeSegmentedAsync(IServiceProvider services, ISegmentedIndexStore store,
        DerivedIndexRecoverySnapshot before, CancellationToken cancellationToken)
    {
        var projection = await store.ReadProjectionAsync(cancellationToken);
        if (!projection.MaintenanceActive && projection.Generation is { CorpusStamp: { } stamp } && stamp != projection.Stamp &&
            stamp.CorpusEpoch == projection.Stamp.CorpusEpoch && stamp.CorpusVersion < projection.Stamp.CorpusVersion)
        {
            // A no-draft segmented refresh changes only the derived projection. It must
            // catch up under a deployment hold so native readiness can precede release.
            var publisher = services.GetRequiredService<IIndexGenerationPublisher>();
            var candidate = await publisher.BuildAndPlaceAsync(Guid.Empty, cancellationToken);
            var activated = false;
            try
            {
                activated = await store.TryActivateRefreshAsync(candidate, cancellationToken);
            }
            finally
            {
                if (!activated) await PublicationCandidateCleanup.TryAbandonAsync(publisher, candidate, _logger);
            }
            if (activated) projection = await store.ReadProjectionAsync(cancellationToken);
        }
        if (projection.ValidatedEmptyCatalogue && !projection.MaintenanceActive)
        {
            await CompleteProbeAsync(before, null, cancellationToken, isValidatedEmptyCatalogue: true);
            return;
        }
        if (projection.MaintenanceActive || projection.Generation is not { } generation || generation.CorpusStamp != projection.Stamp)
        {
            var updating = new DerivedIndexRecoverySnapshot(DerivedIndexRecoveryState.IndexUpdating, projection.Generation?.Id,
                before.LastCompletedAtUtc, null, null, 0, IsProjectionUnavailable: true);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _snapshot, updating, before), before))
                await PublishAsync(cancellationToken);
            return;
        }
        var owner = services.GetRequiredService<FluxKnowledge.Application.Gpu.IGpuInteractiveOwnerProbe>();
        var lease = await services.GetRequiredService<ICorpusGenerationLeaseStore>().TryAcquireAsync(Guid.NewGuid(), owner.Current,
            generation.ModelFingerprint, generation.Dimensions, cancellationToken);
        if (lease is null) return; // A concurrent mutation/maintenance will be re-probed, never repaired from a stale capture.
        await using var native = await services.GetRequiredService<ICorpusAnnLeaseFactory>().OpenAsync(lease, cancellationToken);
        if (before.State != DerivedIndexRecoveryState.Healthy)
        {
            // Lazy opening alone proves only the manifest. Startup/recovery must exercise every native segment
            // before clearing an issue; ordinary healthy probes retain the cheap stamped check.
            var query = new float[generation.Dimensions]; query[0] = 1;
            _ = await native.SearchAsync(query, 1, cancellationToken);
        }
        if (await native.IsCurrentAsync(cancellationToken)) await CompleteProbeAsync(before, generation.Id, cancellationToken);
    }

    private async ValueTask<bool> TryCompleteHealthyProbeAsync(IServiceProvider services,
        IDerivedIndexRecoveryStore recoveryStore, DerivedIndexRecoverySnapshot expectedSnapshot,
        CancellationToken cancellationToken)
    {
        await using var lease = await recoveryStore.TryAcquireSharedLeaseAsync(TimeSpan.Zero, cancellationToken);
        if (lease is null) return true;
        var sql = await recoveryStore.ReadActiveProjectionAsync(cancellationToken);
        if (sql.IsProjectionUnavailable || sql.IsPublicationLag)
        {
            if (sql.IsValidatedEmptyCatalogue) throw new SqlMembershipValidationException();
            var updating = new DerivedIndexRecoverySnapshot(DerivedIndexRecoveryState.IndexUpdating,
                sql.ActiveGenerationId, expectedSnapshot.LastCompletedAtUtc, null, null, 0, IsProjectionUnavailable: true);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _snapshot, updating, expectedSnapshot), expectedSnapshot))
                await PublishAsync(cancellationToken);
            return false;
        }
        if (sql.IsValidatedEmptyCatalogue)
        {
            ValidateValidatedEmptyCatalogue(sql);
            await CompleteProbeAsync(expectedSnapshot, null, cancellationToken, isValidatedEmptyCatalogue: true);
            return true;
        }

        var fileSystem = _fileSystem ?? services.GetRequiredService<DerivedIndexFileSystem>();
        var detected = ValidateProjection(sql, fileSystem, services.GetRequiredService<UsearchGenerationValidator>());
        if (detected is { } category)
        {
            Notify(new(category, sql.ActiveGenerationId));
            return false;
        }
        await CompleteProbeAsync(expectedSnapshot, sql.ActiveGenerationId, cancellationToken);
        return true;
    }

    private DerivedIndexRecoveryFailureCategory? ValidateProjection(DerivedIndexRecoverySqlSnapshot sql,
        DerivedIndexFileSystem fileSystem, UsearchGenerationValidator validator)
    {
        ValidateSql(sql);
        if (!fileSystem.AreAllReferencedGenerationPathsSafe(sql.ReferencedIndexPaths) ||
            !fileSystem.TryCanonicalIntendedGenerationPath(sql.Generation!.IndexPath, out var activePath))
            throw new InvalidOperationException("The derived-index path configuration is invalid.");
        EnsureActivePathMetadataIsAccessible(activePath);
        if (!Directory.Exists(activePath)) return DerivedIndexRecoveryFailureCategory.MissingDerivedIndex;
        if (!fileSystem.IsValidDirectory(activePath))
            throw new InvalidOperationException("The derived-index path configuration is invalid.");
        try
        {
            validator.Validate(activePath, sql.Generation with { IndexPath = activePath }, sql.Membership);
            return null;
        }
        catch (Exception exception) when (exception is IndexGenerationValidationException or
            FileNotFoundException or DirectoryNotFoundException or IOException)
        {
            return exception is FileNotFoundException or DirectoryNotFoundException
                ? DerivedIndexRecoveryFailureCategory.MissingDerivedIndex
                : DerivedIndexRecoveryFailureCategory.InvalidDerivedIndex;
        }
    }

    private async ValueTask MarkRecoveringAsync(Guid? activeId, DerivedIndexRecoveryFailureCategory category, CancellationToken cancellationToken)
    {
        Volatile.Write(ref _snapshot, new(DerivedIndexRecoveryState.Recovering, activeId, null, null, category, 0));
        await PublishAsync(cancellationToken);
    }

    private async ValueTask RecordConfigurationFailureAsync(InvalidOperationException failure, CancellationToken cancellationToken)
    {
        AsyncServiceScope scope;
        try
        {
            scope = _scopeFactory.CreateAsyncScope();
        }
        catch (Exception)
        {
            await RecordFaultAsync(null, failure, null, false, cancellationToken);
            return;
        }

        await using (scope)
        {
            IDerivedIndexRecoveryStore? recoveryStore = null;
            try { recoveryStore = scope.ServiceProvider.GetService<IDerivedIndexRecoveryStore>(); }
            catch (Exception) { }
            await RecordFaultAsync(recoveryStore, failure, null, false, cancellationToken);
        }
    }

    private async ValueTask RecordFaultAsync(IDerivedIndexRecoveryStore? recoveryStore, Exception exception, Guid? activeGenerationId,
        bool detectionRecorded, CancellationToken cancellationToken)
    {
        activeGenerationId ??= Snapshot.ActiveGenerationId;
        var classifiedException = exception is RecoveryCandidatePlacementException { InnerException: not null } placement
            ? placement.InnerException!
            : exception;
        var category = classifiedException switch
        {
            UnauthorizedAccessException or DerivedIndexRecoverySqlPermissionException => DerivedIndexRecoveryFailureCategory.PermissionsDenied,
            DerivedIndexRecoverySqlSchemaException => DerivedIndexRecoveryFailureCategory.SqlSchemaInvalid,
            DerivedIndexRecoverySqlConfigurationException => DerivedIndexRecoveryFailureCategory.ConfigurationInvalid,
            SqlMembershipValidationException => DerivedIndexRecoveryFailureCategory.SqlMembershipInvalid,
            FileNotFoundException or DirectoryNotFoundException => DerivedIndexRecoveryFailureCategory.MissingDerivedIndex,
            IndexGenerationValidationException => DerivedIndexRecoveryFailureCategory.InvalidDerivedIndex,
            InvalidOperationException => DerivedIndexRecoveryFailureCategory.ConfigurationInvalid,
            _ when IsSqlCatalogueConfigurationFailure(classifiedException) => DerivedIndexRecoveryFailureCategory.ConfigurationInvalid,
            _ => DerivedIndexRecoveryFailureCategory.TransientIo
        };
        var decision = DerivedIndexRecoveryPolicy.Decide(category, ++_attempts);
        _logger?.LogError(exception,
            "Derived index recovery failed in process {ProcessId}, attempt {Attempt}, active generation {ActiveGenerationId}. Failure category {FailureCategory}.",
            Environment.ProcessId, _attempts, activeGenerationId, category);
        var now = _timeProvider.GetUtcNow();
        DateTimeOffset? nextRetry = decision.Delay is { } delay ? now + delay : null;
        if (recoveryStore is not null)
        {
            try
            {
                if (!detectionRecorded)
                {
                    await EnsureDetectionAsync(recoveryStore, activeGenerationId, category, cancellationToken);
                }
                await recoveryStore.AppendAuditAsync(new(decision.ShouldRetry ? "recovery_retry_scheduled" : "recovery_operator_required",
                    activeGenerationId, decision.FailureCategory, _attempts, TimeSpan.Zero, nextRetry, 0), cancellationToken);
            }
            catch (Exception) { }
        }
        Volatile.Write(ref _snapshot, new(decision.NextState, activeGenerationId, null, nextRetry,
            decision.FailureCategory, 0));
        await PublishAsync(cancellationToken);
    }

    private void EnsureActivePathMetadataIsAccessible(string path)
    {
        try
        {
            _ = _getActivePathAttributes(path);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static bool IsSqlCatalogueConfigurationFailure(Exception exception) =>
        string.Equals(exception.GetType().FullName, "Microsoft.Data.SqlClient.SqlException", StringComparison.Ordinal) &&
        exception.GetType().GetProperty("Number")?.GetValue(exception) is int number && number == 4060;

    private void ValidateSql(DerivedIndexRecoverySqlSnapshot sql)
    {
        if (sql.IsValidatedEmptyCatalogue || sql.ActiveGenerationId is null || sql.Generation is null || sql.Generation.Id != sql.ActiveGenerationId ||
            sql.Membership.IsDefaultOrEmpty || sql.Generation.VectorCount != sql.Membership.Length ||
            sql.Membership.Any(vector => vector.Dimensions != sql.Generation.Dimensions || vector.Values.Length != vector.Dimensions * sizeof(float) ||
                !string.Equals(vector.ModelFingerprint, sql.Generation.ModelFingerprint, StringComparison.Ordinal)) ||
            !string.Equals(sql.Generation.MetadataChecksum, UsearchGenerationValidator.ComputeChecksum(sql.Generation.ModelFingerprint, sql.Generation.Dimensions, sql.Membership), StringComparison.Ordinal))
        {
            throw new SqlMembershipValidationException();
        }
    }

    private static void ValidateValidatedEmptyCatalogue(DerivedIndexRecoverySqlSnapshot sql)
    {
        if (sql.ActiveGenerationId is not null || sql.Generation is not null ||
            !sql.Membership.IsDefaultOrEmpty || sql.ReferencedGenerationIds.Count != 0 ||
            sql.ReferencedIndexPaths.Count != 0)
        {
            throw new SqlMembershipValidationException();
        }
    }

    private async ValueTask CompleteAsync(IDerivedIndexRecoveryStore recoveryStore, Guid? activeId, DateTimeOffset started, int cleaned,
        CancellationToken cancellationToken, bool isValidatedEmptyCatalogue = false)
    {
        await recoveryStore.AppendAuditAsync(new("recovery_healthy", activeId, null, 0,
            _timeProvider.GetUtcNow() - started, null, cleaned), cancellationToken);
        Volatile.Write(ref _episodeDetectionRecorded, 0);
        _attempts = 0;
        Volatile.Write(ref _snapshot, new(DerivedIndexRecoveryState.Healthy, activeId, _timeProvider.GetUtcNow(), null, null, cleaned,
            isValidatedEmptyCatalogue));
        await PublishAsync(cancellationToken);
    }

    private async ValueTask CompleteProbeAsync(DerivedIndexRecoverySnapshot expectedSnapshot, Guid? activeId,
        CancellationToken cancellationToken, bool isValidatedEmptyCatalogue = false)
    {
        var completed = new DerivedIndexRecoverySnapshot(DerivedIndexRecoveryState.Healthy, activeId,
            _timeProvider.GetUtcNow(), null, null, 0, isValidatedEmptyCatalogue);
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _snapshot, completed, expectedSnapshot), expectedSnapshot))
        {
            return;
        }
        Volatile.Write(ref _episodeDetectionRecorded, 0);
        _attempts = 0;
        await PublishAsync(cancellationToken);
    }

    private static bool IsRecoveryEpisode(DerivedIndexRecoverySnapshot snapshot) =>
        snapshot.State is DerivedIndexRecoveryState.Recovering or DerivedIndexRecoveryState.RetryScheduled;

    private async ValueTask EnsureDetectionAsync(IDerivedIndexRecoveryStore recoveryStore, Guid? activeId,
        DerivedIndexRecoveryFailureCategory? category, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _episodeDetectionRecorded) != 0) return;
        await recoveryStore.AppendAuditAsync(new("recovery_detected", activeId, category, 0, TimeSpan.Zero, null, 0), cancellationToken);
        Volatile.Write(ref _episodeDetectionRecorded, 1);
    }

    private ValueTask PublishAsync(CancellationToken cancellationToken) => _statusPublisher?.PublishAsync(
        new StatusChanged(null, "index-recovery", _timeProvider.GetUtcNow()), cancellationToken) ?? ValueTask.CompletedTask;

    private void PublishSynchronously()
    {
        try { PublishAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult(); }
        catch (Exception) { }
    }
}

internal sealed class SqlMembershipValidationException : Exception;

internal sealed class DerivedIndexRecoveryActiveGenerationChangedException : Exception;
