using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluxKnowledge.Application.Contracts;
using FluxKnowledge.Application.IntegrationV1;
using FluxKnowledge.Application.Indexing;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Search;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using FluxKnowledge.Infrastructure.SqlServer.Search;
using FluxKnowledge.Infrastructure.SqlServer.Visibility;
using FluxKnowledge.Infrastructure.Inference;
using FluxKnowledge.Infrastructure.Usearch;
using FluxKnowledge.Integrations.Windows;
using FluxKnowledge.Integration.Tests.Support;
using FluxKnowledge.Integration.Tests.Indexing;
using FluxKnowledge.Web.Endpoints;
using FluxKnowledge.Web.Mcp;
using FluxKnowledge.Web.NativeV1;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace FluxKnowledge.Web.Tests.Endpoints;

public sealed partial class CorpusRetrievalEndToEndTests(NativeSqlServerFixture fixture, ITestOutputHelper output) : IClassFixture<NativeSqlServerFixture>
{
    private NativeSqlServerFixture Fixture => fixture;
    private ITestOutputHelper Output => output;

    [NativeSqlServerFact]
    public Task Scoped_HTTP_hybrid_search_uses_filtered_ANN_and_deletion_invalidates_citations() =>
        AssertScopedHttpHybridSearchAsync(passageCount: 513);

    [SqlServerScaleFact]
    [Trait("Category", "Scale")]
    public Task Scoped_HTTP_hybrid_search_above_ten_thousand_vectors_uses_filtered_ANN_and_deletion_invalidates_citations() =>
        AssertScopedHttpHybridSearchAsync(passageCount: 10_001);

