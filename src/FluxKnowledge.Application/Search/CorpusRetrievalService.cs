using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using System.Text.Json;
using FluxKnowledge.Application.Contracts;
using FluxKnowledge.Application.IntegrationV1;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Visibility;

namespace FluxKnowledge.Application.Search;

public interface ICorpusRetrievalService
{
    ValueTask<CorpusSearchResponse> SearchAsync(CorpusSearchRequest request, CancellationToken token);
    ValueTask<CorpusPassageResponse> ReadAsync(CorpusReadRequest request, CancellationToken token);
}

/// <summary>Internal model-free path for bounded automatic workspace context.</summary>
public interface ICorpusLexicalRetrievalService
{
    ValueTask<CorpusSearchResponse> SearchLexicalAsync(CorpusSearchRequest request, CancellationToken token);
    ValueTask<CorpusPassageResponse> ReadAsync(CorpusReadRequest request, CancellationToken token);
}

/// <summary>Local release gate; enable coherent passages only with the corresponding clean rebuild.</summary>
public sealed record CorpusRetrievalOptions(bool CoherentPassagesEnabled = false);

public sealed class CorpusRetrievalService(
    ICorpusRetrievalReader reader,
    ICorpusEvidenceCodec evidenceCodec,
    ILocalPrivateContentDisclosure disclosure,
    CorpusRetrievalOptions? options = null,
    IHybridPassageRetrieval? hybrid = null) : ICorpusRetrievalService, ICorpusLexicalRetrievalService
{
    private static readonly CompareInfo EnglishCompare = CultureInfo.GetCultureInfo("en-US").CompareInfo;
    private const CompareOptions FullTextCompareOptions = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;

    public async ValueTask<CorpusSearchResponse> SearchAsync(
        CorpusSearchRequest request, CancellationToken token)
    {
        var query = ValidateSearchRequest(request);
        if (hybrid is not null) return await hybrid.SearchAsync(request with { Query = query }, token).ConfigureAwait(false);
        return await SearchModelFreeAsync(request, query, token).ConfigureAwait(false);
    }

    internal static bool CanReturnExcerpt(EligibleContext current, CorpusEvidenceBinding binding,
        string expected, ILocalPrivateContentDisclosure disclosure, List<string> warnings)
    {
        // Even a safe complete passage can become malformed structured data when clipped.
        if (current.StartOffset == binding.CitedStart && current.Text == expected &&
            !disclosure.EvaluateCode(current.Text, LocalDisclosureKind.RetainedDetail, current.TextProof).Withheld &&
            NativeV1EnvelopeProtector.CanDiscloseResult(JsonSerializer.SerializeToElement(current.Text))) return true;
        if (!warnings.Contains("excerpt-withheld")) warnings.Add("excerpt-withheld");
        return false;
    }

    internal static (int Offset, int Length) Excerpt(string text, string query, int maximum)
    {
        var match = text.IndexOf(query, StringComparison.Ordinal);
        if (match < 0) match = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        var anchor = match >= 0 ? match : Math.Max(0, FindLexicalAnchor(text, query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        var margin = match >= 0 ? Math.Max(0, maximum - query.Length) / 2 : maximum / 4;
        var start = Math.Clamp(anchor - margin, 0, Math.Max(0, text.Length - maximum));
        if (start > 0 && char.IsLowSurrogate(text[start])) start++;
        var end = Math.Min(text.Length, start + maximum);
        if (end < text.Length && char.IsHighSurrogate(text[end - 1])) end--;
        return (start, end - start);
    }

    public ValueTask<CorpusSearchResponse> SearchLexicalAsync(
        CorpusSearchRequest request, CancellationToken token) =>
        SearchModelFreeAsync(request, ValidateSearchRequest(request), token);

    private ValueTask<CorpusSearchResponse> SearchModelFreeAsync(CorpusSearchRequest request, string query, CancellationToken token) =>
        request.MatchMode == "literal" ? SearchLiteralBoundedAsync(request, query, token) : SearchLexicalCoreAsync(request, query, token);

    private async ValueTask<CorpusSearchResponse> SearchLiteralBoundedAsync(CorpusSearchRequest request, string query, CancellationToken callerToken)
    {
        callerToken.ThrowIfCancellationRequested();
        var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var budget = CancellationTokenSource.CreateLinkedTokenSource(callerToken, deadline.Token);
        var work = SearchLexicalCoreAsync(request, query, budget.Token).AsTask();
        try { return await work.WaitAsync(TimeSpan.FromSeconds(25), callerToken).ConfigureAwait(false); }
        catch (Exception error) when (!callerToken.IsCancellationRequested &&
            (error is TimeoutException || error is OperationCanceledException && deadline.IsCancellationRequested))
        { throw new PassageRetrievalRefusalException("timeout"); }
        finally
        {
            budget.Cancel();
            _ = DisposeAfterLiteralSettlesAsync(work, budget, deadline);
        }
    }

    private static async Task DisposeAfterLiteralSettlesAsync(Task work, params CancellationTokenSource[] sources)
    {
        try { await work.ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException) { }
        finally { foreach (var source in sources) source.Dispose(); }
    }

    private static string ValidateSearchRequest(CorpusSearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.PassageCharacters is < 16 or > 1024 || request.MatchMode is not ("keyword" or "literal")) throw new NativeOperationException("invalid-request");
        var query = request.MatchMode == "literal" ? request.Query : request.Query?.Trim().Normalize(NormalizationForm.FormC);
        if (string.IsNullOrWhiteSpace(query) || query.Length > 2048)
            throw new NativeOperationException("invalid-query");
        if (request.Limit is < 1 or > 20)
            throw new NativeOperationException("invalid-limit");
        if (request.Scope is not ("all" or "root" or "workspace") ||
            request.Scope == "all" && (request.RootId.HasValue || request.Cwd is not null) ||
            request.Scope == "root" && (!request.RootId.HasValue || request.Cwd is not null) ||
            request.Scope == "workspace" && (request.RootId.HasValue || string.IsNullOrWhiteSpace(request.Cwd)))
            throw new NativeOperationException("invalid-request");
        return query;
    }

    private async ValueTask<CorpusSearchResponse> SearchLexicalCoreAsync(
        CorpusSearchRequest request, string query, CancellationToken token)
    {
        var scope = await reader.ResolveScopeAsync(request.Scope, request.RootId, request.Cwd, token)
            .ConfigureAwait(false) ?? throw new NativeOperationException("scope-unavailable");
        token.ThrowIfCancellationRequested();
        var literal = request.MatchMode == "literal";
        var readiness = literal ? new CorpusLexicalReadiness(false, true) : await reader.GetLexicalReadinessAsync(token).ConfigureAwait(false);
        if (!literal && !readiness.IndexPresent) throw new NativeOperationException("lexical-unavailable");
        var candidates = literal
            ? reader is IHybridPassageCandidateReader literalReader
                ? await literalReader.ReadLiteralCandidatesAsync(query, scope, token).ConfigureAwait(false)
                : throw new NativeOperationException("lexical-unavailable")
            : await reader.SearchAsync(query, scope, request.Limit, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var lexicalTerms = !literal && candidates.Any(static candidate => candidate.FullTextRank > 0)
            ? await reader.GetLexicalTermsAsync(query, token).ConfigureAwait(false)
            : [];
        var warnings = new List<string>();
        var hits = new List<CorpusSearchHit>(request.Limit);
        var returnedBindings = new List<CorpusEvidenceBinding>(request.Limit);
        var passagesPerDocument = new Dictionary<(Guid? Owner, Guid UnrootedRecord), int>();
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (hits.Count == request.Limit) break;
            var documentKey = candidate.OwnerSourceRevisionId.HasValue
                ? (candidate.OwnerSourceRevisionId, Guid.Empty)
                : ((Guid?)null, candidate.PipelineRecordId);
            if (passagesPerDocument.GetValueOrDefault(documentKey) >= 2) continue;
            if (candidate.Content.Length != candidate.Length || candidate.Length is < 1 or > 2048 ||
                candidate.StartOffset < 0 ||
                !PassageIntegrityVerifier.Shared.MatchesBody(candidate))
                continue;

            var coherent = options?.CoherentPassagesEnabled == true;
            var searchInput = candidate.ContextHeader.Length == 0
                ? candidate.Content : candidate.ContextHeader + "\n" + candidate.Content;
            if (coherent && (candidate.PassagePolicyFingerprint.Length != 64 ||
                !PassageIntegrityVerifier.Shared.MatchesSearchInput(candidate))) continue;
            if (disclosure.Evaluate(candidate.ContextHeader, LocalDisclosureKind.CorpusMetadata).Withheld) continue;
            if (coherent && (disclosure.EvaluateCode(searchInput, LocalDisclosureKind.RetainedDetail,
                candidate.DisclosureProof, candidate.ContextHeader.Length == 0 ? 0 : candidate.ContextHeader.Length + 1).Withheld ||
                !NativeV1EnvelopeProtector.CanDiscloseResult(JsonSerializer.SerializeToElement(searchInput)))) continue;
            var match = candidate.Content.IndexOf(query, StringComparison.Ordinal);
            if (literal && match < 0) continue;
            var lexicalAnchor = match >= 0 ? match : FindLexicalAnchor(candidate.Content, lexicalTerms);
            var headerMatch = coherent && candidate.FullTextRank > 0 &&
                FindLexicalAnchor(candidate.ContextHeader, lexicalTerms) >= 0;
            if (lexicalAnchor < 0 && !headerMatch || match < 0 && candidate.FullTextRank <= 0) continue;
            if (options?.CoherentPassagesEnabled == true && candidate.Length > 1024) continue;
            var localStart = options?.CoherentPassagesEnabled == true ? 0 : match >= 0
                ? match
                : Math.Min(lexicalAnchor, Math.Max(0, candidate.Length - 1024));
            if (localStart > 0 && char.IsLowSurrogate(candidate.Content[localStart])) localStart--;
            var localLength = options?.CoherentPassagesEnabled == true
                ? candidate.Length : Math.Min(1024, candidate.Length - localStart);
            if (localStart + localLength < candidate.Length &&
                char.IsHighSurrogate(candidate.Content[localStart + localLength - 1])) localLength--;
            var passage = candidate.Content.Substring(localStart, localLength);
            var source = disclosure.Evaluate(candidate.SourceIdentity, LocalDisclosureKind.CorpusMetadata);
            var title = disclosure.Evaluate(Path.GetFileName(candidate.SourceIdentity), LocalDisclosureKind.CorpusMetadata);
            var text = disclosure.EvaluateCode(passage, LocalDisclosureKind.RetainedDetail,
                candidate.DisclosureProof?.Slice(candidate.StartOffset + localStart, localLength));
            if (source.Withheld || title.Withheld || text.Withheld) continue;

            var clipped = localLength > request.PassageCharacters;
            if (clipped)
            {
                var span = Excerpt(passage, query, request.PassageCharacters);
                localStart += span.Offset;
                localLength = span.Length;
                passage = passage.Substring(span.Offset, localLength);
            }

            var binding = new CorpusEvidenceBinding(
                2, candidate.RootId, candidate.OwnerSourceRevisionId,
                Hash(candidate.SourceIdentity), candidate.PipelineRecordId,
                candidate.PipelineRecordRevision, candidate.ArtifactId,
                candidate.ArtifactHash, candidate.ChunkId, candidate.ChunkHash,
                candidate.StartOffset + localStart, localLength, candidate.CorpusEpoch);
            var current = await reader.ReadAsync(binding, 0, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (current is null) continue;
            if (clipped && !CanReturnExcerpt(current, binding, passage, disclosure, warnings)) continue;
            if (current.DisclosureText is null ||
                disclosure.EvaluateCodeGuard(current.DisclosureText, LocalDisclosureKind.RetainedDetail,
                    current.GuardProof, current.StartOffset, current.Text.Length).Withheld ||
                !NativeV1EnvelopeProtector.CanDiscloseResult(JsonSerializer.SerializeToElement(current.DisclosureText)))
                continue;
            var citation = CorpusCitationMapper.Map(current.DocumentMetadataJson,
                binding.CitedStart, binding.CitedLength, candidate.SourceIdentity);
            var hit = new CorpusSearchHit(
                evidenceCodec.Encode(binding), source.Value!, candidate.RootId,
                candidate.OwnerSourceRevisionId, candidate.PipelineRecordId,
                candidate.PipelineRecordRevision, title.Value!, candidate.ChunkId,
                candidate.ChunkHash, binding.CitedStart, localLength, clipped ? current.Text : text.Value!,
                citation.Locations, candidate.OriginKind == 3 ? "metadata" : citation.ExtractionMethod,
                [match >= 0 ? "exact:ordinal" : headerMatch && lexicalAnchor < 0 ? "lexical:context-header" : "lexical:full-text",
                 ..(clipped || match >= 0 && query.Length > localLength ? new[] { "passage-bounded" } : []),
                 ..citation.Warnings]);
            if (!NativeV1EnvelopeProtector.CanDiscloseResult(JsonSerializer.SerializeToElement(hit))) continue;
            hits.Add(hit);
            if (literal) returnedBindings.Add(binding);
            passagesPerDocument[documentKey] = passagesPerDocument.GetValueOrDefault(documentKey) + 1;
        }

        if (literal && returnedBindings.Count > 0)
        {
            var valid = await reader.ValidateCurrentBindingsAsync(returnedBindings, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (hits.RemoveAll(hit => !valid.Contains(hit.ChunkId)) > 0) warnings.Add("publication-changed");
            if (hits.Count == 0) throw new PassageRetrievalRefusalException("index-updating");
        }
        if (!readiness.PopulationComplete) warnings.Add("full-text-populating");
        if (candidates.Count >= 100) warnings.Add("candidate-budget-reached");
        if (lexicalTerms.Count >= 512) warnings.Add("lexical-term-budget-reached");
        var response = new CorpusSearchResponse(hits,
            new CorpusResolvedScope(scope.Kind, scope.RootIds, scope.CanonicalCwd),
            "lexical", literal ? "not-requested" : "not-enabled", null, warnings);
        if (!NativeV1EnvelopeProtector.CanDiscloseResult(JsonSerializer.SerializeToElement(response)))
            throw new NativeOperationException("content-withheld");
        return response;
    }

    private static string Hash(string text) => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static int FindLexicalAnchor(string content, IReadOnlyList<string> terms)
    {
        var best = -1;
        foreach (var term in terms)
        {
            if (term.Length == 0) continue;
            var searchFrom = 0;
            while (searchFrom < content.Length)
            {
                var index = EnglishCompare.IndexOf(content, term, searchFrom, FullTextCompareOptions);
                if (index < 0) break;
                var wordStart = index;
                while (wordStart > 0 && IsWordPart(content[wordStart - 1])) wordStart--;
                var wordEnd = index;
                while (wordEnd < content.Length && IsWordPart(content[wordEnd])) wordEnd++;
                if (EnglishCompare.Compare(content.AsSpan(wordStart, wordEnd - wordStart),
                        term.AsSpan(), FullTextCompareOptions) == 0 &&
                    (best < 0 || wordStart < best)) best = wordStart;
                searchFrom = index + 1;
            }
        }
        return best;
    }

    private static bool IsWordPart(char character) => char.IsLetterOrDigit(character) ||
        CharUnicodeInfo.GetUnicodeCategory(character) is UnicodeCategory.NonSpacingMark or
            UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    public async ValueTask<CorpusPassageResponse> ReadAsync(CorpusReadRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ContextCharacters is < 0 or > 4096)
            throw new NativeOperationException("invalid-request");
        var binding = evidenceCodec.Decode(request.EvidenceRef);
        var context = await reader.ReadAsync(binding, request.ContextCharacters, token).ConfigureAwait(false)
            ?? throw new NativeOperationException("evidence-stale");
        var candidate = context.Candidate;
        var citedLocalStart = binding.CitedStart - candidate.StartOffset;
        if (candidate.Length != candidate.Content.Length || candidate.Length is < 1 or > 2048 ||
            !PassageIntegrityVerifier.Shared.MatchesBody(candidate, binding.ChunkHash) ||
            citedLocalStart < 0 || citedLocalStart + binding.CitedLength > candidate.Length ||
            binding.CitedStart < context.StartOffset ||
            binding.CitedStart + binding.CitedLength > context.StartOffset + context.Text.Length ||
            !string.Equals(candidate.Content.Substring(citedLocalStart, binding.CitedLength),
                context.Text.Substring(binding.CitedStart - context.StartOffset, binding.CitedLength),
                StringComparison.Ordinal))
            throw new NativeOperationException("evidence-stale");

        var source = disclosure.Evaluate(candidate.SourceIdentity, LocalDisclosureKind.CorpusMetadata);
        var title = disclosure.Evaluate(Path.GetFileName(candidate.SourceIdentity), LocalDisclosureKind.CorpusMetadata);
        var text = disclosure.EvaluateCode(context.Text, LocalDisclosureKind.RetainedDetail, context.TextProof);
        var surroundingWithheld = context.DisclosureText is null ||
            disclosure.EvaluateCodeGuard(context.DisclosureText, LocalDisclosureKind.RetainedDetail,
                context.GuardProof, context.StartOffset, context.Text.Length).Withheld ||
            !NativeV1EnvelopeProtector.CanDiscloseResult(JsonSerializer.SerializeToElement(context.DisclosureText));
        if (source.Withheld || title.Withheld || text.Withheld || surroundingWithheld)
            throw new NativeOperationException("content-withheld");
        var citation = CorpusCitationMapper.Map(context.DocumentMetadataJson,
            context.StartOffset, context.Text.Length, candidate.SourceIdentity);
        var response = new CorpusPassageResponse(
            request.EvidenceRef, source.Value!, candidate.RootId,
            candidate.OwnerSourceRevisionId, candidate.PipelineRecordId,
            candidate.PipelineRecordRevision, title.Value!, candidate.ChunkId,
            candidate.ChunkHash, binding.CitedStart, binding.CitedLength,
            context.StartOffset, context.Text.Length, text.Value!,
            context.ContextBounded, citation.Locations,
            candidate.OriginKind == 3 ? "metadata" : citation.ExtractionMethod,
            citation.Warnings);
        if (!NativeV1EnvelopeProtector.CanDiscloseResult(JsonSerializer.SerializeToElement(response)))
            throw new NativeOperationException("content-withheld");
        return response;
    }
}
