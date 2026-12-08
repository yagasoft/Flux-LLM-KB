using FluxKnowledge.Application.Indexing;
using FluxKnowledge.Application.Visibility;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using FluxKnowledge.Infrastructure.SqlServer.Search;
using Microsoft.EntityFrameworkCore;

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence;

public sealed partial class SqlSourceWorkRecovery
{
    private const int CanonicalCheckpointPageSize = 128;
    private const int MaximumCheckpointChunks = 65_536;
    private const int MaximumCheckpointDisclosureSpans = 256_000;
    private const int MaximumCoherentPassageLength = 1024;

    private sealed record VerifiedCanonicalChunks(string PolicyFingerprint, IReadOnlyList<CanonicalCheckpointChunk> Chunks,
        CodeDisclosureProof? DisclosureProof);
    private readonly record struct CanonicalCheckpointChunk(int StartOffset, int Length, string ContentHash);

    private async Task<VerifiedCanonicalChunks?> ReadVerifiedCanonicalChunksAsync(FluxKnowledgeDbContext db,
        SourceRevisionEntity input, ArtifactEntity canonical, CancellationToken token)
    {
        var policy = canonical.ContentType switch
        {
            "text/plain; charset=utf-8; canonical-chunks=v1" => string.Empty,
            "text/plain; charset=utf-8; coherent-passages=v1" => passageBuilder?.PolicyFingerprint,
            _ => null
        };
        if (canonical.Stage != (int)PipelineStage.CanonicalIndex || policy is null) return null;

        var coherent = policy.Length != 0;
        var text = canonical.SearchText;
        var chunks = new List<CanonicalCheckpointChunk>();
        var previousStart = -1;
        var coveredEnd = 0;
        var lastOrdinal = int.MinValue;
        var lastChunkId = 0L;
        var rows = db.TextChunks.AsNoTracking().Where(chunk => chunk.ArtifactId == canonical.Id);
        while (true)
        {
            var page = await rows.Where(chunk => chunk.Ordinal > lastOrdinal || chunk.Ordinal == lastOrdinal && chunk.Id > lastChunkId)
                .OrderBy(chunk => chunk.Ordinal).ThenBy(chunk => chunk.Id).Take(CanonicalCheckpointPageSize)
                .Select(chunk => new
                {
                    chunk.Id, chunk.SourceRevision, chunk.Ordinal, chunk.StartOffset, chunk.Length, chunk.ContentHash,
                    chunk.PassagePolicyFingerprint, chunk.ContextHeader, chunk.SearchInputHash,
                    Content = EF.Functions.DataLength(chunk.Content) <= TextChunker.MaximumChunkLength * sizeof(char)
                        ? chunk.Content : null
                }).ToArrayAsync(token).ConfigureAwait(false);
            if (page.Length == 0) break;
            foreach (var chunk in page)
            {
                if (chunks.Count == MaximumCheckpointChunks || chunk.Ordinal != chunks.Count ||
                    chunk.SourceRevision != canonical.SourceRevision || chunk.PassagePolicyFingerprint != policy ||
                    chunk.ContextHeader.Length != 0 || chunk.Content is null ||
                    chunk.StartOffset <= previousStart || chunk.StartOffset >= text.Length ||
                    chunk.Length < 1 || chunk.Length > text.Length - chunk.StartOffset ||
                    chunk.Content.Length != chunk.Length ||
                    !text.AsSpan(chunk.StartOffset, chunk.Length).SequenceEqual(chunk.Content) ||
                    chunk.ContentHash != CodeDisclosureIntegrity.Hash(chunk.Content) ||
                    chunk.SearchInputHash != chunk.ContentHash) return null;

                var end = chunk.StartOffset + chunk.Length;
                if (end <= coveredEnd || (coherent
                    ? chunk.Length > MaximumCoherentPassageLength || chunk.Content.AsSpan().IsWhiteSpace() ||
                        !IsScalarBoundary(text, chunk.StartOffset) || !IsScalarBoundary(text, end) ||
                        chunk.StartOffset > coveredEnd && !text.AsSpan(coveredEnd, chunk.StartOffset - coveredEnd).IsWhiteSpace()
                    : chunk.StartOffset != coveredEnd || chunk.Length != LegacyChunkLength(text, coveredEnd)))
                    return null;

                chunks.Add(new(chunk.StartOffset, chunk.Length, chunk.ContentHash));
                previousStart = chunk.StartOffset;
                coveredEnd = end;
            }
            lastOrdinal = page[^1].Ordinal;
            lastChunkId = page[^1].Id;
        }

        // Coherent passages may omit blank separators and whole blank pages.
        // Otherwise any uncovered text means the persisted result is incomplete.
        if (coveredEnd != text.Length && (!coherent || !text.AsSpan(coveredEnd).IsWhiteSpace())) return null;

        var proofRow = await db.CanonicalCodeDisclosureProofs.AsNoTracking()
            .SingleOrDefaultAsync(row => row.ArtifactId == canonical.Id && row.Fingerprint == CodeDisclosureIntegrity.Fingerprint,
                token).ConfigureAwait(false);
        if (proofRow is null) return new(policy, chunks, null);
        if (!input.Extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) ||
            proofRow.SpanCount < 0 || proofRow.SpanCount > MaximumCheckpointDisclosureSpans ||
            proofRow.SpanCount > 2L * text.Length) return null;
        var spans = await db.CanonicalCodeDisclosureSpans.AsNoTracking()
            .Where(span => span.ArtifactId == canonical.Id && span.Fingerprint == proofRow.Fingerprint)
            .OrderBy(span => span.Start).ThenBy(span => span.End).ThenBy(span => span.Kind).Take(proofRow.SpanCount + 1)
            .Select(span => new CodeDisclosureSpan(span.Start, span.End, (CodeDisclosureSpanKind)span.Kind, span.Checksum))
            .ToArrayAsync(token).ConfigureAwait(false);
        if (spans.Length != proofRow.SpanCount || spans.Any(span => span.Start < 0 || span.End <= span.Start || span.End > text.Length))
            return null;
        var proof = new CodeDisclosureProof(canonical.Id, proofRow.CanonicalHash, proofRow.CanonicalLength, proofRow.Fingerprint,
            (CodeDisclosureProofState)proofRow.State, spans, proofRow.Checksum);
        try
        {
            SqlCodeDisclosureProofStore.Validate(proof, canonical.Id, canonical.ContentHash, text.Length, text);
        }
        catch (InvalidOperationException exception) when (exception.Message == "code-disclosure-proof-invalid")
        {
            return null;
        }
        return new(policy, chunks, proof);
    }

    private static int LegacyChunkLength(string text, int start)
    {
        var end = start + Math.Min(TextChunker.MaximumChunkLength, text.Length - start);
        return end - start - (IsScalarBoundary(text, end) ? 0 : 1);
    }

    private static bool IsScalarBoundary(string text, int offset) =>
        offset == 0 || offset == text.Length || !char.IsHighSurrogate(text[offset - 1]) || !char.IsLowSurrogate(text[offset]);

    private static void CopyVerifiedCanonicalChunks(FluxKnowledgeDbContext db, VerifiedCanonicalChunks verified,
        ArtifactEntity adopted, DateTimeOffset now)
    {
        for (var ordinal = 0; ordinal < verified.Chunks.Count; ordinal++)
        {
            var row = verified.Chunks[ordinal];
            var chunk = new TextChunkEntity
            {
                ArtifactId = adopted.Id,
                SourceRevision = adopted.SourceRevision,
                Ordinal = ordinal,
                StartOffset = row.StartOffset,
                Length = row.Length,
                Content = adopted.SearchText.Substring(row.StartOffset, row.Length),
                ContentHash = row.ContentHash,
                PassagePolicyFingerprint = verified.PolicyFingerprint,
                SearchInputHash = row.ContentHash
            };
            // Window decisions are rebuildable. Bind them directly to the new chunk IDs and revision.
            chunk.WindowEligibility = CanonicalWindowEligibility.Bind(chunk, adopted, now);
            db.TextChunks.Add(chunk);
        }

        if (verified.DisclosureProof is not { } proof) return;
        var spans = proof.Spans.Select(span => span with
        {
            Checksum = CodeDisclosureIntegrity.SpanChecksum(adopted.Id, adopted.ContentHash, proof.Fingerprint,
                span.Start, span.End, span.Kind)
        }).ToArray();
        SqlCodeDisclosureProofStore.Append(db, proof with
        {
            ArtifactId = adopted.Id,
            Spans = spans,
            Checksum = CodeDisclosureIntegrity.ProofChecksum(adopted.Id, adopted.ContentHash, proof.Fingerprint,
                proof.State, proof.CanonicalLength, spans)
        });
    }
}
