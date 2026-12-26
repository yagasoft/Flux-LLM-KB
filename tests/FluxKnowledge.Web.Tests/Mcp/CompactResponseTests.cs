using System.Text.Json;
using FluxKnowledge.Application.Contracts;
using FluxKnowledge.Application.IntegrationV1;
using FluxKnowledge.Web.NativeV1;
using Xunit;

namespace FluxKnowledge.Web.Tests.Mcp;

public sealed class CompactResponseTests
{
    private readonly NativeV1RequestMapper _mapper = new();
    private static readonly Guid Root = Guid.NewGuid();
    private static readonly CorpusSearchHit Hit = new(new string('a', 944), @"C:\work\report.pdf", Root, Guid.NewGuid(),
        Guid.NewGuid(), 4, "report.pdf", 52, new string('b', 64), 30, 6, "answer",
        [new("text-span", 30, 6), new("page", 30, 6, PageNumber: 2, PageIndex: 1)], "ocr",
        ["lexical:body", "location-budget-reached"]);
    private static readonly CorpusSearchResponse Search = new([Hit], new("workspace", [Root], @"C:\work"), "hybrid",
        "ready", Guid.NewGuid(), ["publication-changed"]);

    private JsonElement Project(object args, object result, string tool = "corpus.search") =>
        JsonSerializer.SerializeToElement(_mapper.Project(tool, JsonSerializer.SerializeToElement(args), result), JsonSerializerOptions.Web);

    [Fact]
    public void Default_keeps_citations_and_warnings_without_pipeline_or_duplicates()
    {
        var response = Project(new { }, Search);
        var row = response.GetProperty("results")[0];
        Assert.Equal("report.pdf", row.GetProperty("sourceIdentity").GetString());
        Assert.Equal("answer", row.GetProperty("passage").GetString());
        Assert.Equal("ocr", row.GetProperty("extractionMethod").GetString());
        Assert.Equal("publication-changed", response.GetProperty("warnings")[0].GetString());
        Assert.Equal("location-budget-reached", row.GetProperty("warnings")[0].GetString());
        Assert.Equal(Root, response.GetProperty("resolvedScope").GetProperty("rootIds")[0].GetGuid());
        var location = Assert.Single(row.GetProperty("locations").EnumerateArray());
        Assert.Equal(2, location.GetProperty("pageNumber").GetInt32());
        foreach (var key in new[] { "indexGeneration", "pipelineRecord", "ownerSource", "chunk", "title", "explanation", ":null" })
            Assert.DoesNotContain(key, response.GetRawText(), StringComparison.Ordinal);
        var handle = row.GetProperty("evidenceRef").GetString()!;
        Assert.InRange(handle.Length, 22, 32);
        var read = Assert.IsType<CorpusReadRequest>(_mapper.MapQuery("corpus.read", JsonSerializer.SerializeToElement(new { evidence_ref = handle })));
        Assert.Equal(Hit.EvidenceRef, read.EvidenceRef);
    }

    [Fact]
    public void Standard_retains_rank_and_absolute_source_and_full_is_wire_compatible()
    {
        var row = Project(new { detail = "standard" }, Search).GetProperty("results")[0];
        Assert.Equal(Hit.SourceIdentity, row.GetProperty("sourceIdentity").GetString());
        Assert.Equal(Root, row.GetProperty("rootId").GetGuid());
        Assert.Equal("lexical:body", row.GetProperty("explanation")[0].GetString());
        Assert.False(row.TryGetProperty("chunkHash", out _));
        Assert.Equal(JsonSerializer.Serialize(Search, JsonSerializerOptions.Web), Project(new { detail = "full" }, Search).GetRawText());
        var sibling = Hit with { SourceIdentity = @"C:\work2\report.pdf" };
        Assert.Equal(sibling.SourceIdentity, Project(new { }, Search with { Results = [sibling] })
            .GetProperty("results")[0].GetProperty("sourceIdentity").GetString());
    }

