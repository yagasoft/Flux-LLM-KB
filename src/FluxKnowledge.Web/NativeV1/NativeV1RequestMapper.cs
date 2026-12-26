using System.Text.Json;
using System.Text;
using FluxKnowledge.Application.IntegrationV1;
using FluxKnowledge.Application.IntegrationV1.Code;
using FluxKnowledge.Application.IntegrationV1.Corpus;
using FluxKnowledge.Application.IntegrationV1.Operations;
using FluxKnowledge.Application.Knowledge;
using FluxKnowledge.Application.Contracts;
using Microsoft.AspNetCore.Http;

namespace FluxKnowledge.Web.NativeV1;

/// <summary>Maps the deliberately small native v1 wire contract to Application-owned requests.</summary>
public sealed partial class NativeV1RequestMapper(CorpusEvidenceHandles? handles = null)
{
    private readonly CorpusEvidenceHandles _handles = handles ?? new();

    public object MapQuery(string toolName, JsonElement arguments)
    {
        var input = Input(arguments);
        _ = Detail(input);
        return toolName switch
        {
            "knowledge.search" => new NativeKnowledgeQuery(NativeV1ContractLimits.CanonicalizeKnowledgeQuery(QueryString(input, "query")), Limit(input), OptionalString(input, "cwd")),
            "knowledge.graph" => new NativeGraphQuery(NativeV1ContractLimits.CanonicalizeGraphNode(QueryString(input, "node")), RequiredInt(input, "max_depth", 1, 8), RequiredInt(input, "max_results", 1, 100)),
            "code.query" => new NativeCodeQuery(RequiredString(input, "view"), NativeV1ContractLimits.CanonicalizeOptionalCodeQuery(QueryString(input, "query", required: false)), OptionalGuid(input, "branch_id"), Limit(input), OptionalCursor(input)),
            "corpus.query" => new NativeCorpusQuery(RequiredString(input, "view"), OptionalGuid(input, "root_id"), OptionalGuid(input, "branch_id"), OptionalGuid(input, "job_id"), Limit(input), OptionalCursor(input)),
            "corpus.search" => CorpusSearch(input),
            "corpus.read" => CorpusRead(input),
            "operations.status" => new NativeOperationsStatus(RequiredString(input, "view"), OptionalGuid(input, "root_id"), OptionalGuid(input, "job_id"), Limit(input)),
            "operations.audit" => new NativeAuditQuery(RequiredString(input, "view"), OptionalGuid(input, "root_id"), OptionalGuid(input, "job_id"), Limit(input), OptionalCursor(input)),
            _ => throw new NativeOperationException("tool-not-allowed")
        };
    }

    public object MapAction(string toolName, JsonElement arguments)
    {
        var input = Input(arguments);
        return toolName switch
        {
            "knowledge.write" => new KnowledgeMutation(
                RequiredString(input, "action"), OptionalString(input, "item_id"), OptionalString(input, "title"), OptionalString(input, "body"),
                OptionalString(input, "subject"), OptionalString(input, "predicate"), OptionalString(input, "object_text"),
                OptionalString(input, "transition"), OptionalString(input, "related_claim_id"), OptionalString(input, "reason"), OptionalDecimal(input, "confidence")),
            "code.write" => new NativeCodeFeedbackMutation(RequiredPayload(input)),
            "corpus.write" => new NativeCorpusMutation(RequiredString(input, "action"), RequiredPayload(input)),
            _ => throw new NativeOperationException("tool-not-allowed")
        };
    }

    public string ActionFamily(string toolName, object command) => toolName switch
    {
        "knowledge.write" when command is KnowledgeMutation mutation => KnowledgeActionFamily(mutation),
        "code.write" when command is NativeCodeFeedbackMutation => "code",
        "corpus.write" when command is NativeCorpusMutation => "corpus",
        _ => throw new NativeOperationException("tool-not-allowed")
    };

    public string? ConfirmationId(JsonElement arguments) => OptionalString(Input(arguments), "confirmation_id");

    public JsonElement FromQuery(IQueryCollection query)
    {
        _ = int.TryParse(query["limit"].ToString(), out var limit);
        return JsonSerializer.SerializeToElement(new
        {
            view = query["view"].ToString(),
            detail = query.ContainsKey("detail") ? query["detail"].ToString() : null,
            root_id = NullIfEmpty(query["root_id"].ToString()),
            job_id = NullIfEmpty(query["job_id"].ToString()),
            limit
        });
    }

    private static JsonElement Input(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            throw new NativeOperationException("invalid-request");
        }

        NativeRequestInput.Validate(arguments);

