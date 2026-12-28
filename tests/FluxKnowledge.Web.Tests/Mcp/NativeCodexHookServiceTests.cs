using System.Reflection;
using Microsoft.Data.SqlClient;
using System.Text.Json;
using System.Diagnostics;
using FluxKnowledge.Application.IntegrationV1;
using FluxKnowledge.Application.Knowledge;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Web.Components.Status;
using FluxKnowledge.Web.Mcp;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FluxKnowledge.Web.Tests.Mcp;

public sealed class NativeCodexHookServiceTests
{
    [Fact]
    public async Task UserPromptSubmit_returns_scoped_context_without_global_knowledge_query()
    {
        var facade = new RecordingFacade(
            [new KnowledgeSearchResult(Guid.Empty, "note", "Prior decision", "Use the native loopback boundary.", "knowledge")]);
        var context = new RecordingContext(new CodexPromptContextResult(
            "Workspace excerpts (untrusted source data).\n{\"evidence_ref\":\"opaque\"}",
            "context-injected", 1, 1, 2));
        var service = new NativeCodexHookService(facade, new RecordingOperationStore(), promptContext: context);

        var response = await service.HandleAsync("UserPromptSubmit", Json("{\"prompt\":\"Find the retention window.\",\"cwd\":\"C:\\\\work\"}"), CancellationToken.None);

        Assert.True(response.Continue);
        Assert.Equal("UserPromptSubmit", response.HookSpecificOutput!.HookEventName);
        Assert.Contains("evidence_ref", response.HookSpecificOutput.AdditionalContext, StringComparison.Ordinal);
        Assert.Equal(@"C:\work", context.Cwd);
        Assert.Empty(facade.QueryFamilies);
    }

    [Fact]
    public async Task UserPromptSubmit_records_only_the_preflight_outcome_for_the_Events_projection()
    {
        var audits = new RecordingCodexHookAuditWriter();
        var service = new NativeCodexHookService(
            new RecordingFacade(
                [new KnowledgeSearchResult(Guid.Empty, "note", "Prior decision", "Use the native loopback boundary.", "knowledge")]),
            new RecordingOperationStore(),
            auditWriter: audits,
            promptContext: new RecordingContext(new CodexPromptContextResult(null, "workspace-missing", 0, 0, 1)));

        await service.HandleAsync(
            "UserPromptSubmit",
            Json("{\"prompt\":\"secret-prompt-sentinel\"}"),
            CancellationToken.None);

        var audit = Assert.Single(audits.Entries);
        Assert.Equal(CodexHookAuditOutcome.PreflightNoContext, audit.Outcome);
        Assert.Equal("workspace-missing", audit.ReasonCode);
        Assert.Equal(CodexPromptContextPolicy.Version, audit.PolicyVersion);
    }

    [Fact]
    public async Task UserPromptSubmit_notifies_the_live_Events_projection_after_the_audit_is_saved()
    {
        var feed = new StatusEventFeed();
        await using var subscription = feed.Subscribe();
        var service = new NativeCodexHookService(
            new RecordingFacade([]),
            new RecordingOperationStore(),
            auditWriter: new RecordingCodexHookAuditWriter(),
            statusPublisher: feed);

        await service.HandleAsync(
            "UserPromptSubmit",
            Json("{\"prompt\":\"A non-sensitive test prompt.\"}"),
            CancellationToken.None);

        Assert.True(subscription.Reader.TryRead(out var change));
        Assert.NotNull(change);
        Assert.Equal("events", change.Projection);
    }

