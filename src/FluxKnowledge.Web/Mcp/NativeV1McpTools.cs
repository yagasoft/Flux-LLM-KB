using System.ComponentModel;
using System.Text.Json;
using FluxKnowledge.Application.IntegrationV1;
using FluxKnowledge.Application.Mcp;
using FluxKnowledge.Web.NativeV1;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace FluxKnowledge.Web.Mcp;

/// <summary>The native v1 MCP surface. It is intentionally a direct facade binding, not a compatibility layer.</summary>
public sealed class NativeV1McpTools
{
    private readonly INativeV1Facade _facade;
    private readonly NativeV1RequestMapper _mapper;
    private readonly ReadonlyMcpRetryExecutor _retryExecutor;

    public NativeV1McpTools(INativeV1Facade facade, NativeV1RequestMapper mapper, ReadonlyMcpRetryExecutor retryExecutor)
    {
        _facade = facade ?? throw new ArgumentNullException(nameof(facade));
        _mapper = mapper ?? throw new ArgumentNullException(nameof(mapper));
        _retryExecutor = retryExecutor ?? throw new ArgumentNullException(nameof(retryExecutor));
    }

    [McpServerTool(Name = "knowledge.search")]
    [Description("Search retained native knowledge. Supply cwd to search only saved Codex replies in that registered workspace. Detail: compact, standard or full.")]
    public Task<CallToolResult> KnowledgeSearch(string query, int limit, CancellationToken cancellationToken = default, string? cwd = null, string detail = "compact") =>
        QueryAsync("knowledge.search", new { query, limit, cwd, detail }, cancellationToken);

    [McpServerTool(Name = "knowledge.graph")]
    [Description("Traverse bounded native knowledge relationships. Detail: compact, standard or full.")]
    public Task<CallToolResult> KnowledgeGraph(string node, int max_depth, int max_results, CancellationToken cancellationToken = default, string detail = "compact") =>
        QueryAsync("knowledge.graph", new { node, max_depth, max_results, detail }, cancellationToken);

    [McpServerTool(Name = "code.query")]
    [Description("Read bounded native retained-code projections. Detail: compact, standard or full.")]
    public Task<CallToolResult> CodeQuery(string view, string? query, string? branch_id, int limit, string? cursor, CancellationToken cancellationToken = default, string detail = "compact") =>
        QueryAsync("code.query", new { view, query, branch_id, limit, cursor, detail }, cancellationToken);

    [McpServerTool(Name = "corpus.query")]
    [Description("Read bounded native corpus projections. Detail: compact, standard or full.")]
    public Task<CallToolResult> CorpusQuery(string view, string? root_id, string? branch_id, string? job_id, int limit, string? cursor, CancellationToken cancellationToken = default, string detail = "compact") =>
        QueryAsync("corpus.query", new { view, root_id, branch_id, job_id, limit, cursor, detail }, cancellationToken);

    [McpServerTool(Name = "corpus.search")]
    [Description("Search published retained text using indexed keywords and semantic meaning. Set match_mode to literal for exact, case-sensitive body substrings with no semantic search. All modes return current citations. Compact refs expire after 30 min or earlier on eviction/restart. Use detail full for durable refs, standard for ranking. Optional passage_characters 16-1024 and max_response_bytes 512-262144.")]
    public Task<CallToolResult> CorpusSearch(string query, int limit = 10, string scope = "all", string? root_id = null, string? cwd = null, CancellationToken cancellationToken = default, string match_mode = "keyword", string detail = "compact", int? passage_characters = null, int? max_response_bytes = null) =>
        QueryAsync("corpus.search", new { query, limit, scope, root_id, cwd, match_mode, detail, passage_characters, max_response_bytes }, cancellationToken);

    [McpServerTool(Name = "corpus.read")]
    [Description("Read bounded retained context for a current corpus evidence reference. Detail: compact, standard or full.")]
    public Task<CallToolResult> CorpusRead(string evidence_ref, int context_characters = 1024, CancellationToken cancellationToken = default, string detail = "compact") =>
        QueryAsync("corpus.read", new { evidence_ref, context_characters, detail }, cancellationToken);

    [McpServerTool(Name = "operations.status")]
    [Description("Read a closed native operations status view. Detail: compact, standard or full.")]
    public Task<CallToolResult> OperationsStatus(string view, string? root_id, string? job_id, int limit, CancellationToken cancellationToken = default, string detail = "compact") =>
        QueryAsync("operations.status", new { view, root_id, job_id, limit, detail }, cancellationToken);

    [McpServerTool(Name = "operations.audit")]
    [Description("Read bounded immutable native audit evidence. Detail: compact, standard or full.")]
    public Task<CallToolResult> OperationsAudit(string view, string? root_id, string? job_id, int limit, string? cursor, CancellationToken cancellationToken = default, string detail = "compact") =>
        QueryAsync("operations.audit", new { view, root_id, job_id, limit, cursor, detail }, cancellationToken);

