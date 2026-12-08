using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using FluxKnowledge.Application.Contracts;
using FluxKnowledge.Application.Documents;
using FluxKnowledge.Application.Operations;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Infrastructure.SqlServer.Workers;
using FluxKnowledge.Integrations.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Data.SqlClient;

namespace FluxKnowledge.OutlookHost;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args) => RunAsync(
        args,
        new DefaultOutlookHostApplicationFactory(),
        CancellationToken.None).GetAwaiter().GetResult();

    internal static async Task<int> RunAsync(
        string[] args,
        IOutlookHostApplicationFactory factory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(factory);
        if (!TryParseOptions(args, out var options))
        {
            return 2;
        }

        await using var application = factory.Create(options);
        try
        {
            var result = await application.RunOnceAsync(cancellationToken).ConfigureAwait(false);
            return result.Reason is OutlookHostExitReason.Disabled or
                OutlookHostExitReason.NoDurableWork or
                OutlookHostExitReason.Completed ? 0 : 1;
        }
        catch (DatabaseStartupUnavailableException failure)
        {
            Console.Error.WriteLine($"Desktop host deferred before durable work: database-startup-unavailable, SQL {failure.SqlErrorNumber}, process {Environment.ProcessId}.");
            return 1;
        }
    }

    private static bool TryParseOptions(string[] args, out OutlookHostOptions options)
    {
        options = new OutlookHostOptions();
        if (args.Length == 0)
        {
            return true;
        }

        if (args[0] != "--run-once")
        {
            return false;
        }

        if (args.Length == 1)
        {
            options = new OutlookHostOptions { Enabled = true };
            return true;
        }

        if (args[1] != "--verbose-com-errors")
        {
            return false;
        }

        if (args.Length == 2)
        {
            options = new OutlookHostOptions { Enabled = true, VerboseComErrors = true };
            return true;
        }

        if (args.Length != 4 || args[2] != "--verbose-com-errors-output" ||
            !OutlookComDiagnosticWriter.IsValidExplicitPrivateLocalPath(args[3]))
        {
            return false;
        }

        options = new OutlookHostOptions
        {
            Enabled = true,
            VerboseComErrors = true,
            VerboseComErrorsOutputPath = args[3]
        };
        return true;
    }
}

internal interface IOutlookHostApplicationFactory
{
    IOutlookHostApplication Create(OutlookHostOptions options);
}

internal interface IOutlookHostApplication : IAsyncDisposable
{
    ValueTask<OutlookHostRunResult> RunOnceAsync(CancellationToken cancellationToken);
}

internal sealed class DefaultOutlookHostApplicationFactory : IOutlookHostApplicationFactory
{
    public IOutlookHostApplication Create(OutlookHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Enabled)
        {
            return new DisabledOutlookHostApplication();
        }

        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__FluxKnowledge");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return new UnavailableOutlookHostApplication();
        }

        var dbOptions = new DbContextOptionsBuilder<FluxKnowledgeDbContext>()
            .UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure())
            .Options;
        IDbContextFactory<FluxKnowledgeDbContext> contextFactory = new OutlookDbContextFactory(dbOptions);
        var liveRoot = LiveRootLayout.Production;
        var spoolRootPolicy = new PersistedOutlookSpoolRootPolicy(
            liveRoot,
            new LiveRootStorageSafety(liveRoot, FileSystemLiveRootPathInspector.Instance));
        var spoolRootPreflight = new SqlOutlookSpoolRootPreflight(contextFactory, spoolRootPolicy);
        var deploymentHold = new FileDeploymentValidationHold(liveRoot);
        IOutlookCaptureStore store = new SqlOutlookCaptureStore(contextFactory, deploymentValidationHold: deploymentHold);
        var controlPlane = new SqlOutlookHostControlPlane(store, contextFactory);
        var dispatcher = new OutlookStaDispatcher();
        var environment = new WindowsOutlookHostEnvironment();
        var singleton = new StaOutlookSessionSingletonFactory(new WindowsSessionSingletonFactory(), dispatcher);
        var adapterFactory = new GatedClassicOutlookAdapterFactory(new ClassicOutlookComActivator(), dispatcher);
        var diagnostics = OutlookComDiagnosticWriter.Create(
            options.VerboseComErrors,
            options.VerboseComErrorsOutputPath);
        var ingestion = new OutlookExportIngestionBridge(
            new SqlOutlookReadyExportIngestionService(new SqlOutlookExportIngestionService(
                contextFactory,
                outlookSpoolPolicy: spoolRootPolicy)),
            spoolRootPolicy, controlPlane.EnsureCaptureScopeAsync);
        var catchUp = new OutlookHostLoop(
            options,
            environment,
            singleton,
            controlPlane,
            adapterFactory,
            ingestion,
            diagnostics: diagnostics);
        var browse = new OutlookFolderBrowser(
            options,
            environment,
            singleton,
            controlPlane,
            adapterFactory,
            diagnostics: diagnostics);
        var outlook = new ComposedOutlookHostApplication(catchUp, browse, dispatcher, spoolRootPreflight);
        var visio = new PendingVisioDocumentRunner(contextFactory, liveRoot.RetainedRoot, deploymentHold: deploymentHold);
        return new DesktopHostApplication(visio, outlook, outcomeStore: contextFactory);
    }

    private sealed class OutlookDbContextFactory(DbContextOptions<FluxKnowledgeDbContext> options)
        : IDbContextFactory<FluxKnowledgeDbContext>
    {
        public FluxKnowledgeDbContext CreateDbContext() => new(options);

        public Task<FluxKnowledgeDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(CreateDbContext());
        }
    }
}

