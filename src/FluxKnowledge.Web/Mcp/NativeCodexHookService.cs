using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluxKnowledge.Application.Contracts;
using FluxKnowledge.Application.IntegrationV1;
using FluxKnowledge.Application.Knowledge;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Visibility;
using FluxKnowledge.Domain.Knowledge;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FluxKnowledge.Web.Mcp;

public sealed record NativeCodexHookSpecificOutput(
    [property: JsonPropertyName("hookEventName")] string HookEventName,
    [property: JsonPropertyName("additionalContext")] string AdditionalContext);

/// <summary>Codex-compatible, fail-open response for local hook invocations.</summary>
public sealed record NativeCodexHookResponse
{
    public NativeCodexHookResponse(
        bool Continue,
        NativeCodexHookSpecificOutput? HookSpecificOutput = null,
        string? SystemMessage = null)
    {
        this.Continue = Continue;
        this.HookSpecificOutput = HookSpecificOutput;
        this.SystemMessage = string.IsNullOrWhiteSpace(SystemMessage) ? null : SystemMessage;
    }

    [JsonPropertyName("continue")]
    public bool Continue { get; }

    [JsonPropertyName("hookSpecificOutput")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NativeCodexHookSpecificOutput? HookSpecificOutput { get; }

    [JsonPropertyName("systemMessage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SystemMessage { get; }
}

/// <summary>Maps the three supported Codex hooks onto the native v1 knowledge boundary.</summary>
public sealed class NativeCodexHookService(
    INativeV1Facade facade,
    INativeOperationStore operationStore,
    ILogger<NativeCodexHookService>? logger = null,
    ICodexHookAuditWriter? auditWriter = null,
    IStatusEventPublisher? statusPublisher = null,
    TimeProvider? timeProvider = null,
    ICodexPromptContextService? promptContext = null,
    IKnowledgeStore? knowledgeStore = null,
    ILocalPrivateContentDisclosure? disclosure = null)
{
    private static readonly TimeSpan PromptBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AuditBudget = TimeSpan.FromMilliseconds(250);
    private const string ActorSurface = "codex-hook";
    private readonly INativeV1Facade _facade = facade ?? throw new ArgumentNullException(nameof(facade));
    private readonly INativeOperationStore _operationStore = operationStore ?? throw new ArgumentNullException(nameof(operationStore));
    private readonly ILogger<NativeCodexHookService> _logger = logger ?? NullLogger<NativeCodexHookService>.Instance;
    private readonly ICodexHookAuditWriter? _auditWriter = auditWriter;
    private readonly IStatusEventPublisher? _statusPublisher = statusPublisher;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ICodexPromptContextService? _promptContext = promptContext;

    public async ValueTask<NativeCodexHookResponse> HandleAsync(
        string? eventName,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        try
        {
            if (payload.ValueKind != JsonValueKind.Object)
            {
                return await HandleInvalidInputAsync(cancellationToken).ConfigureAwait(false);
            }

            return eventName switch
            {
                "UserPromptSubmit" => await HandleUserPromptSubmitAsync(payload, cancellationToken).ConfigureAwait(false),
                "PreCompact" => new NativeCodexHookResponse(true),
                "Stop" => await HandleStopAsync(payload, cancellationToken).ConfigureAwait(false),
                _ => await HandleInvalidInputAsync(cancellationToken).ConfigureAwait(false)
            };
        }
        catch (NativeCodexHookInputException)
        {
            return await HandleInvalidInputAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var failure = DescribeFailure(exception);
            await RecordAuditAsync(
                CodexHookAuditEvent.ProcessingFailed(
                    failure.Classification,
                    failure.Phase,
                    failure.ExceptionType,
                    failure.SqlErrorNumber,
                    _timeProvider.GetUtcNow(),
                    failure.ExceptionText),
                cancellationToken).ConfigureAwait(false);
            return new NativeCodexHookResponse(true, SystemMessage: "Native Codex hook could not access local knowledge; continuing.");
        }
    }

    public static NativeCodexHookResponse InvalidInput() =>
        new(true, SystemMessage: "Native Codex hook ignored invalid input.");

    /// <summary>Records an invalid loopback-hook request without retaining its payload, then returns the fail-open envelope.</summary>
    public async ValueTask<NativeCodexHookResponse> HandleInvalidInputAsync(CancellationToken cancellationToken)
    {
        await RecordAuditAsync(CodexHookAuditEvent.InputRejected(_timeProvider.GetUtcNow()), cancellationToken).ConfigureAwait(false);
        return InvalidInput();
    }

    private async ValueTask<NativeCodexHookResponse> HandleUserPromptSubmitAsync(JsonElement payload, CancellationToken cancellationToken)
    {
        var prompt = RequiredText(payload, "prompt");
        var cwd = OptionalCwd(payload);
        var started = _timeProvider.GetTimestamp();
        using var overallBudget = new CancellationTokenSource(PromptBudget, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, overallBudget.Token);
        try
        {
            CodexPromptContextResult result;
            try
            {
                // The optional search has a smaller input budget than a valid Codex prompt.
                if (prompt.Length > NativeV1ContractLimits.MaximumKnowledgeQueryCharacters)
                    result = new CodexPromptContextResult(null, "prompt-too-long", 0, 0, 0);
                else if (_promptContext is null)
                    result = new CodexPromptContextResult(null, "context-disabled", 0, 0, 0);
                else
                    result = await _promptContext.BuildAsync(prompt, cwd, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && overallBudget.IsCancellationRequested)
            {
                result = new CodexPromptContextResult(null, "retrieval-timeout", 0, 0, 2000);
            }

            await RecordPromptAuditAsync(CodexHookAuditEvent.Preflight(result, _timeProvider.GetUtcNow()),
                cancellationToken, overallBudget.Token, started).ConfigureAwait(false);
            return string.IsNullOrEmpty(result.AdditionalContext)
                ? new NativeCodexHookResponse(true)
                : new NativeCodexHookResponse(true, new NativeCodexHookSpecificOutput("UserPromptSubmit", result.AdditionalContext));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var failure = DescribeFailure(exception);
            await RecordPromptAuditAsync(CodexHookAuditEvent.ProcessingFailed(
                failure.Classification, "user_prompt", failure.ExceptionType,
                failure.SqlErrorNumber, _timeProvider.GetUtcNow()),
                cancellationToken, overallBudget.Token, started).ConfigureAwait(false);
            return new NativeCodexHookResponse(true,
                SystemMessage: "Native Codex hook could not access local knowledge; continuing.");
        }
    }

    private async ValueTask RecordPromptAuditAsync(CodexHookAuditEvent auditEvent,
        CancellationToken callerToken, CancellationToken overallToken, long started)
    {
        callerToken.ThrowIfCancellationRequested();
        // A cancelled search can take most of the remaining time to unwind.
        // Avoid starting a SQL write when less than 50 ms remains.
        if (overallToken.IsCancellationRequested || PromptBudget - _timeProvider.GetElapsedTime(started) < TimeSpan.FromMilliseconds(50))
        {
            _logger.LogDebug("Native Codex prompt audit skipped near the request deadline.");
            return;
        }
        using var auditBudget = new CancellationTokenSource(AuditBudget, _timeProvider);
        using var auditLinked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, overallToken, auditBudget.Token);
        try
        {
            await RecordAuditAsync(auditEvent, auditLinked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && auditLinked.IsCancellationRequested)
        {
            _logger.LogDebug("Native Codex prompt audit reached its deadline.");
        }
    }

    private async ValueTask<NativeCodexHookResponse> HandleStopAsync(JsonElement payload, CancellationToken cancellationToken)
    {
        var phase = "input_validation";
        string? sessionId = null;
        string? turnId = null;
        string? summary = null;
        string? cwd = null;
        var oversized = false;
        var recovery = payload.TryGetProperty("expected_workspace_root_id", out var expected);
        try
        {
            sessionId = RequiredText(payload, "session_id", 256);
            turnId = RequiredText(payload, "turn_id", 256);
            if (!payload.TryGetProperty("last_assistant_message", out var message))
                throw new NativeCodexHookInputException();
            // Codex sends null when the turn has no assistant text to capture.
            if (message.ValueKind == JsonValueKind.Null) return new NativeCodexHookResponse(true);
            summary = RequiredText(message);
            oversized = summary.Length > KnowledgeItem.MaximumBodyCharacters;
            var idempotencyKey = IdempotencyKey(sessionId, turnId);
            phase = "receipt_lookup";
            if (await _operationStore.FindReceiptAsync(idempotencyKey, ActorSurface, cancellationToken).ConfigureAwait(false) is not null)
            {
                return new NativeCodexHookResponse(true);
            }
            phase = "mutation_build";
            Guid? workspaceRootId = null;
            if (payload.TryGetProperty("cwd", out var cwdValue) && cwdValue.ValueKind == JsonValueKind.String)
                cwd = cwdValue.GetString();
            if (recovery)
            {
                if (knowledgeStore is null || string.IsNullOrWhiteSpace(cwd))
                    throw new NativeCodexHookInputException();
                workspaceRootId = await knowledgeStore.ResolveCodexRecoveryWorkspaceAsync(cwd, cancellationToken).ConfigureAwait(false);
                if (expected.ValueKind == JsonValueKind.Null ? workspaceRootId is not null :
                    expected.ValueKind != JsonValueKind.String || !expected.TryGetGuid(out var id) || id != workspaceRootId)
                    throw new NativeCodexHookInputException();
            }
            else if (knowledgeStore is not null && cwd is not null)
                workspaceRootId = await knowledgeStore.ResolveCodexWorkspaceAsync(cwd, cancellationToken).ConfigureAwait(false);
            if (oversized)
            {
                summary = disclosure is null ? null : CodexReplySummary.Create(message.GetString()!, summary, disclosure);
                if (summary is null)
                {
                    await RecordAuditAsync(CodexHookAuditEvent.InputRejected(_timeProvider.GetUtcNow()), cancellationToken).ConfigureAwait(false);
                    return new NativeCodexHookResponse(true,
                        SystemMessage: "FluxKnowledge could not safely summarise this long reply. Nothing was saved.");
                }
            }
            var mutation = new KnowledgeMutation(
                "note_create",
                null,
                CaptureTitle(sessionId, turnId),
                summary,
                null, null, null, null, null, null, CodexWorkspaceRootId: workspaceRootId);
            phase = "preview";
            var preview = await _facade.PreviewAsync("knowledge", mutation, ActorSurface, cancellationToken).ConfigureAwait(false);
            phase = "commit";
            await _facade.CommitAsync(
                "knowledge",
                mutation,
                preview.ConfirmationId,
                idempotencyKey,
                ActorSurface,
                cancellationToken).ConfigureAwait(false);
            await PublishEventsAsync(cancellationToken).ConfigureAwait(false);
            return new NativeCodexHookResponse(true);
        }
        catch (NativeOperationException exception) when (phase == "preview" && exception.ReasonCode == "secret-content-withheld")
        {
            await RecordAuditAsync(new CodexHookAuditEvent(CodexHookAuditOutcome.CaptureWithheld, _timeProvider.GetUtcNow()),
                cancellationToken).ConfigureAwait(false);
            return new NativeCodexHookResponse(true,
                SystemMessage: "FluxKnowledge detected a possible secret in this reply. Nothing was saved.");
        }
        catch (SqlException exception) when (phase == "receipt_lookup" && exception.Number == 2)
        {
            // During SQL startup an audit write would wait on the same unavailable endpoint again.
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogWarning("Native Codex Stop persistence failed at {Phase} (SQL Server unavailable, error {SqlNumber}). Audit skipped.",
                phase, exception.Number);
            return new NativeCodexHookResponse(true,
                SystemMessage: "FluxKnowledge could not reach SQL Server. This reply was not saved.");
        }
        catch (NativeCodexHookInputException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Native Codex Stop persistence failed at {Phase} ({Classification}).",
                phase,
                FailureClassification(exception));
            throw new NativeCodexHookFailureException(phase, [sessionId, turnId, summary, cwd], exception, oversized || recovery);
        }
    }

    private static HookFailure DescribeFailure(Exception exception)
    {
        var phase = "user_prompt";
        var omitDetails = false;
        IReadOnlyList<string> sensitiveValues = [];
        if (exception is NativeCodexHookFailureException hookFailure)
        {
            phase = hookFailure.Phase;
            sensitiveValues = hookFailure.SensitiveValues;
            omitDetails = hookFailure.OmitDetails;
            exception = hookFailure.InnerException!;
        }

        return new HookFailure(
            phase,
            FailureClassification(exception),
            ExceptionType(exception),
            SqlErrorNumber(exception),
            phase == "user_prompt" || omitDetails ? null : ExceptionText(exception, sensitiveValues));
    }

    private static string FailureClassification(Exception exception) => exception switch
    {
        NativeOperationCommitUncertainException => "commit-uncertain",
        NativeOperationException { ReasonCode: "confirmation-mismatch" } => "confirmation-mismatch",
        NativeOperationException { ReasonCode: "operation-fenced" } => "operation-fenced",
        NativeOperationException { ReasonCode: "operation-conflict" } => "operation-conflict",
        NativeOperationException => "native-operation",
        TimeoutException => "timeout",
        _ => "unexpected"
    };

    private static string ExceptionType(Exception exception) => exception switch
    {
        SqlException => "SqlException",
        NativeOperationCommitUncertainException => "NativeOperationCommitUncertainException",
        NativeOperationException => "NativeOperationException",
        TimeoutException => "TimeoutException",
        OperationCanceledException => "OperationCanceledException",
        InvalidOperationException => "InvalidOperationException",
        ArgumentException => "ArgumentException",
        _ => "UnexpectedException"
    };

    private static int? SqlErrorNumber(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqlException sqlException) return sqlException.Number;
        }

        return null;
    }

    private static string ExceptionText(Exception exception, IReadOnlyList<string> sensitiveValues)
    {
        try
        {
            var text = exception.ToString();
            foreach (var sensitiveValue in sensitiveValues
                         .Where(value => !string.IsNullOrWhiteSpace(value))
                         .Distinct(StringComparer.Ordinal)
                         .OrderByDescending(value => value.Length))
            {
                text = text.Replace(sensitiveValue, "[hook-input-redacted]", StringComparison.Ordinal);
                var jsonEscapedValue = JsonSerializer.Serialize(sensitiveValue);
                text = text.Replace(jsonEscapedValue[1..^1], "[hook-input-redacted]", StringComparison.Ordinal);
            }

            return Truncate(text, CodexHookFailureMetadata.MaximumExceptionTextCharacters);
        }
        catch (Exception)
        {
            return Truncate(exception.GetType().FullName ?? "Exception", CodexHookFailureMetadata.MaximumExceptionTextCharacters);
        }
    }

    private async ValueTask RecordAuditAsync(CodexHookAuditEvent auditEvent, CancellationToken cancellationToken)
    {
        if (_auditWriter is null) return;
        try
        {
            try
            {
                await _auditWriter.AppendAsync(auditEvent, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (SqlErrorNumber(exception) == 1205 && !cancellationToken.IsCancellationRequested)
            {
                // SQL rolled the victim transaction back. Retry only the audit, with the same deadline.
                await _auditWriter.AppendAsync(auditEvent, cancellationToken).ConfigureAwait(false);
            }
            await PublishEventsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested && IsCancellation(exception))
        {
            throw new OperationCanceledException("Hook audit cancelled.", exception, cancellationToken);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(AuditDiagnostic(exception),
                "Native Codex hook audit persistence failed. Outcome {Outcome}, SQL error {SqlNumber}, cancellation requested {Cancelled}.",
                auditEvent.Outcome, SqlErrorNumber(exception), cancellationToken.IsCancellationRequested);
        }
    }

    private static bool IsCancellation(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is OperationCanceledException) return true;
        return false;
    }

    // Provider messages and exception Data can include SQL values. Preserve types, codes and
    // the original call sites without forwarding messages, source paths or request data.
    private static Exception AuditDiagnostic(Exception exception, int depth = 0)
    {
        var inner = depth < 5 && exception.InnerException is { } nested ? AuditDiagnostic(nested, depth + 1) : null;
        var diagnostic = new Exception($"{exception.GetType().FullName} (0x{exception.HResult:X8})", inner);
        var stack = new System.Diagnostics.StackTrace(exception, false).ToString();
        if (!string.IsNullOrWhiteSpace(stack))
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.SetRemoteStackTrace(diagnostic, stack);
        return diagnostic;
    }

    private async ValueTask PublishEventsAsync(CancellationToken cancellationToken)
    {
        if (_statusPublisher is null) return;
        try
        {
            await _statusPublisher.PublishAsync(
                new StatusChanged(null, "events", _timeProvider.GetUtcNow()),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            _logger.LogWarning("Native Codex hook event refresh notification failed.");
        }
    }

    private static string RequiredText(JsonElement payload, string propertyName, int maximumCharacters = int.MaxValue)
    {
        if (!payload.TryGetProperty(propertyName, out var property)) throw new NativeCodexHookInputException();
        var value = RequiredText(property);
        if (value.Length > maximumCharacters) throw new NativeCodexHookInputException();
        return value;
    }

    private static string RequiredText(JsonElement property)
    {
        if (property.ValueKind != JsonValueKind.String) throw new NativeCodexHookInputException();
        var value = Normalise(property.GetString());
        if (string.IsNullOrWhiteSpace(value)) throw new NativeCodexHookInputException();
        return value;
    }

    private static string? OptionalCwd(JsonElement payload)
    {
        if (!payload.TryGetProperty("cwd", out var property)) return null;
        if (property.ValueKind != JsonValueKind.String) throw new NativeCodexHookInputException();
        var cwd = property.GetString();
        if (string.IsNullOrWhiteSpace(cwd) || cwd.Length > 2048 || cwd.Any(char.IsControl))
            throw new NativeCodexHookInputException();
        return cwd;
    }

    private static string Normalise(string? value) => new string((value ?? string.Empty)
        .Where(character => !char.IsControl(character) || character is '\n' or '\r' or '\t')
        .ToArray())
        .Trim()
        .Normalize(NormalizationForm.FormC);

    private static string Truncate(string value, int maximumCharacters) =>
        value.Length <= maximumCharacters ? value : value[..maximumCharacters];

    private static string IdempotencyKey(string sessionId, string turnId) =>
        "codex-stop-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{sessionId}\u001f{turnId}")));

    private static string CaptureTitle(string sessionId, string turnId) =>
        $"Codex turn {Truncate(turnId, 220)} [{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)))[..16]}]";

    private sealed class NativeCodexHookInputException : Exception;

    private sealed class NativeCodexHookFailureException(string phase, IEnumerable<string?> sensitiveValues, Exception innerException, bool omitDetails) : Exception(null, innerException)
    {
        public bool OmitDetails { get; } = omitDetails;
        public string Phase { get; } = phase;
        public IReadOnlyList<string> SensitiveValues { get; } = sensitiveValues
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToArray();
    }

    private sealed record HookFailure(string Phase, string Classification, string ExceptionType, int? SqlErrorNumber, string? ExceptionText);

}