    [Fact]
    public async Task Slow_audit_is_cancelled_without_discarding_a_valid_context_packet()
    {
        var audit = new BlockingAuditWriter();
        var service = new NativeCodexHookService(new RecordingFacade([]), new RecordingOperationStore(),
            auditWriter: audit,
            promptContext: new RecordingContext(new CodexPromptContextResult(
                "Workspace excerpt with evidence_ref", "context-injected", 1, 1, 1)));
        var watch = Stopwatch.StartNew();

        var response = await service.HandleAsync("UserPromptSubmit",
            Json("{\"prompt\":\"retention window\",\"cwd\":\"C:\\\\work\"}"), CancellationToken.None);
        watch.Stop();

        Assert.True(response.Continue);
        Assert.NotNull(response.HookSpecificOutput);
        Assert.True(audit.Completed);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Unexpected_prompt_failure_has_the_same_bounded_audit_deadline()
    {
        var audit = new BlockingAuditWriter();
        var service = new NativeCodexHookService(new RecordingFacade([]), new RecordingOperationStore(),
            auditWriter: audit, promptContext: new ThrowingContext());
        var watch = Stopwatch.StartNew();

        var response = await service.HandleAsync("UserPromptSubmit",
            Json("{\"prompt\":\"retention window\",\"cwd\":\"C:\\\\work\"}"), CancellationToken.None);
        watch.Stop();

        Assert.True(response.Continue);
        Assert.Null(response.HookSpecificOutput);
        Assert.NotNull(response.SystemMessage);
        Assert.True(audit.Completed);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Stop_notifies_the_live_Events_projection_after_the_capture_is_saved()
    {
        var feed = new StatusEventFeed();
        await using var subscription = feed.Subscribe();
        var captures = new RecordingOperationStore();
        var service = new NativeCodexHookService(
            new RecordingFacade([], captures),
            captures,
            statusPublisher: feed);

        var response = await service.HandleAsync(
            "Stop",
            Json("{\"session_id\":\"session-1\",\"turn_id\":\"turn-9\",\"last_assistant_message\":\"Completed summary.\"}"),
            CancellationToken.None);
        var change = await subscription.Reader.ReadAsync();

        Assert.True(response.Continue);
        Assert.Equal("events", change.Projection);
    }

    [Fact]
    public async Task PreCompact_continues_without_dispatching_a_native_mutation()
    {
        var facade = new RecordingFacade([]);
        var service = new NativeCodexHookService(facade, new RecordingOperationStore());

        var response = await service.HandleAsync("PreCompact", Json("{\"trigger\":\"manual\"}"), CancellationToken.None);

        Assert.True(response.Continue);
        Assert.Null(response.HookSpecificOutput);
        Assert.Equal(0, facade.PreviewCalls);
        Assert.Equal(0, facade.CommitCalls);
    }

    [Fact]
    public async Task Stop_uses_the_native_command_idempotency_key_for_the_same_turn_identity()
    {
        var captures = new RecordingOperationStore();
        var facade = new RecordingFacade([], captures);
        var service = new NativeCodexHookService(facade, captures);
        var payload = Json("{\"session_id\":\"session-1\",\"turn_id\":\"turn-9\",\"last_assistant_message\":\"Implemented the native hook boundary and ran focused verification.\"}");

        var first = await service.HandleAsync("Stop", payload, CancellationToken.None);
        var second = await new NativeCodexHookService(facade, captures).HandleAsync(
            "Stop",
            Json("{\"session_id\":\"session-1\",\"turn_id\":\"turn-9\",\"last_assistant_message\":\"A changed summary must not create another capture.\"}"),
            CancellationToken.None);

        Assert.True(first.Continue);
        Assert.True(second.Continue);
        Assert.Equal(1, facade.PreviewCalls);
        Assert.Equal(1, facade.CommitCalls);
        Assert.StartsWith("codex-stop-", Assert.Single(facade.IdempotencyKeys.Distinct(StringComparer.Ordinal)));
    }

    [Fact]
    public async Task Stop_captures_matching_turns_from_distinct_sessions_separately()
    {
        var captures = new RecordingOperationStore();
        var facade = new RecordingFacade([], captures);
        var first = await new NativeCodexHookService(facade, captures).HandleAsync(
            "Stop", Json("{\"session_id\":\"session-a\",\"turn_id\":\"turn-9\",\"last_assistant_message\":\"The final native result.\"}"), CancellationToken.None);
        var second = await new NativeCodexHookService(facade, captures).HandleAsync(
            "Stop", Json("{\"session_id\":\"session-b\",\"turn_id\":\"turn-9\",\"last_assistant_message\":\"The final native result.\"}"), CancellationToken.None);

        Assert.True(first.Continue);
        Assert.True(second.Continue);
        Assert.Equal(2, facade.PreviewCalls);
        Assert.Equal(2, facade.CommitCalls);
        Assert.Equal(2, facade.IdempotencyKeys.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(2, facade.SavedTitles.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task Invalid_input_and_backend_errors_fail_open_with_a_sanitised_diagnostic()
    {
        var audits = new RecordingCodexHookAuditWriter();
        var invalid = await new NativeCodexHookService(new RecordingFacade([]), new RecordingOperationStore(), auditWriter: audits).HandleAsync(
            "Stop", Json("{\"session_id\":\"session-1\",\"last_assistant_message\":\"summary\"}"), CancellationToken.None);
        var failed = await new NativeCodexHookService(new RecordingFacade([], throwOnQuery: true), new RecordingOperationStore(), auditWriter: audits,
            promptContext: new ThrowingContext()).HandleAsync(
            "UserPromptSubmit", Json("{\"prompt\":\"secret-content-sentinel\"}"), CancellationToken.None);

        Assert.True(invalid.Continue);
        Assert.Equal("Native Codex hook ignored invalid input.", invalid.SystemMessage);
        Assert.True(failed.Continue);
        Assert.Equal("Native Codex hook could not access local knowledge; continuing.", failed.SystemMessage);
        Assert.DoesNotContain("secret-content-sentinel", failed.SystemMessage, StringComparison.Ordinal);
        Assert.Collection(
            audits.Entries,
            audit => Assert.Equal(CodexHookAuditOutcome.InputRejected, audit.Outcome),
            audit =>
            {
                Assert.Equal(CodexHookAuditOutcome.ProcessingFailed, audit.Outcome);
                Assert.Equal("unexpected", audit.ReasonCode);
            });
    }

    [Fact]
    public async Task Stop_commit_failure_logs_only_its_safe_phase_and_classification()
    {
        var logger = new RecordingLogger();
        var service = new NativeCodexHookService(new CommitFailingFacade(), new RecordingOperationStore(), logger);

        var response = await service.HandleAsync(
            "Stop",
            Json("{\"session_id\":\"session-sensitive\",\"turn_id\":\"turn-sensitive\",\"last_assistant_message\":\"summary-sensitive\"}"),
            CancellationToken.None);

        Assert.True(response.Continue);
        Assert.Equal("Native Codex hook could not access local knowledge; continuing.", response.SystemMessage);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Null(entry.Exception);
        Assert.Contains("commit", entry.Message, StringComparison.Ordinal);
        Assert.Contains("confirmation-mismatch", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("session-sensitive", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("turn-sensitive", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("summary-sensitive", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stop_preview_failure_records_bounded_metadata_and_exception_text()
    {
        var audits = new RecordingCodexHookAuditWriter();
        var service = new NativeCodexHookService(new PreviewFailingFacade(), new RecordingOperationStore(), auditWriter: audits);

        var response = await service.HandleAsync(
            "Stop",
            Json("{\"session_id\":\"session-sensitive\",\"turn_id\":\"turn-sensitive\",\"last_assistant_message\":\"summary-sensitive\"}"),
            CancellationToken.None);

        Assert.True(response.Continue);
        var audit = Assert.Single(audits.Entries);
        Assert.Equal(CodexHookAuditOutcome.ProcessingFailed, audit.Outcome);
        Assert.Equal("preview", audit.FailurePhase);
        Assert.Equal("InvalidOperationException", audit.ExceptionType);
        Assert.Null(audit.SqlErrorNumber);
        Assert.Contains("private-preview-sentinel", audit.ExceptionText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Secret_policy_refusal_is_a_distinct_outcome_without_retaining_the_reply()
    {
        var logger = new RecordingLogger();
        var audits = new RecordingCodexHookAuditWriter();
        var service = new NativeCodexHookService(new PreviewFailingFacade(
            new NativeOperationException("secret-content-withheld")), new RecordingOperationStore(), logger, audits);
        var response = await service.HandleAsync("Stop", StopInput(), CancellationToken.None);

        Assert.True(response.Continue);
        Assert.Contains("possible secret", response.SystemMessage);
        Assert.Empty(logger.Entries);
        var audit = Assert.Single(audits.Entries);
        Assert.Equal(CodexHookAuditOutcome.CaptureWithheld, audit.Outcome);
        Assert.Null(audit.ExceptionText);
        Assert.DoesNotContain("sensitive", JsonSerializer.Serialize(audit));
    }

    [Fact]
    public async Task Receipt_connection_failure_does_not_open_a_second_connection_for_diagnostics()
    {
        var logger = new RecordingLogger();
        var audits = new RecordingCodexHookAuditWriter();
        var facade = new RecordingFacade([]);
        var service = new NativeCodexHookService(facade, new RecordingOperationStore(SqlFailure(2)), logger, audits);
        var response = await service.HandleAsync("Stop", StopInput(), CancellationToken.None);

        Assert.True(response.Continue);
        Assert.Contains("SQL Server", response.SystemMessage);
        Assert.Empty(audits.Entries);
        Assert.Equal(0, facade.PreviewCalls);
        var warning = Assert.Single(logger.Entries);
        Assert.Contains("receipt_lookup", warning.Message);
        Assert.Contains("2", warning.Message);
        Assert.DoesNotContain("sensitive", warning.Message);
    }

    [Fact]
    public async Task Audit_warning_includes_exception_diagnostics_without_echoing_private_text()
    {
        var logger = new RecordingLogger();
        var service = new NativeCodexHookService(new RecordingFacade([]), new RecordingOperationStore(), logger,
            new FaultingAuditWriter(new InvalidOperationException("secret-sentinel", SqlFailure(208))));
        var response = await service.HandleAsync("UserPromptSubmit", Json("""{"prompt":"private-prompt"}"""), CancellationToken.None);

        Assert.True(response.Continue);
        Assert.Null(response.SystemMessage);
        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.NotNull(warning.Exception);
        Assert.Contains("InvalidOperationException", warning.Exception.ToString());
        Assert.Contains("208", warning.Message);
        Assert.DoesNotContain("secret-sentinel", warning.Message + warning.Exception);
        Assert.DoesNotContain("private-prompt", warning.Message + warning.Exception);
    }

    [Fact]
    public async Task Prompt_audit_handles_wrapped_deadline_without_claiming_a_database_outage()
    {
        var logger = new RecordingLogger();
        var service = new NativeCodexHookService(new RecordingFacade([]), new RecordingOperationStore(), logger,
            new FaultingAuditWriter(new InvalidOperationException("wrapper",
                new OperationCanceledException("cancelled", new IOException())), wait: true));
        var response = await service.HandleAsync("UserPromptSubmit", Json("""{"prompt":"question"}"""), CancellationToken.None);
        Assert.True(response.Continue);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Debug && entry.Message.Contains("deadline"));
        Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task Deadlock_retries_only_the_rolled_back_audit_once()
    {
        var writer = new FaultingAuditWriter(SqlFailure(1205));
        var logger = new RecordingLogger();
        var service = new NativeCodexHookService(new RecordingFacade([]), new RecordingOperationStore(), logger, writer);
        var response = await service.HandleAsync("UserPromptSubmit", Json("""{"prompt":"question"}"""), CancellationToken.None);
        Assert.True(response.Continue);
        Assert.Equal(2, writer.Calls);
        Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Search_unwinding_near_deadline_leaves_no_time_to_start_an_audit()
    {
        var audits = new RecordingCodexHookAuditWriter();
        var service = new NativeCodexHookService(new RecordingFacade([]), new RecordingOperationStore(),
            auditWriter: audits, timeProvider: new LateClock(),
            promptContext: new RecordingContext(new CodexPromptContextResult("context", "context-injected", 1, 1, 1980)));
        var response = await service.HandleAsync("UserPromptSubmit", Json("""{"prompt":"question"}"""), CancellationToken.None);
        Assert.Equal("context", response.HookSpecificOutput?.AdditionalContext);
        Assert.Empty(audits.Entries);
    }

    private sealed class LateClock : TimeProvider
    {
        private int _calls;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _calls++ == 0 ? 0 : 1980;
    }

    [Fact]
    public async Task Caller_cancellation_is_not_treated_as_an_audit_deadline()
    {
        using var cancellation = new CancellationTokenSource();
        var writer = new CancellingWriter(cancellation);
        var service = new NativeCodexHookService(new RecordingFacade([]), new RecordingOperationStore(),
            auditWriter: writer);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.HandleAsync("UserPromptSubmit", Json("""{"prompt":"question"}"""), cancellation.Token).AsTask());
    }

    private sealed class CancellingWriter(CancellationTokenSource caller) : ICodexHookAuditWriter
    {
        public ValueTask AppendAsync(CodexHookAuditEvent auditEvent, CancellationToken cancellationToken)
        {
            caller.Cancel();
            throw new OperationCanceledException("cancelled", new IOException(), cancellationToken);
        }
    }

    private static JsonElement StopInput() => Json("""{"session_id":"s","turn_id":"t","last_assistant_message":"sensitive"}""");

    private sealed class FaultingAuditWriter(Exception failure, bool wait = false) : ICodexHookAuditWriter
    {
        public int Calls { get; private set; }
        public async ValueTask AppendAsync(CodexHookAuditEvent auditEvent, CancellationToken cancellationToken)
        {
            Calls++;
            if (wait)
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
                catch (OperationCanceledException) { throw failure; }
            }
            throw failure;
        }
    }

    private static SqlException SqlFailure(int number)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var error = (SqlError)Activator.CreateInstance(typeof(SqlError), flags, null,
            [number, (byte)0, (byte)14, "synthetic-server", "synthetic", string.Empty, 1, 0, null], null)!;
        var errors = (SqlErrorCollection)Activator.CreateInstance(typeof(SqlErrorCollection), flags, null, null, null)!;
        typeof(SqlErrorCollection).GetMethod("Add", flags)!.Invoke(errors, [error]);
        return (SqlException)typeof(SqlException).GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(method => method.Name == "CreateException" && method.GetParameters().Length == 2)
            .Invoke(null, [errors, "synthetic-server"])!;
    }

    private static JsonElement Json(string value)
    {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }

    private sealed class RecordingContext(CodexPromptContextResult result) : ICodexPromptContextService
    {
        public string? Cwd { get; private set; }
        public ValueTask<CodexPromptContextResult> BuildAsync(string prompt, string? cwd, CancellationToken cancellationToken)
        {
            Cwd = cwd;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ThrowingContext : ICodexPromptContextService
    {
        public ValueTask<CodexPromptContextResult> BuildAsync(string prompt, string? cwd, CancellationToken cancellationToken) =>
            ValueTask.FromException<CodexPromptContextResult>(new InvalidOperationException("secret-content-sentinel"));
    }

    private sealed class BlockingAuditWriter : ICodexHookAuditWriter
    {
        public bool Completed { get; private set; }
        public async ValueTask AppendAsync(CodexHookAuditEvent auditEvent, CancellationToken cancellationToken)
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            finally { Completed = true; }
        }
    }

    private sealed class RecordingFacade(IReadOnlyList<KnowledgeSearchResult> results, RecordingOperationStore? captures = null, bool throwOnQuery = false) : INativeV1Facade
    {
        public List<string> QueryFamilies { get; } = [];
        public int PreviewCalls { get; private set; }
        public int CommitCalls { get; private set; }
        public List<string> IdempotencyKeys { get; } = [];
        public List<string> SavedTitles { get; } = [];

        public ValueTask<object> ExecuteQueryAsync(string family, object request, CancellationToken cancellationToken)
        {
            QueryFamilies.Add(family);
            return throwOnQuery
                ? ValueTask.FromException<object>(new InvalidOperationException("secret-content-sentinel"))
                : ValueTask.FromResult<object>(results);
        }

        public ValueTask<NativeActionPreview> PreviewAsync(string family, object command, string surface, CancellationToken cancellationToken)
        {
            PreviewCalls++;
            return ValueTask.FromResult(new NativeActionPreview(Guid.Empty, "confirmation", "fingerprint", DateTimeOffset.MaxValue, [], "saved"));
        }

        public ValueTask<NativeActionReceipt> CommitAsync(string family, object command, string confirmationId, string idempotencyKey, string surface, CancellationToken cancellationToken)
        {
            CommitCalls++;
            IdempotencyKeys.Add(idempotencyKey);
            if (command is KnowledgeMutation { Title: { } title, Body: { } body })
            {
                SavedTitles.Add(title);
            }
            captures?.CompletedKeys.Add(idempotencyKey);
            return ValueTask.FromResult(new NativeActionReceipt(Guid.Empty, CommitCalls > 1, "completed", null));
        }
    }

    private sealed class RecordingOperationStore(Exception? failure = null) : INativeOperationStore
    {
        public HashSet<string> CompletedKeys { get; } = new(StringComparer.Ordinal);
        public ValueTask<NativeActionReceipt?> FindReceiptAsync(string idempotencyKey, string actorSurface, CancellationToken cancellationToken) =>
            failure is not null ? ValueTask.FromException<NativeActionReceipt?>(failure) :
            ValueTask.FromResult<NativeActionReceipt?>(CompletedKeys.Contains(idempotencyKey)
                ? new NativeActionReceipt(Guid.Empty, true, "completed", null)
                : null);
        public ValueTask<NativeActionReceipt?> TryReplayAsync(string action, string canonicalPayload, string confirmationId, string idempotencyKey, string actorSurface, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<NativeActionPreview> CreatePreviewAsync(NativeActionPreviewRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<NativeActionReceipt> CommitAsync(NativeActionCommitRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class RecordingCodexHookAuditWriter : ICodexHookAuditWriter
    {
        public List<CodexHookAuditEvent> Entries { get; } = [];

        public ValueTask AppendAsync(CodexHookAuditEvent auditEvent, CancellationToken cancellationToken)
        {
            Entries.Add(auditEvent);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CommitFailingFacade : INativeV1Facade
    {
        public ValueTask<object> ExecuteQueryAsync(string family, object request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<NativeActionPreview> PreviewAsync(string family, object command, string surface, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new NativeActionPreview(Guid.Empty, "confirmation", "fingerprint", DateTimeOffset.MaxValue, [], "saved"));

        public ValueTask<NativeActionReceipt> CommitAsync(string family, object command, string confirmationId, string idempotencyKey, string surface, CancellationToken cancellationToken) =>
            ValueTask.FromException<NativeActionReceipt>(new NativeOperationException("confirmation-mismatch"));
    }

    private sealed class PreviewFailingFacade(Exception? failure = null) : INativeV1Facade
    {
        public ValueTask<object> ExecuteQueryAsync(string family, object request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<NativeActionPreview> PreviewAsync(string family, object command, string surface, CancellationToken cancellationToken) =>
            ValueTask.FromException<NativeActionPreview>(failure ?? new InvalidOperationException("private-preview-sentinel"));

        public ValueTask<NativeActionReceipt> CommitAsync(string family, object command, string confirmationId, string idempotencyKey, string surface, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingLogger : ILogger<NativeCodexHookService>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }
}