    [Fact]
    public void Response_budget_counts_utf8_and_keeps_only_a_complete_prefix()
    {
        var response = Project(new { max_response_bytes = 850 }, Search with { Results = [Hit, Hit with { Passage = new string('س', 800) }] });
        Assert.Single(response.GetProperty("results").EnumerateArray());
        Assert.Contains("response-budget-reached", response.GetRawText(), StringComparison.Ordinal);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(FluxKnowledge.Web.Mcp.McpResultFactory.NativeSuccess(response), JsonSerializerOptions.Web).Length <= 850);
        Assert.Equal("response-too-large", Assert.Throws<NativeOperationException>(() =>
            Project(new { detail = "full", max_response_bytes = 512 }, Search)).ReasonCode);
    }

    [Fact]
    public void Other_reads_preserve_empty_page_and_cursor()
    {
        var page = Project(new { }, new { items = Array.Empty<string>(), nextCursor = "opaque", reason = (string?)null }, "code.query");
        Assert.Empty(page.GetProperty("items").EnumerateArray());
        Assert.Equal("opaque", page.GetProperty("nextCursor").GetString());
        Assert.False(page.TryGetProperty("reason", out _));
    }

    [Theory]
    [InlineData("detail", "other")]
    [InlineData("passage_characters", 15)]
    [InlineData("passage_characters", 1025)]
    [InlineData("max_response_bytes", 511)]
    [InlineData("max_response_bytes", 262145)]
    public void Rejects_invalid_options(string name, object value)
    {
        var args = new Dictionary<string, object> { ["scope"] = "all", ["query"] = "answer", [name] = value };
        Assert.Equal("invalid-request", Assert.Throws<NativeOperationException>(() =>
            _mapper.MapQuery("corpus.search", JsonSerializer.SerializeToElement(args))).ReasonCode);
    }

    [Fact]
    public void Handles_are_process_local_bounded_expiring_and_concurrent()
    {
        var clock = new Clock();
        var handles = new CorpusEvidenceHandles(clock);
        var first = handles.Store("original");
        Assert.Equal("evidence-invalid", Assert.Throws<NativeOperationException>(() => handles.Resolve("e1.bad")).ReasonCode);
        Assert.Equal("evidence-stale", Assert.Throws<NativeOperationException>(() => new CorpusEvidenceHandles().Resolve(first)).ReasonCode);
        Parallel.For(0, 8192, i =>
        {
            var value = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(value, handles.Resolve(handles.Store(value)));
        });
        Assert.Equal("evidence-stale", Assert.Throws<NativeOperationException>(() => handles.Resolve(first)).ReasonCode);
        var last = handles.Store("last");
        clock.Now += TimeSpan.FromMinutes(30);
        Assert.Equal("evidence-stale", Assert.Throws<NativeOperationException>(() => handles.Resolve(last)).ReasonCode);
    }

    [Theory]
    [InlineData("abcdefghijklmno\U0001F680 searchable", "abc")]
    [InlineData("1234567890\U0001F680 and more words near the end", "end")]
    [InlineData("0000000000000000 needle", "Needle")]
    public void Short_spans_keep_the_match_and_intact_unicode(string text, string query)
    {
        var (offset, length) = FluxKnowledge.Application.Search.CorpusRetrievalService.Excerpt(text, query, 16);
        var excerpt = text.Substring(offset, length);
        Assert.InRange(length, 1, 16);
        Assert.Contains(query, excerpt, StringComparison.OrdinalIgnoreCase);
        Assert.False(char.IsLowSurrogate(excerpt[0]));
        Assert.False(char.IsHighSurrogate(excerpt[^1]));
    }

    [Fact]
    public void Knowledge_and_code_retain_actionable_identity_and_skip_redundant_metadata()
    {
        var knowledge = Project(new { }, new[] { new { id = Root, sourceIdentity = @"C:\work\report.pdf",
            title = "report.pdf", sourceRevision = 3, content = "citation" } }, "knowledge.search")[0];
        Assert.Equal(Root, knowledge.GetProperty("id").GetGuid());
        Assert.Equal("citation", knowledge.GetProperty("content").GetString());
        Assert.False(knowledge.TryGetProperty("sourceRevision", out _));
        Assert.False(knowledge.TryGetProperty("title", out _));
        var code = new { items = new[] { new { documentId = Root, ordinal = 3, qualifiedName = "Code.Execute" } }, nextCursor = "next" };
        var page = Project(new { }, code, "code.query");
        Assert.Equal("next", page.GetProperty("nextCursor").GetString());
        Assert.False(page.GetProperty("items")[0].TryGetProperty("ordinal", out _));
        Assert.Equal(Root, page.GetProperty("items")[0].GetProperty("documentId").GetGuid());
        Assert.Equal(3, Project(new { detail = "standard" }, code, "code.query").GetProperty("items")[0].GetProperty("ordinal").GetInt32());
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Now { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;
    }
}
