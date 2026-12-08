using FluxKnowledge.Application.Indexing;
using FluxKnowledge.Domain.Pipeline;
using Microsoft.EntityFrameworkCore;

namespace FluxKnowledge.Infrastructure.SqlServer.Persistence;

public sealed partial class SqlSourceDeletionStore
{
    private static async Task<Guid[]> ReadProvenLegacyArtifactDraftIdsAsync(FluxKnowledgeDbContext context,
        IQueryable<Guid> recordIds, CancellationToken cancellationToken)
    {
        var references = await (from artifact in context.Artifacts
            join record in context.PipelineRecords on artifact.PipelineRecordId equals record.Id
            where recordIds.Contains(record.Id) && artifact.SourceRevision == record.Revision &&
                artifact.Stage == (int)PipelineStage.Embed && artifact.ContentType == EmbedDraftDefaults.ArtifactContentType
            select new { artifact.PipelineRecordId, artifact.SearchText }).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        var referencedBy = references
            .Select(reference => (DraftId: Guid.TryParse(reference.SearchText, out var id) ? id : Guid.Empty, reference.PipelineRecordId))
            .Where(reference => reference.DraftId != Guid.Empty)
            .ToLookup(reference => reference.DraftId, reference => reference.PipelineRecordId);
        if (referencedBy.Count == 0) return [];

        // A recorded job is already an independent ownership arm. An artifact
        // may corroborate a legacy draft only if its exact record owns the
        // draft's vectors, or the verified completed receipt for an empty draft.
        // Read all origins across roots so ambiguity cannot hide in the filter.
        var draftIds = referencedBy.Select(reference => reference.Key).ToArray();
        var drafts = context.IndexGenerations.Where(draft => draftIds.Contains(draft.Id) &&
            draft.FormatVersion == 1 && draft.EmbeddingJobId == null);
        var vectorOrigins = await (from draft in drafts
            join vector in context.Vectors on draft.Id equals vector.IndexGenerationId
            join chunk in context.TextChunks on vector.TextChunkId equals chunk.Id
            join artifact in context.Artifacts on chunk.ArtifactId equals artifact.Id
            select new { DraftId = draft.Id, RecordId = artifact.PipelineRecordId }).Distinct()
            .ToArrayAsync(cancellationToken).ConfigureAwait(false);
        var nonEmptyIds = vectorOrigins.Select(origin => origin.DraftId).Distinct().ToArray();
        var emptyOrigins = await SqlPipelineStore.EmptyDraftOrigins(context, drafts.Where(draft => !nonEmptyIds.Contains(draft.Id)))
            .ToArrayAsync(cancellationToken).ConfigureAwait(false);

        return vectorOrigins.Select(origin => (origin.DraftId, origin.RecordId))
            .Concat(emptyOrigins.Select(origin => (origin.DraftId, origin.RecordId)))
            .GroupBy(origin => origin.DraftId)
            .Where(origins => origins.Take(2).Count() == 1 && referencedBy[origins.Key].Contains(origins.First().RecordId))
            .Select(origins => origins.Key).ToArray();
    }
}