internal interface IPendingVisioDocumentRunner
{
    ValueTask<string> RunOneAsync(CancellationToken cancellationToken);
}

internal sealed class DesktopHostApplication(
    IPendingVisioDocumentRunner visio,
    IOutlookHostApplication outlook,
    IDbContextFactory<FluxKnowledgeDbContext>? outcomeStore = null,
    TextWriter? outcomeOutput = null) : IOutlookHostApplication
{
    public async ValueTask<OutlookHostRunResult> RunOnceAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var invocationId = Guid.NewGuid();
        string visioOutcome;
        try
        {
            visioOutcome = await visio.RunOneAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (RetainedProcessorException failure) when (!cancellationToken.IsCancellationRequested &&
            failure.OutcomeCode is "visio-preparation-pending" or "visio-registration-unavailable" or
                "visio-job-not-claimed" or "visio-cleanup-unproven" or
                "visio-existing-session-refused" or "visio-extractor-already-running" or "visio-execution-gate-busy")
        {
            visioOutcome = failure.OutcomeCode;
        }
        cancellationToken.ThrowIfCancellationRequested();
        await RecordOutcomeAsync(invocationId, "visio", visioOutcome, cancellationToken).ConfigureAwait(false);
        var outlookResult = await outlook.RunOnceAsync(cancellationToken).ConfigureAwait(false);
        await RecordOutcomeAsync(invocationId, "outlook", outlookResult.Reason.ToString(), cancellationToken).ConfigureAwait(false);
        return outlookResult;
    }

    private async ValueTask RecordOutcomeAsync(Guid invocationId, string workload, string outcomeCode, CancellationToken cancellationToken)
    {
        if (outcomeStore is not null)
        {
            await using var context = await outcomeStore.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            OperatorEventAppender.Add(context, new OperatorEventDraft($"desktop_companion.{workload}", "desktop_companion",
                "information", "desktop-companion", DateTimeOffset.UtcNow, CorrelationId: $"desktop:{invocationId:N}",
                Details: new { reasonCode = outcomeCode }));
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        await (outcomeOutput ?? Console.Out).WriteLineAsync(
            System.Text.Json.JsonSerializer.Serialize(new { invocationId, workload, outcomeCode })).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => outlook.DisposeAsync();
}

internal sealed class PendingVisioDocumentRunner(
    IDbContextFactory<FluxKnowledgeDbContext> contextFactory,
    string retainedRoot,
    Func<IVisioDocumentExtractor>? createExtractor = null,
    Func<IVisioDocumentExtractor, IVisioDocumentExtractor>? acquireVisioLease = null,
    IDeploymentValidationHold? deploymentHold = null) : IPendingVisioDocumentRunner
{
    public async ValueTask<string> RunOneAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (deploymentHold?.IsHeld == true) return "deployment-validation-held";
        VisioScheduledWork? selected;
        try
        {
            selected = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(contextFactory, [], cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (!cancellationToken.IsCancellationRequested &&
            StartupAvailabilityFailure(failure) is { } sql)
        {
            // Candidate discovery is read-only and precedes the COM lease and durable execution.
            // Do not classify or retry any failure after that boundary.
            throw new DatabaseStartupUnavailableException(sql.Number, failure);
        }
        if (selected is null)
            return "visio-no-work";

        var extractor = createExtractor?.Invoke() ?? new VisioDocumentExtractor();
        if (extractor.GetUnavailableReason() is { } unavailable)
            return unavailable;

        var executionLease = acquireVisioLease?.Invoke(extractor) ??
            VisioExecutionLease.Acquire((VisioDocumentExtractor)extractor);
        using var leaseLifetime = executionLease as IDisposable;
        using var reader = new SqlRetainedSourceReader(contextFactory, retainedRoot);
        var attempted = new HashSet<Guid>();
        var outcome = "visio-no-work";
        while (selected is not null)
        {
            attempted.Add(selected.ActivityId);
            var attempt = await VisioDocumentPipelineRunner.ExecuteScheduledAsync(
                selected, contextFactory, reader, executionLease, Console.Out, cancellationToken, retainedRoot,
                deploymentHold: deploymentHold).ConfigureAwait(false);
            outcome = attempt.Outcome;
            if (!attempt.Continue || attempted.Count >= VisioDocumentPipelineRunner.ScheduledAttemptBudget) break;
            selected = await VisioDocumentPipelineRunner.ReadNextScheduledWorkAsync(contextFactory, attempted, cancellationToken).ConfigureAwait(false);
        }
        return outcome;
    }

    private static SqlException? StartupAvailabilityFailure(Exception failure)
    {
        var sql = failure switch
        {
            SqlException direct => direct,
            RetryLimitExceededException { InnerException: SqlException exhausted } => exhausted,
            _ => null
        };
        return sql is not null && SqlDatabaseStartupReadiness.IsAvailabilityFailure(sql) ? sql : null;
    }
}

internal sealed class ComposedOutlookHostApplication(
    OutlookHostLoop catchUp,
    OutlookFolderBrowser browse,
    OutlookStaDispatcher dispatcher,
    SqlOutlookSpoolRootPreflight spoolRootPreflight) : IOutlookHostApplication
{
    public async ValueTask<OutlookHostRunResult> RunOnceAsync(CancellationToken cancellationToken)
    {
        await spoolRootPreflight.ValidateAsync(cancellationToken).ConfigureAwait(false);
        var catchUpResult = await catchUp.RunOnceAsync(cancellationToken).ConfigureAwait(false);
        return catchUpResult.Reason == OutlookHostExitReason.NoDurableWork
            ? await browse.RunOnceAsync(cancellationToken).ConfigureAwait(false)
            : catchUpResult;
    }

    public ValueTask DisposeAsync() => dispatcher.DisposeAsync();
}

internal sealed class DisabledOutlookHostApplication : IOutlookHostApplication
{
    public ValueTask<OutlookHostRunResult> RunOnceAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(new OutlookHostRunResult(OutlookHostExitReason.Disabled));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class UnavailableOutlookHostApplication : IOutlookHostApplication
{
    public ValueTask<OutlookHostRunResult> RunOnceAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(new OutlookHostRunResult(OutlookHostExitReason.DurableClaimDisabled));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class WindowsOutlookHostEnvironment : IOutlookHostEnvironment
{
    private readonly OutlookHostIdentity _identity = CreateIdentity();

    public bool IsWindows => OperatingSystem.IsWindows();

    public bool IsInteractiveSession =>
        IsWindows && Environment.UserInteractive && _identity.SessionId > 0;

    public OutlookHostIdentity Identity => _identity;

    private static OutlookHostIdentity CreateIdentity()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new OutlookHostIdentity("not-windows", 0, $"host-{Environment.ProcessId}");
        }

        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value;
        if (string.IsNullOrWhiteSpace(sid))
        {
            throw new InvalidOperationException("A signed-in Windows user identity is required.");
        }

        return new OutlookHostIdentity(
            sid,
            Process.GetCurrentProcess().SessionId,
            $"host-{Environment.ProcessId}");
    }
}

internal sealed class WindowsSessionSingletonFactory : IOutlookSessionSingletonFactory
{
    public ValueTask<IAsyncDisposable?> TryAcquireAsync(
        OutlookHostIdentity identity,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var suffix = Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{identity.WindowsUserSid}|{identity.SessionId}")));
        var mutex = new Mutex(initiallyOwned: false, $"Local\\FluxKnowledge.OutlookHost.{suffix}");
        var acquired = false;
        try
        {
            acquired = mutex.WaitOne(TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            acquired = true;
        }

        if (!acquired)
        {
            mutex.Dispose();
            return ValueTask.FromResult<IAsyncDisposable?>(null);
        }

        return ValueTask.FromResult<IAsyncDisposable?>(new MutexLease(mutex));
    }

    private sealed class MutexLease(Mutex mutex) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class StaOutlookSessionSingletonFactory(
    IOutlookSessionSingletonFactory inner,
    OutlookStaDispatcher dispatcher) : IOutlookSessionSingletonFactory
{
    public async ValueTask<IAsyncDisposable?> TryAcquireAsync(
        OutlookHostIdentity identity,
        CancellationToken cancellationToken)
    {
        var lease = await dispatcher.InvokeAsync(
            () => inner.TryAcquireAsync(identity, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        return lease is null ? null : new DispatcherLease(lease, dispatcher);
    }

    private sealed class DispatcherLease(
        IAsyncDisposable innerLease,
        OutlookStaDispatcher dispatcher) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => dispatcher.InvokeAsync(innerLease.DisposeAsync);
    }
}