        return arguments;
    }

    private static string RequiredString(JsonElement input, string property)
    {
        var value = OptionalString(input, property);
        if (string.IsNullOrWhiteSpace(value)) throw new NativeOperationException("invalid-request");
        return value;
    }

    private static string? OptionalString(JsonElement input, string property)
    {
        if (!input.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw new NativeOperationException("invalid-request");
        var text = value.GetString();
        if (text is { Length: > 4096 }) throw new NativeOperationException("invalid-request");
        return text;
    }

    private static string? QueryString(JsonElement input, string property, bool required = true)
    {
        if (!input.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            if (required) throw new NativeOperationException("invalid-query");
            return null;
        }
        if (value.ValueKind != JsonValueKind.String) throw new NativeOperationException("invalid-query");
        return value.GetString();
    }

    private static Guid? OptionalGuid(JsonElement input, string property)
    {
        var value = OptionalString(input, property);
        if (value is null) return null;
        if (!Guid.TryParse(value, out var parsed)) throw new NativeOperationException("invalid-request");
        return parsed;
    }

    private static int Limit(JsonElement input) => RequiredInt(input, "limit", 1, 100);

    private static CorpusSearchRequest CorpusSearch(JsonElement input)
    {
        foreach (var property in input.EnumerateObject())
        {
            if (property.Name is not ("query" or "limit" or "scope" or "root_id" or "cwd" or "match_mode" or "detail" or "passage_characters" or "max_response_bytes"))
                throw new NativeOperationException("invalid-request");
        }

        var matchMode = "keyword";
        if (input.TryGetProperty("match_mode", out var match))
        {
            if (match.ValueKind != JsonValueKind.String || match.GetString() is not ("keyword" or "literal"))
                throw new NativeOperationException("invalid-request");
            matchMode = match.GetString()!;
        }
        var query = QueryString(input, "query");
        if (matchMode == "keyword") query = NativeV1ContractLimits.CanonicalizeKnowledgeQuery(query);
        else if (string.IsNullOrWhiteSpace(query) || query.Length > NativeV1ContractLimits.MaximumKnowledgeQueryCharacters)
            throw new NativeOperationException("invalid-query");
        var limit = input.TryGetProperty("limit", out _) ? RequiredInt(input, "limit", 1, 20) : 10;
        var scope = RequiredString(input, "scope");
        var rootId = OptionalGuid(input, "root_id");
        var cwd = OptionalString(input, "cwd");
        if (scope is not ("all" or "root" or "workspace") ||
            scope == "all" && (rootId.HasValue || cwd is not null) ||
            scope == "root" && (!rootId.HasValue || cwd is not null) ||
            scope == "workspace" && (rootId.HasValue || string.IsNullOrWhiteSpace(cwd)))
            throw new NativeOperationException("invalid-request");

        var passage = OptionalBound(input, "passage_characters", 16, 1024) ?? 1024;
        _ = OptionalBound(input, "max_response_bytes", 512, 256 * 1024);
        return new CorpusSearchRequest(query!, limit, scope, rootId, cwd, matchMode, passage);
    }

    private static int? OptionalBound(JsonElement input, string name, int minimum, int maximum)
    {
        if (!input.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) || number < minimum || number > maximum)
            throw new NativeOperationException("invalid-request");
        return number;
    }

    private static string Detail(JsonElement input) => OptionalString(input, "detail") switch
    {
        null or "compact" => "compact",
        "standard" => "standard",
        "full" => "full",
        _ => throw new NativeOperationException("invalid-request")
    };

    private CorpusReadRequest CorpusRead(JsonElement input)
    {
        foreach (var property in input.EnumerateObject())
        {
            if (property.Name is not ("evidence_ref" or "context_characters" or "detail"))
                throw new NativeOperationException("invalid-request");
        }

        var evidenceRef = RequiredString(input, "evidence_ref");
        if (evidenceRef.Length > 2048) throw new NativeOperationException("evidence-invalid");
        var contextCharacters = 1024;
        if (input.TryGetProperty("context_characters", out var context))
        {
            if (context.ValueKind != JsonValueKind.Number || !context.TryGetInt32(out contextCharacters) || contextCharacters is < 0 or > 4096)
                throw new NativeOperationException("invalid-request");
        }
        return new CorpusReadRequest(_handles.Resolve(evidenceRef), contextCharacters);
    }

    private static int RequiredInt(JsonElement input, string property, int minimum, int maximum)
    {
        if (!input.TryGetProperty(property, out var value) || !value.TryGetInt32(out var parsed) || parsed is < 1 or > 100 || parsed < minimum || parsed > maximum)
        {
            throw new NativeOperationException(property == "limit" ? "invalid-limit" : "invalid-request");
        }

        return parsed;
    }

    private static decimal? OptionalDecimal(JsonElement input, string property)
    {
        if (!input.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (!value.TryGetDecimal(out var parsed)) throw new NativeOperationException("invalid-request");
        return parsed;
    }

    private static string? OptionalCursor(JsonElement input)
    {
        var cursor = OptionalString(input, "cursor");
        if (cursor is { Length: > 65536 }) throw new NativeOperationException("cursor-invalid");
        return cursor;
    }

    private static JsonElement RequiredPayload(JsonElement input)
    {
        if (!input.TryGetProperty("payload", out var payload) || payload.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
        {
            throw new NativeOperationException("invalid-request");
        }

        return payload;
    }

    private static string KnowledgeActionFamily(KnowledgeMutation mutation)
    {
        var action = mutation.Action?.Trim().ToLowerInvariant();
        return action switch
        {
            "note_create" or "forget" => "knowledge",
            "claim_upsert" or "claim_transition" => "graph",
            _ => throw new NativeOperationException("action-not-allowed")
        };
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
