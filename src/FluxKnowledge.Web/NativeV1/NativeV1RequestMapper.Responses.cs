using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FluxKnowledge.Application.Contracts;
using FluxKnowledge.Application.IntegrationV1;
using FluxKnowledge.Web.Mcp;

namespace FluxKnowledge.Web.NativeV1;

public sealed partial class NativeV1RequestMapper
{
    private static readonly JsonSerializerOptions Sparse = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    // Keep the native envelope, mutation contracts and application objects intact.
    internal object Project(string tool, JsonElement input, object value)
    {
        var detail = Detail(input);
        if (value is CorpusSearchResponse search)
            return SearchPage(search, detail, OptionalBound(input, "max_response_bytes", 512, 256 * 1024));
        if (detail == "full") return value;

        var result = JsonSerializer.SerializeToNode(value, Sparse)!;
        if (value is CorpusPassageResponse read)
        {
            var row = result.AsObject();
            var supplied = RequiredString(input, "evidence_ref");
            row["evidenceRef"] = CorpusEvidenceHandles.IsHandle(supplied) ? supplied : _handles.Store(read.EvidenceRef);
            SimplifyCitation(row, detail, null);
        }
        else if (detail == "compact" && tool == "knowledge.search" && result is JsonArray entries)
        {
            foreach (var item in entries.OfType<JsonObject>())
            {
                item.Remove("sourceRevision");
                RemoveDuplicateTitle(item);
            }
        }
        else if (detail == "compact" && tool == "code.query" && result is JsonObject page && page["items"] is JsonArray symbols)
        {
            foreach (var symbol in symbols.OfType<JsonObject>()) symbol.Remove("ordinal");
        }
        OmitEmptyOptions(result);
        return result;
    }

    private object SearchPage(CorpusSearchResponse search, string detail, int? budget)
    {
        if (detail == "full" && budget is null) return search;
        var full = detail == "full";
        var page = JsonSerializer.SerializeToNode(search, full ? JsonSerializerOptions.Web : Sparse)!.AsObject();
        var rows = page["results"]!.AsArray();
        if (!full)
        {
            page.Remove("indexGeneration");
            var cwd = search.ResolvedScope.Kind == "workspace" ? search.ResolvedScope.CanonicalCwd : null;
            for (var index = 0; index < rows.Count; index++)
            {
                var row = rows[index]!.AsObject();
                row["evidenceRef"] = CorpusEvidenceHandles.NewKey();
                SimplifyCitation(row, detail, cwd);
                if (detail != "compact") continue;
                // Ranking tags use family:value. Plain codes carry citation and truncation warnings.
                var warnings = search.Results[index].Explanation.Where(code => !code.Contains(':')).Distinct().ToArray();
                if (warnings.Length > 0) row["warnings"] = JsonSerializer.SerializeToNode(warnings);
                row.Remove("explanation");
            }
            OmitEmptyOptions(page);
        }

        if (budget.HasValue && Size(page) > budget.Value)
        {
            var warnings = page["warnings"]?.AsArray() ?? [];
            if (page["warnings"] is null) page["warnings"] = warnings;
            warnings.Add("response-budget-reached");
            var bytes = Size(page);
            while (bytes > budget.Value && rows.Count > 1)
            {
                bytes -= JsonSerializer.SerializeToUtf8Bytes(rows[^1], JsonSerializerOptions.Web).Length + 1;
                rows.RemoveAt(rows.Count - 1);
            }
            if (bytes > budget.Value) throw new NativeOperationException("response-too-large");
        }
        if (!full)
        {
            if (!NativeV1EnvelopeProtector.CanDiscloseResult(JsonSerializer.SerializeToElement(page)))
                throw new NativeOperationException("content-withheld");
            for (var index = 0; index < rows.Count; index++)
                _handles.Register(rows[index]!["evidenceRef"]!.GetValue<string>(), search.Results[index].EvidenceRef);
        }
        return page;

        static int Size(JsonObject page) =>
            JsonSerializer.SerializeToUtf8Bytes(McpResultFactory.NativeSuccess(page), JsonSerializerOptions.Web).Length;
    }

    private static void SimplifyCitation(JsonObject row, string detail, string? cwd)
    {
        foreach (var name in new[] { "ownerSourceRevisionId", "pipelineRecordId", "pipelineRecordRevision", "chunkId", "chunkHash" })
            row.Remove(name);
        if (detail != "compact") return;
        row.Remove("rootId");
        RemoveDuplicateTitle(row);
        if (cwd is not null && row["sourceIdentity"]?.GetValue<string>() is { } path)
            row["sourceIdentity"] = CompactCitation.WorkspacePath(path, cwd);
        if (row["locations"] is JsonArray locations)
        {
            for (var i = locations.Count - 1; i >= 0; i--)
            {
                var location = locations[i]!.AsObject();
                if (location["kind"]?.GetValue<string>() == "text-span")
                    locations.RemoveAt(i);
                else if (location["pageNumber"] is not null) location.Remove("pageIndex");
            }
        }
    }

    private static void RemoveDuplicateTitle(JsonObject row)
    {
        if (row["sourceIdentity"]?.GetValue<string>() is { } source &&
            row["title"]?.GetValue<string>() == Path.GetFileName(source))
            row.Remove("title");
    }

    private static void OmitEmptyOptions(JsonNode? node)
    {
        if (node is JsonArray items)
        {
            foreach (var item in items) OmitEmptyOptions(item);
        }
        else if (node is JsonObject obj)
        {
            foreach (var (name, child) in obj.ToArray())
            {
                if (child is null || child is JsonArray { Count: 0 } && name is "warnings" or "locations" or "explanation")
                    obj.Remove(name);
                else OmitEmptyOptions(child);
            }
        }
    }
}