    [McpServerTool(Name = "knowledge.write")]
    [Description("Preview or commit a closed native knowledge mutation.")]
    public Task<CallToolResult> KnowledgeWrite(
        string mode, string action, string? item_id, string? title, string? body, string? subject, string? predicate,
        string? object_text, string? transition, string? related_claim_id, string? reason, decimal? confidence,
        string? confirmation_id = null, string? idempotency_key = null, CancellationToken cancellationToken = default) =>
        ActionAsync("knowledge.write", mode, new { action, item_id, title, body, subject, predicate, object_text, transition, related_claim_id, reason, confidence, confirmation_id }, idempotency_key, cancellationToken);

    [McpServerTool(Name = "code.write")]
    [Description("Preview or commit privacy-safe native code retrieval feedback.")]
    public Task<CallToolResult> CodeWrite(string mode, JsonElement payload, string? confirmation_id = null, string? idempotency_key = null, CancellationToken cancellationToken = default) =>
        ActionAsync("code.write", mode, new { payload, confirmation_id }, idempotency_key, cancellationToken);

    [McpServerTool(Name = "corpus.write")]
    [Description("Preview or commit a closed native corpus command.")]
    public Task<CallToolResult> CorpusWrite(string mode, string action, JsonElement payload, string? confirmation_id = null, string? idempotency_key = null, CancellationToken cancellationToken = default) =>
        ActionAsync("corpus.write", mode, new { action, payload, confirmation_id }, idempotency_key, cancellationToken);

    private async Task<CallToolResult> QueryAsync(string toolName, object arguments, CancellationToken cancellationToken)
    {
        try
        {
            var input = JsonSerializer.SerializeToElement(arguments);
            var request = _mapper.MapQuery(toolName, input);
            var execution = await _retryExecutor.ExecuteAsync(
                toolName,
                token => _facade.ExecuteQueryAsync(Family(toolName), request, token).AsTask(),
                cancellationToken).ConfigureAwait(false);
            return McpResultFactory.NativeJson(execution.Succeeded
                ? McpResultFactory.NativeSuccess(_mapper.Project(toolName, input, execution.Value!))
                : McpResultFactory.NativeFailure(execution.Failure!),
                IsBoundedCorpusQuery(toolName) ? 256 * 1024 : NativeV1ContractLimits.MaximumResponseBytes);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return McpResultFactory.NativeJson(McpResultFactory.NativeFailure(exception));
        }
    }

    private async Task<CallToolResult> ActionAsync(string toolName, string mode, object arguments, string? idempotencyKey, CancellationToken cancellationToken)
    {
        try
        {
            var payload = JsonSerializer.SerializeToElement(arguments);
            if (toolName == "corpus.write" && payload.GetProperty("payload") is { ValueKind: JsonValueKind.String } encoded)
            {
                var json = encoded.GetString()!;
                using var reservation = new NativeRequestInput.Reservation();
                reservation.AddInputBytes(System.Text.Encoding.UTF8.GetByteCount(json));
                using var decoded = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
                if (decoded.RootElement.ValueKind != JsonValueKind.Object) throw new NativeOperationException("invalid-request");
                NativeRequestInput.Validate(decoded.RootElement);
                payload = JsonSerializer.SerializeToElement(new
                {
                    action = payload.GetProperty("action"), payload = decoded.RootElement,
                    confirmation_id = payload.GetProperty("confirmation_id")
                });
            }
            var command = _mapper.MapAction(toolName, payload);
            var family = _mapper.ActionFamily(toolName, command);
            if (string.Equals(mode, "preview", StringComparison.OrdinalIgnoreCase))
            {
                return McpResultFactory.NativeJson(McpResultFactory.NativeSuccess(
                    await _facade.PreviewAsync(family, command, "mcp", cancellationToken).ConfigureAwait(false)));
            }

            if (!string.Equals(mode, "commit", StringComparison.OrdinalIgnoreCase)) throw new NativeOperationException("invalid-mode");
            var confirmationId = _mapper.ConfirmationId(payload);
            if (string.IsNullOrWhiteSpace(confirmationId)) throw new NativeOperationException("confirmation-required");
            if (string.IsNullOrWhiteSpace(idempotencyKey)) throw new NativeOperationException("idempotency-key-required");
            return McpResultFactory.NativeJson(McpResultFactory.NativeSuccess(
                await _facade.CommitAsync(family, command, confirmationId, idempotencyKey, "mcp", cancellationToken).ConfigureAwait(false)));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return McpResultFactory.NativeJson(McpResultFactory.NativeFailure(exception));
        }
    }

    private static string Family(string toolName) => toolName switch
    {
        "knowledge.search" or "knowledge.write" => "knowledge",
        "knowledge.graph" => "graph",
        "code.query" or "code.write" => "code",
        "corpus.query" or "corpus.search" or "corpus.read" or "corpus.write" => "corpus",
        "operations.status" => "operations.status",
        "operations.audit" => "operations.audit",
        _ => throw new NativeOperationException("tool-not-allowed")
    };

    private static bool IsBoundedCorpusQuery(string toolName) => toolName is "corpus.search" or "corpus.read";
}