    private async Task AssertScopedHttpHybridSearchAsync(int passageCount)
    {
        const string winning = "RepositoryWinner EvidenceMarker.";
        var text = string.Join('\n', Enumerable.Range(0, passageCount)
            .Select(index => index == passageCount - 1 ? winning : $"Segment {index:D5}."));
        await using var pipeline = await SqlToUsearchRebuildTests.PipelineEnvironment.CreateAsync(fixture, "Baseline.",
            new PassageBuilder(new WordTokenizer(), new PassagePolicy(2, 2, 128, 0, 0)),
            segmented: true, segmentMaximumVectors: 20_000);
        var record = await pipeline.AddRetainedAndPumpAsync(text);
        await using var db = await pipeline.Factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("UPDATE v SET SearchInputHash = c.SearchInputHash FROM Vectors v INNER JOIN TextChunks c ON c.Id = v.TextChunkId");
        var root = await (from value in db.PipelineRecords join source in db.SourceRevisions on value.SourceRevisionId equals source.Id
            where value.Id == record select source.SourceRootId).SingleAsync();
        var serving = new ForbidServingVectorValues();
        var reader = new SqlCorpusRetrievalReader(new LocalFactory(new DbContextOptionsBuilder<FluxKnowledgeDbContext>()
            .UseSqlServer(fixture.ConnectionString, sql => sql.EnableRetryOnFailure()).AddInterceptors(serving).Options));
        var codec = new CorpusEvidenceCodec(new EphemeralDataProtectionProvider());
        using var services = pipeline.Services.CreateScope();
        var ann = new ObservedAnnFactory(services.ServiceProvider.GetRequiredService<ICorpusAnnLeaseFactory>());
        await PrepareAnnAsync(pipeline.Factory, ann, reader);
        await WaitForFullTextAsync(pipeline.Factory);
        var engine = new HybridPassageRetrievalEngine(reader, reader,
            new SqlCorpusGenerationLeaseStore(pipeline.Factory, TimeProvider.System), ann, new Models(pipeline.Embeddings),
            new WindowsInteractiveGpuOwnerProbe(), codec, new LocalPrivateContentDisclosure(), searchTimeout: TimeSpan.FromSeconds(25));
        var service = new CorpusRetrievalService(reader, codec, new LocalPrivateContentDisclosure(), new(true), engine);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<INativeV1Facade>(new CorpusOnlyFacade(service));
        builder.Services.AddSingleton<NativeV1RequestMapper>();
        await using var app = builder.Build();
        app.MapFluxKnowledgeNativeV1();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var search = await client.PostAsJsonAsync("/api/v1/corpus/search", new { query = "RepositoryWinner EvidenceMarker", detail = "full", scope = "root", root_id = root, limit = 1 });
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        using var searchJson = JsonDocument.Parse(await search.Content.ReadAsStringAsync());
        var result = searchJson.RootElement.GetProperty("result");
        Assert.Equal("hybrid", result.GetProperty("retrievalMode").GetString());
        Assert.Equal("ready", result.GetProperty("semanticStatus").GetString());
        var hit = Assert.Single(result.GetProperty("results").EnumerateArray());
        Assert.Equal(winning, hit.GetProperty("passage").GetString()!.Trim());
        Assert.Equal(root, hit.GetProperty("rootId").GetGuid());
        using var shortResponse = await client.PostAsJsonAsync("/api/v1/corpus/search",
            new { query = "EvidenceMarker", scope = "root", root_id = root, limit = 1, passage_characters = 16 });
        using var shortJson = JsonDocument.Parse(await shortResponse.Content.ReadAsStringAsync());
        var excerpt = Assert.Single(shortJson.RootElement.GetProperty("result").GetProperty("results").EnumerateArray());
        Assert.Contains("EvidenceMarker", excerpt.GetProperty("passage").GetString(), StringComparison.Ordinal);
        Assert.Equal(16, excerpt.GetProperty("length").GetInt32());
        using var shortRead = await client.PostAsJsonAsync("/api/v1/corpus/read",
            new { evidence_ref = excerpt.GetProperty("evidenceRef").GetString(), context_characters = 0 });
        using var shortBody = JsonDocument.Parse(await shortRead.Content.ReadAsStringAsync());
        Assert.Equal(excerpt.GetProperty("passage").GetString(), shortBody.RootElement.GetProperty("result").GetProperty("text").GetString());
        var request = new { evidence_ref = hit.GetProperty("evidenceRef").GetString(), context_characters = 0 };
        using var read = await client.PostAsJsonAsync("/api/v1/corpus/read", request);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var readJson = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert.Equal(hit.GetProperty("passage").GetString(), readJson.RootElement.GetProperty("result").GetProperty("text").GetString());
        Assert.Equal(2, ann.FormatVersion);
        Assert.True(ann.SearchCalls > 0, "Scoped semantic retrieval must execute the native filtered index.");
        Assert.Equal(0, serving.VectorPayloadReads);
        Assert.Empty(await db.CorpusQueryLeases.ToArrayAsync());
        await db.PipelineRecords.Where(value => value.Id == record).ExecuteUpdateAsync(set => set.SetProperty(value => value.IsDeleted, true));
        using var stale = await client.PostAsJsonAsync("/api/v1/corpus/read", request);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var staleJson = JsonDocument.Parse(await stale.Content.ReadAsStringAsync());
        Assert.Equal("evidence-stale", staleJson.RootElement.GetProperty("reasonCode").GetString());
    }

