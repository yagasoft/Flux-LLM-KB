using FluxKnowledge.Application.Documents;
using FluxKnowledge.Application.Operations;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Infrastructure.SqlServer.Workers;
using FluxKnowledge.Integrations.Documents;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using System.Globalization;

namespace FluxKnowledge.Cli.Commands;

/// <summary>One exact document, one interactive Visio invocation. No hosted workers, source scans or model providers.</summary>
public static class VisioDocumentCommand
{
    public static async Task<int> ExecuteFromEnvironmentAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken = default)
    {
        if (!TryReadRequest(args, out var request))
        {
            await error.WriteLineAsync("Usage: FluxKnowledge.Cli documents run-visio --source-revision <guid> --expected-input-sha256 <lowercase-sha256> --expected-processor-fingerprint phase-6-vsdx-retained-visio-v2 [--failed-job <guid> --expected-job-lease-generation <generation> --expected-root-configuration-revision <revision>]").ConfigureAwait(false);
            return 2;
        }
        try
        {
            var deploymentHold = new FileDeploymentValidationHold(LiveRootLayout.Production);
            if (deploymentHold.IsHeld)
            {
                await error.WriteLineAsync("deployment-validation-held").ConfigureAwait(false);
                return 1;
            }
            var extractor = new VisioDocumentExtractor();
            if (extractor.GetUnavailableReason() is { } reason)
            {
                await error.WriteLineAsync(reason).ConfigureAwait(false);
                return 1;
            }
            var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__FluxKnowledge");
            _ = LiveRootLayout.RequireExactProductionPathOverride(Environment.GetEnvironmentVariable("FLUXKNOWLEDGE_SOURCE_ARTIFACT_ROOT"),
                LiveRootLayout.Production.RetainedRoot, "FLUXKNOWLEDGE_SOURCE_ARTIFACT_ROOT");
            if (string.IsNullOrWhiteSpace(connectionString) || !Directory.Exists(LiveRootLayout.Production.RetainedRoot))
                throw new InvalidOperationException("visio-local-configuration-unavailable");
            using var executionLease = VisioExecutionLease.Acquire(extractor);
            var factory = new ContextFactory(connectionString);
            using var sourceReader = new SqlRetainedSourceReader(factory, LiveRootLayout.Production.RetainedRoot);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
            Console.CancelKeyPress += cancel;
            try
            {
                return await ExecuteAsync(request, factory, sourceReader, executionLease, output, stop.Token,
                    deploymentHold: deploymentHold).ConfigureAwait(false);
            }
            finally { Console.CancelKeyPress -= cancel; }
        }
        catch (RetainedProcessorException exception)
        {
            await error.WriteLineAsync(exception.OutcomeCode).ConfigureAwait(false);
            return 1;
        }
        catch (OperationCanceledException)
        {
            await error.WriteLineAsync("visio-cancelled").ConfigureAwait(false);
            return 1;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or SqlException)
        {
            // COM/SQL exception details and paths can contain private document content or credentials.
            await error.WriteLineAsync("visio-local-execution-unavailable").ConfigureAwait(false);
            return 1;
        }
    }

    internal static bool TryReadRequest(string[] args, out DocumentReprocessRequest request)
    {
        request = default!;
        if (args.Length is not (7 or 13) || args[0] != "run-visio" || args[1] != "--source-revision" ||
            args[3] != "--expected-input-sha256" || args[5] != "--expected-processor-fingerprint" ||
            !Guid.TryParse(args[2], out var revision) || revision == Guid.Empty || args[4].Length != 64 ||
            args[4].Any(c => c is not (>= 'a' and <= 'f' or >= '0' and <= '9')) ||
            args[6] != VisioDocumentInputProcessor.Capability.ProcessorFingerprint) return false;
        request = new DocumentReprocessRequest(new SourceRevisionId(revision), args[4], args[6]);
        if (args.Length == 13)
        {
            if (args[7] != "--failed-job" || args[9] != "--expected-job-lease-generation" ||
                args[11] != "--expected-root-configuration-revision" ||
                !Guid.TryParse(args[8], out var jobId) || jobId == Guid.Empty ||
                !long.TryParse(args[10], NumberStyles.None, CultureInfo.InvariantCulture, out var generation) || generation <= 0 ||
                !long.TryParse(args[12], NumberStyles.None, CultureInfo.InvariantCulture, out var rootRevision) || rootRevision <= 0)
            {
                request = default!;
                return false;
            }
            request = request with
            {
                FailedExtractJobId = jobId,
                ExpectedRootConfigurationRevision = rootRevision,
                ExpectedFailedJobLeaseGeneration = generation
            };
        }
        return true;
    }

    internal static async Task<int> ExecuteAsync(DocumentReprocessRequest request,
        IDbContextFactory<FluxKnowledgeDbContext> factory, IRetainedSourceReader sourceReader,
        IVisioDocumentExtractor extractor, TextWriter output, CancellationToken cancellationToken,
        string? testRetainedRoot = null, IDeploymentValidationHold? deploymentHold = null)
    {
        if (deploymentHold?.IsHeld == true) return await WriteHeldAsync(output).ConfigureAwait(false);
        // Recheck before any claim or crash recovery. An existing user instance must remain untouched.
        if (extractor.GetUnavailableReason() is { } reason) throw new RetainedProcessorException(reason);
        var retainedRoot = testRetainedRoot ?? LiveRootLayout.Production.RetainedRoot;
        if (request.FailedExtractJobId is not null || request.ExpectedFailedJobLeaseGeneration is not null ||
            request.ExpectedRootConfigurationRevision is not null)
            return await VisioDocumentPipelineRunner.ExecuteTerminalRetryAsync(request, factory, sourceReader, extractor,
                output, cancellationToken, retainedRoot, deploymentHold ?? DeploymentValidationHold.None).ConfigureAwait(false);
        await using (var prepared = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            // Discovery prepares current inputs without the legacy supersession relation.
            // Reuse the exact runner, including its fresh physical admission and lease checks.
            if (await prepared.SourceProcessorBranches.AsNoTracking().AnyAsync(branch =>
                branch.SourceRevisionId == request.SourceRevisionId.Value &&
                branch.InputSha256 == request.ExpectedInputSha256 &&
                branch.ProcessorFingerprint == request.ExpectedProcessorFingerprint &&
                branch.ProcessorVersion == DocumentProcessingInput.Visio.ParentProcessorVersion &&
                branch.State == (int)RetainedProcessorBranchState.Completed, cancellationToken).ConfigureAwait(false))
                return await VisioDocumentPipelineRunner.ExecuteAsync(request, factory, sourceReader, extractor,
                    output, cancellationToken, retainedRoot, deploymentHold).ConfigureAwait(false);
        }
        if (await VisioDocumentPipelineRunner.TryRecoverExplicitAsync(request, factory, output, cancellationToken).ConfigureAwait(false))
            return 0;

        var processor = new VisioDocumentInputProcessor();
        var capabilityService = new SourceCapabilityService(new SqlSourceActivityStore(factory, TimeProvider.System),
            new LocalSourceCapabilityHandlerRegistry([processor]));
        var admission = await SourceCommandAdmission.PrepareAsync(factory, request.SourceRevisionId,
            request.ExpectedInputSha256, retainedRoot, cancellationToken).ConfigureAwait(false);
        var artifactWriter = new SqlRetainedArtifactWriter(factory, retainedRoot);
        var preparation = await new LocalDocumentReprocessExecutor(new SqlRetainedProcessorBranchStore(factory, TimeProvider.System,
                sourceAdmission: admission, deploymentValidationHold: deploymentHold),
            sourceReader, capabilityService, new VsdxStructuralTextProcessor(artifactWriter), new PdfDocumentProcessor(artifactWriter), processor)
            .ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
        if (preparation.BranchId is null) throw new RetainedProcessorException(preparation.OutcomeCode);
        if (deploymentHold?.IsHeld == true) return await WriteHeldAsync(output).ConfigureAwait(false);
        var branchId = preparation.BranchId.Value;
        var recordId = await new SqlRetainedTextRegistrationStore(factory, TimeProvider.System, retainedRoot, sourceAdmission: admission)
            .RegisterVisioBranchAsync(request, branchId, cancellationToken).ConfigureAwait(false);
        if (recordId is null) throw new RetainedProcessorException(preparation.Completed ? "visio-registration-unavailable" : preparation.OutcomeCode);
        return await VisioDocumentPipelineRunner.ExecuteRegisteredAsync(request, branchId, recordId.Value, factory,
            sourceReader, extractor, admission, output, cancellationToken, deploymentHold).ConfigureAwait(false);
    }

    private static async Task<int> WriteHeldAsync(TextWriter output)
    {
        await output.WriteLineAsync("{\"outcomeCode\":\"deployment-validation-held\"}").ConfigureAwait(false);
        return 1;
    }

    private sealed class ContextFactory(string connectionString) : IDbContextFactory<FluxKnowledgeDbContext>
    {
        private readonly DbContextOptions<FluxKnowledgeDbContext> _options = new DbContextOptionsBuilder<FluxKnowledgeDbContext>()
            .UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure()).Options;
        public FluxKnowledgeDbContext CreateDbContext() => new(_options);
        public Task<FluxKnowledgeDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
}