    [NativeSqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Canonical_code_proof_returns_the_whole_late_method_over_HTTP_and_withholds_encoded_credentials(bool privateLiteral)
    {
        var method = privateLiteral ? "public string LateAnswer() {\nreturn \"eyJwYXNzd29yZCI6InN5bnRoZXRpYyJ9\";\n}" :
            "public int LateAnswer() {\nreturn 42;\n}";
        var code = "// 😀\r\n" + string.Concat(Enumerable.Repeat("// safe padding\r\n", 1_500)) +
            "namespace Sample { class C {\r\n" + method.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n} }";
        await using var pipeline = await SqlToUsearchRebuildTests.PipelineEnvironment.CreateAsync(
            fixture, "Baseline.", new PassageBuilder(new WordTokenizer()));
        await pipeline.AddAndPumpAtPathAsync(code, "late.cs");
        await WaitForFullTextAsync(pipeline.Factory);
        var service = new CorpusRetrievalService(new SqlCorpusRetrievalReader(pipeline.Factory),
            new CorpusEvidenceCodec(new EphemeralDataProtectionProvider()), new LocalPrivateContentDisclosure(), new(true));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<INativeV1Facade>(new CorpusOnlyFacade(service));
        builder.Services.AddSingleton<NativeV1RequestMapper>();
        await using var app = builder.Build();
        app.MapFluxKnowledgeNativeV1();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var search = await client.PostAsJsonAsync("/api/v1/corpus/search", new { query = "LateAnswer", scope = "all", limit = 1 });
        Assert.True(search.StatusCode == HttpStatusCode.OK,
            $"Expected HTTP 200, received {(int)search.StatusCode}: {await search.Content.ReadAsStringAsync()}");
        using var searchJson = JsonDocument.Parse(await search.Content.ReadAsStringAsync());
        var results = searchJson.RootElement.GetProperty("result").GetProperty("results");
        if (privateLiteral)
        {
            Assert.Empty(results.EnumerateArray());
            Assert.DoesNotContain("eyJwYXNz", searchJson.RootElement.ToString(), StringComparison.Ordinal);
            return;
        }
        var hit = Assert.Single(results.EnumerateArray());
        Assert.True(hit.GetProperty("startOffset").GetInt32() > 16_384);
        using var read = await client.PostAsJsonAsync("/api/v1/corpus/read",
            new { evidence_ref = hit.GetProperty("evidenceRef").GetString(), context_characters = 4096 });
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var readJson = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        var result = readJson.RootElement.GetProperty("result");
        Assert.Contains(method, result.GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal(hit.GetProperty("startOffset").GetInt32(), result.GetProperty("citedStart").GetInt32());
    }

    [NativeSqlServerTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Real_ingress_workers_publication_HTTP_search_and_reference_read_return_the_same_complete_passage(bool hybrid, bool segmented)
    {
        var text = string.Concat(Enumerable.Repeat("Every payment requires a manager approval. ", 8)) +
            "INV-42 confirms the final approved payment.";
        var passages = new PassageBuilder(new WordTokenizer(), new PassagePolicy(12, 16, 160, 8, 80));
        await using var pipeline = await SqlToUsearchRebuildTests.PipelineEnvironment.CreateAsync(fixture, text, passages, segmented: segmented);
        await WaitForFullTextAsync(pipeline.Factory);
        using var pipelineScope = pipeline.Services.CreateScope();
        var ann = new ObservedAnnFactory(pipelineScope.ServiceProvider.GetRequiredService<ICorpusAnnLeaseFactory>());
        var reader = new SqlCorpusRetrievalReader(pipeline.Factory);
        var codec = new CorpusEvidenceCodec(new EphemeralDataProtectionProvider());
        HybridPassageRetrievalEngine? engine = null;
        if (hybrid)
        {
            await using var context = await pipeline.Factory.CreateDbContextAsync();
            await context.Database.ExecuteSqlRawAsync("UPDATE v SET SearchInputHash = c.SearchInputHash FROM Vectors v INNER JOIN TextChunks c ON c.Id = v.TextChunkId");
            await PrepareAnnAsync(pipeline.Factory, ann, reader);
            engine = new(reader, reader, new SqlCorpusGenerationLeaseStore(pipeline.Factory, TimeProvider.System),
                ann, new Models(pipeline.Embeddings),
                new WindowsInteractiveGpuOwnerProbe(), codec, new LocalPrivateContentDisclosure());
        }
        var service = new CorpusRetrievalService(reader, codec, new LocalPrivateContentDisclosure(), new CorpusRetrievalOptions(true), engine);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<INativeV1Facade>(new CorpusOnlyFacade(service));
        builder.Services.AddSingleton<NativeV1RequestMapper>();
        await using var app = builder.Build();
        app.MapFluxKnowledgeNativeV1();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var search = await client.PostAsJsonAsync("/api/v1/corpus/search", new { query = "INV-42", detail = "full", scope = "all", limit = 1 });
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        using var searchJson = JsonDocument.Parse(await search.Content.ReadAsStringAsync());
        var result = searchJson.RootElement.GetProperty("result");
        Assert.False(result.TryGetProperty("candidateCount", out _));
        Assert.Equal(hybrid ? "hybrid" : "lexical", result.GetProperty("retrievalMode").GetString());
        if (hybrid) Assert.Equal("ready", result.GetProperty("semanticStatus").GetString());
        var hit = Assert.Single(result.GetProperty("results").EnumerateArray());
        var body = hit.GetProperty("passage").GetString();
        await using (var context = await pipeline.Factory.CreateDbContextAsync())
            Assert.Equal((await context.TextChunks.SingleAsync(c => c.Id == hit.GetProperty("chunkId").GetInt64())).Content, body);
        using var read = await client.PostAsJsonAsync("/api/v1/corpus/read",
            new { evidence_ref = hit.GetProperty("evidenceRef").GetString(), context_characters = 0 });
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var readJson = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert.Equal(body, readJson.RootElement.GetProperty("result").GetProperty("text").GetString());
        if (hybrid) Assert.True(ann.SearchCalls > 0, "Semantic ready must have executed native ANN, not lexical fallback.");
        if (segmented)
        {
            Assert.Equal(2, ann.FormatVersion);
            var tools = new NativeV1McpTools(new CorpusOnlyFacade(service), new NativeV1RequestMapper(), new());
            var mcpSearch = await tools.CorpusSearch("INV-42", 1);
            using var mcpJson = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(Assert.Single(mcpSearch.Content)).Text);
            var mcpResult = mcpJson.RootElement.GetProperty("result");
            Assert.Equal("hybrid", mcpResult.GetProperty("retrievalMode").GetString());
            Assert.Equal("ready", mcpResult.GetProperty("semanticStatus").GetString());
            var mcpHit = Assert.Single(mcpResult.GetProperty("results").EnumerateArray());
            Assert.Equal(body, mcpHit.GetProperty("passage").GetString());
            var mcpRead = await tools.CorpusRead(mcpHit.GetProperty("evidenceRef").GetString()!, 0);
            using var mcpReadJson = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(Assert.Single(mcpRead.Content)).Text);
            Assert.Equal(body, mcpReadJson.RootElement.GetProperty("result").GetProperty("text").GetString());
            Assert.True(ann.SearchCalls >= 2);
        }
    }

    [NativeSqlServerFact]
    public async Task Shortened_JSON_that_fails_disclosure_is_never_returned_as_readable_evidence()
    {
        await using var pipeline = await SqlToUsearchRebuildTests.PipelineEnvironment.CreateAsync(
            fixture, "Baseline.", new PassageBuilder(new WordTokenizer()));
        const string json = """{"answer":"abcdefghijklmnopqrstuvwxyz"}""";
        await pipeline.AddAndPumpAsync(json);
        await WaitForFullTextAsync(pipeline.Factory);
        var service = new CorpusRetrievalService(new SqlCorpusRetrievalReader(pipeline.Factory),
            new CorpusEvidenceCodec(new EphemeralDataProtectionProvider()), new LocalPrivateContentDisclosure(), new(true));
        var request = new CorpusSearchRequest("answer", 1, "all", null, null, "literal");
        Assert.Equal(json, Assert.Single((await service.SearchAsync(request, CancellationToken.None)).Results).Passage);
        var clipped = await service.SearchAsync(request with { PassageCharacters = 16 }, CancellationToken.None);
        Assert.Empty(clipped.Results);
        Assert.Contains("excerpt-withheld", clipped.Warnings);
    }

    [NativeSqlServerFact]
    public async Task Published_plain_text_is_searchable_and_readable_over_real_HTTP_and_SQL()
    {
        var options = new DbContextOptionsBuilder<FluxKnowledgeDbContext>()
            .UseSqlServer(fixture.ConnectionString).Options;
        IDbContextFactory<FluxKnowledgeDbContext> factory = new LocalFactory(options);
        var rootId = Guid.NewGuid();
        var sourceRevisionId = Guid.NewGuid();
        var sourceIdentityId = Guid.NewGuid();
        var recordId = Guid.NewGuid();
        var artifactId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var canonicalText = string.Concat(Enumerable.Repeat("A retained ordinary text answer explains the approval process. ", 10)) +
            "The evidence marker is INV-42.";
        var hash = Hash(canonicalText);
        var passage = Assert.Single(new PassageBuilder(new WordTokenizer()).Build(canonicalText));
        await using (var context = await factory.CreateDbContextAsync())
        {
            context.SourceRootConfigurations.Add(new SourceRootConfigurationEntity
            {
                Id = rootId, CanonicalPath = @"C:\retained-corpus", DisplayName = "Corpus",
                State = 0, Recursive = true, IncludePatternsJson = "[]", ExcludePatternsJson = "[]",
                MaximumFileBytes = 1024 * 1024, AllowedClassificationsJson = "[]",
                ReconciliationCadenceSeconds = 60, ConfigurationRevision = 1,
                CreatedAtUtc = now, UpdatedAtUtc = now
            });
            context.SourceRevisions.Add(new SourceRevisionEntity
            {
                Id = sourceRevisionId, SourceRootId = rootId,
                StableSourceIdentity = @"C:\retained-corpus\sample.txt", Revision = 1,
                ContentSha256 = hash, CanonicalPath = @"C:\retained-corpus\sample.txt",
                Classification = "AcceptedUtf8Text", Extension = ".txt",
                ByteLength = canonicalText.Length, DiscoveredAtUtc = now
            });
            context.SourceIdentities.Add(new SourceIdentityEntity
            {
                Id = sourceIdentityId, SourceKind = "local file",
                StableKey = @"C:\retained-corpus\sample.txt", CreatedAtUtc = now
            });
            context.PipelineRecords.Add(new PipelineRecordEntity
            {
                Id = recordId, SourceIdentityId = sourceIdentityId, SourceRevisionId = sourceRevisionId,
                Revision = 1, ContentHash = hash, RootLineageRecordId = recordId,
                CurrentStage = (int)PipelineStage.Publish, CompletionCriteriaMet = true,
                RegisteredAtUtc = now
            });
            context.Artifacts.Add(new ArtifactEntity
            {
                Id = artifactId, PipelineRecordId = recordId, SourceRevision = 1,
                Stage = (int)PipelineStage.CanonicalIndex, ContentHash = hash,
                ContentType = "text/plain", SearchText = canonicalText, CreatedAtUtc = now
            });
            context.TextChunks.Add(new TextChunkEntity
            {
                ArtifactId = artifactId, SourceRevision = 1, Ordinal = 0,
                StartOffset = 0, Length = canonicalText.Length, Content = canonicalText,
                ContentHash = hash, PassagePolicyFingerprint = passage.PassagePolicyFingerprint,
                ContextHeader = passage.ContextHeader, SearchInputHash = passage.SearchInputHash
            });
            await context.SaveChangesAsync();
        }
        await WaitForFullTextAsync(factory);
        var service = new CorpusRetrievalService(new SqlCorpusRetrievalReader(factory),
            new CorpusEvidenceCodec(new EphemeralDataProtectionProvider()),
            new LocalPrivateContentDisclosure(), new CorpusRetrievalOptions(CoherentPassagesEnabled: true));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<INativeV1Facade>(new CorpusOnlyFacade(service));
        builder.Services.AddSingleton<NativeV1RequestMapper>();
        builder.Services.AddSingleton<INativeOperationStore>(new SqlNativeOperationStore(factory, TimeProvider.System));
        builder.Services.AddSingleton<ICodexHookAuditWriter>(new SqlCodexHookAuditWriter(factory));
        var handles = new CorpusEvidenceHandles();
        builder.Services.AddSingleton(handles);
        builder.Services.AddSingleton<ICodexPromptContextService>(new CodexPromptContextService(service, handles: handles));
        builder.Services.AddSingleton<NativeCodexHookService>();
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
            await next(context);
        });
        app.UseLocalOperatorLoopbackGate();
        app.MapFluxKnowledgeNativeV1();
        app.MapFluxKnowledgeNativeCodexHooks();
        await app.StartAsync();
        using var client = app.GetTestClient();

        using var search = await client.PostAsJsonAsync("/api/v1/corpus/search",
            new { query = "INV-42", detail = "full", scope = "root", root_id = rootId });
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        using var searchJson = JsonDocument.Parse(await search.Content.ReadAsStringAsync());
        var hit = Assert.Single(searchJson.RootElement.GetProperty("result").GetProperty("results").EnumerateArray());
        Assert.Equal(canonicalText, hit.GetProperty("passage").GetString());
        Assert.Equal(rootId, hit.GetProperty("rootId").GetGuid());
        var evidenceRef = hit.GetProperty("evidenceRef").GetString();
        Assert.True(evidenceRef!.Length > 100);
        using var limited = await client.PostAsJsonAsync("/api/v1/corpus/search",
            new { query = "INV-42", match_mode = "literal", scope = "root", root_id = rootId, passage_characters = 32 });
        using var limitedJson = JsonDocument.Parse(await limited.Content.ReadAsStringAsync());
        var clipped = Assert.Single(limitedJson.RootElement.GetProperty("result").GetProperty("results").EnumerateArray());
        var excerpt = clipped.GetProperty("passage").GetString()!;
        Assert.Contains("INV-42", excerpt, StringComparison.Ordinal);
        Assert.InRange(excerpt.Length, 6, 32);
        Assert.Equal(excerpt, canonicalText.Substring(clipped.GetProperty("startOffset").GetInt32(), excerpt.Length));
        Assert.Contains("passage-bounded", clipped.GetRawText(), StringComparison.Ordinal);
        var handle = clipped.GetProperty("evidenceRef").GetString()!;
        Assert.InRange(handle.Length, 22, 32);
        var mcp = new NativeV1McpTools(new CorpusOnlyFacade(service), app.Services.GetRequiredService<NativeV1RequestMapper>(), new());
        var reply = await mcp.CorpusRead(handle, 0);
        using var replyJson = JsonDocument.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(reply.Content.Single()).Text!);
        Assert.Equal(excerpt, replyJson.RootElement.GetProperty("result").GetProperty("text").GetString());
        Assert.Equal(handle, replyJson.RootElement.GetProperty("result").GetProperty("evidenceRef").GetString());

        using var read = await client.PostAsJsonAsync("/api/v1/corpus/read",
            new { evidence_ref = evidenceRef, context_characters = 0 });
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var readJson = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert.Equal(canonicalText, readJson.RootElement.GetProperty("result").GetProperty("text").GetString());

        using var hook = await client.PostAsJsonAsync("/native/v1/codex/hooks/UserPromptSubmit",
            new { prompt = "evidence marker", cwd = @"C:\retained-corpus" });
        Assert.Equal(HttpStatusCode.OK, hook.StatusCode);
        using var hookJson = JsonDocument.Parse(await hook.Content.ReadAsStringAsync());
        var packet = hookJson.RootElement.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString()!;
        using var packetRecord = JsonDocument.Parse(packet[(packet.IndexOf('\n') + 1)..]);
        Assert.Equal(canonicalText, packetRecord.RootElement.GetProperty("passage").GetString());
        var hookReference = packetRecord.RootElement.GetProperty("evidence_ref").GetString()!;
        Assert.StartsWith("e1.", hookReference, StringComparison.Ordinal);
        Assert.Equal(canonicalText, (await service.ReadAsync(new CorpusReadRequest(handles.Resolve(hookReference), 0), CancellationToken.None)).Text);
        using var hookRead = await client.PostAsJsonAsync("/api/v1/corpus/read", new { evidence_ref = hookReference, context_characters = 0 });
        using var hookReadJson = JsonDocument.Parse(await hookRead.Content.ReadAsStringAsync());
        Assert.Equal(canonicalText, hookReadJson.RootElement.GetProperty("result").GetProperty("text").GetString());
        using var unscopedHook = await client.PostAsJsonAsync("/native/v1/codex/hooks/UserPromptSubmit",
            new { prompt = "evidence marker" });
        Assert.Equal("{\"continue\":true}", await unscopedHook.Content.ReadAsStringAsync());

        await using (var context = await factory.CreateDbContextAsync())
        {
            var record = await context.PipelineRecords.FindAsync(recordId);
            Assert.NotNull(record);
            record.IsDeleted = true;
            await context.SaveChangesAsync();
        }
        using var staleShort = await client.PostAsJsonAsync("/api/v1/corpus/read", new { evidence_ref = handle });
        using var staleShortJson = JsonDocument.Parse(await staleShort.Content.ReadAsStringAsync());
        Assert.Equal("evidence-stale", staleShortJson.RootElement.GetProperty("reasonCode").GetString());
        using var stale = await client.PostAsJsonAsync("/api/v1/corpus/read",
            new { evidence_ref = evidenceRef, context_characters = 128 });
        using var staleJson = JsonDocument.Parse(await stale.Content.ReadAsStringAsync());
        Assert.Equal("evidence-stale", staleJson.RootElement.GetProperty("reasonCode").GetString());
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private sealed class WordTokenizer : IPassageTokenizer
    {
        public string Fingerprint => "synthetic-http-word-v1";
        public int CountTokens(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private sealed class Models(IEmbeddingProvider embedding) : IScheduledPassageInference, IPassageReranker
    {
        public EmbeddingProfile EmbeddingProfile { get; } = new(DeterministicTokenHashEmbeddingProvider.Fingerprint, 256);
        public string RerankerFingerprint => "synthetic-http-ranker-v1";
        public ValueTask<T> ExecuteAsync<T>(Func<IEmbeddingProvider, IPassageReranker, CancellationToken, ValueTask<T>> work,
            CancellationToken ct) => work(embedding, this, ct);
        public ValueTask<RerankResult> RerankAsync(string query, IReadOnlyList<RerankPassage> passages, CancellationToken ct) =>
            ValueTask.FromResult(new RerankResult(passages.Select((p, i) => new RerankScore(p.PassageId, -i)).ToArray(), RerankerFingerprint));
    }

    internal static async Task WaitForFullTextAsync(IDbContextFactory<FluxKnowledgeDbContext> factory)
    {
        await using var db = await factory.CreateDbContextAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        const string sql = """
            SELECT CASE WHEN COUNT(*) = 1 AND SUM(CASE WHEN is_enabled = 1
                AND change_tracking_state_desc = N'AUTO' AND has_crawl_completed = 1
                AND CONVERT(int, OBJECTPROPERTYEX(object_id, 'TableFulltextPopulateStatus')) = 0
                AND CONVERT(int, OBJECTPROPERTYEX(object_id, 'TableFulltextPendingChanges')) = 0
                THEN 1 ELSE 0 END) = 1 THEN 1 ELSE 0 END AS [Value]
            FROM sys.fulltext_indexes WHERE object_id = OBJECT_ID(N'TextChunks')
            """;
        while (await db.Database.SqlQueryRaw<int>(sql).SingleAsync(deadline.Token) != 1)
            await Task.Delay(100, deadline.Token);
    }

    private static async Task PrepareAnnAsync(IDbContextFactory<FluxKnowledgeDbContext> factory,
        ICorpusAnnLeaseFactory ann, SqlCorpusRetrievalReader reader)
    {
        var store = new SqlCorpusGenerationLeaseStore(factory, TimeProvider.System);
        var sqlLease = await store.TryAcquireReadableAsync(Guid.NewGuid(), new WindowsInteractiveGpuOwnerProbe().Current,
            DeterministicTokenHashEmbeddingProvider.Fingerprint, 256, CancellationToken.None)
            ?? throw new InvalidOperationException("The owned HTTP fixture has no readable published generation.");
        await using var warm = await ann.OpenAsync(sqlLease, CancellationToken.None);
        await warm.PrepareAsync(reader, CancellationToken.None);
        Assert.True(warm.IsPrepared(reader));
    }

    private sealed class ForbidServingVectorValues : DbCommandInterceptor
    {
        public int VectorPayloadReads { get; private set; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData data,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("[Values]", StringComparison.Ordinal))
            { VectorPayloadReads++; throw new InvalidOperationException("Serving must not read SQL vector payloads."); }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ObservedAnnFactory(ICorpusAnnLeaseFactory inner) : ICorpusAnnLeaseFactory
    {
        public int SearchCalls { get; private set; }
        public int FormatVersion { get; private set; }
        public async ValueTask<ICorpusAnnLease> OpenAsync(ICorpusGenerationLease lease, CancellationToken cancellationToken)
        {
            FormatVersion = lease.Generation.FormatVersion;
            return new ObservedLease(await inner.OpenAsync(lease, cancellationToken), this);
        }
        private sealed class ObservedLease(ICorpusAnnLease innerLease, ObservedAnnFactory owner) : ICorpusAnnLease
        {
            public Guid LeaseId => innerLease.LeaseId;
            public IndexGenerationDescriptor Generation => innerLease.Generation;
            public ValueTask<bool> IsCurrentAsync(CancellationToken token) => innerLease.IsCurrentAsync(token);
            public ValueTask<bool> IsReadableAsync(CancellationToken token) => innerLease.IsReadableAsync(token);
            public bool IsPrepared(ICorpusAnnBindingPreparation metadata) => innerLease.IsPrepared(metadata);
            public ValueTask PrepareAsync(ICorpusAnnBindingPreparation metadata, CancellationToken token) => innerLease.PrepareAsync(metadata, token);
            public ValueTask<IReadOnlyList<AnnMatch>> SearchAsync(IReadOnlyList<float> query, int limit, CancellationToken token)
            { owner.SearchCalls++; return innerLease.SearchAsync(query, limit, token); }
            public ValueTask<IReadOnlyList<AnnMatch>> SearchAsync(IReadOnlyList<float> query, int limit,
                ResolvedCorpusScope scope, ICorpusAnnScopeSelection selection, CancellationToken token)
            { owner.SearchCalls++; return innerLease.SearchAsync(query, limit, scope, selection, token); }
            public ValueTask DisposeAsync() => innerLease.DisposeAsync();
        }
    }

    private sealed class LocalFactory(DbContextOptions<FluxKnowledgeDbContext> options) : IDbContextFactory<FluxKnowledgeDbContext>
    {
        public FluxKnowledgeDbContext CreateDbContext() => new(options);
    }

    private sealed class CorpusOnlyFacade(CorpusRetrievalService service) : INativeV1Facade
    {
        public async ValueTask<object> ExecuteQueryAsync(string family, object request, CancellationToken cancellationToken) =>
            request switch
            {
                CorpusSearchRequest search => await service.SearchAsync(search, cancellationToken),
                CorpusReadRequest read => await service.ReadAsync(read, cancellationToken),
                _ => throw new NativeOperationException("invalid-request")
            };
        public ValueTask<NativeActionPreview> PreviewAsync(string family, object command, string surface, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public ValueTask<NativeActionReceipt> CommitAsync(string family, object command, string confirmationId, string idempotencyKey, string surface, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
