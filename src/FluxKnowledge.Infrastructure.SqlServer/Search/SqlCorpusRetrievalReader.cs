using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.CompilerServices;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Domain.Pipeline;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FluxKnowledge.Infrastructure.SqlServer.Search;

/// <summary>Reads bounded canonical chunks from completed, currently eligible publications.</summary>
public sealed partial class SqlCorpusRetrievalReader(IDbContextFactory<FluxKnowledgeDbContext> contextFactory,
    CorpusAnnBindingCache? bindingCache = null, string eligibilityRuleVersion = CanonicalWindowEligibility.RuleVersion,
    ICorpusAnnPreparationSignal? preparationSignal = null, ITextChunkWindowBackfillSignal? windowBackfillSignal = null,
    IDeploymentValidationHold? deploymentHold = null)
    : ICorpusRetrievalReader, IHybridPassageCandidateReader, ICorpusAnnScopeSelection, ICorpusAnnBindingPreparation
{
    private const int CandidateBudget = 100;
    private readonly CorpusAnnBindingCache _bindingCache = bindingCache ?? new();
    private string EligibilityRuleVersion => eligibilityRuleVersion;

    public async ValueTask<CorpusLexicalReadiness> GetLexicalReadinessAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await EnsureServingAsync(context, cancellationToken).ConfigureAwait(false);
        var state = await context.Database.SqlQuery<FullTextStateRow>(
            $"""
             SELECT CAST(CASE WHEN EXISTS (
                 SELECT 1 FROM sys.fulltext_index_columns
                 WHERE [object_id] = OBJECT_ID(N'[dbo].[TextChunks]')
                     AND [column_id] = COLUMNPROPERTY(OBJECT_ID(N'[dbo].[TextChunks]'), N'SearchText', 'ColumnId'))
                 THEN 1 ELSE 0 END AS int) AS [IndexPresent],
                 CAST(CASE WHEN FULLTEXTCATALOGPROPERTY(N'FluxKnowledge', N'PopulateStatus') = 0
                     AND TRY_CONVERT(int, OBJECTPROPERTYEX(OBJECT_ID(N'[dbo].[TextChunks]'), N'TableFulltextPopulateStatus')) = 0
                     AND TRY_CONVERT(int, OBJECTPROPERTYEX(OBJECT_ID(N'[dbo].[TextChunks]'), N'TableFulltextPendingChanges')) = 0
                     THEN 1 ELSE 0 END AS int) AS [PopulationComplete]
             """)
            .SingleAsync(cancellationToken).ConfigureAwait(false);
        return new CorpusLexicalReadiness(state.IndexPresent == 1, state.PopulationComplete == 1);
    }

    public async ValueTask<IReadOnlyList<string>> GetLexicalTermsAsync(
        string query, CancellationToken cancellationToken)
    {
        // Parse the same English FREETEXT expansion used by the chunk index.
        // Sanitising to words makes the parser expression data, never caller syntax.
        var words = new StringBuilder(query.Length);
        foreach (var character in query)
            words.Append(char.IsLetterOrDigit(character) ? character : ' ');
        var normalised = string.Join(' ', words.ToString().Split(' ',
            StringSplitOptions.RemoveEmptyEntries));
        if (normalised.Length == 0) return [];
        var parserQuery = $"FORMSOF(FREETEXT, \"{normalised}\")";
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await context.Database.SqlQuery<string>(
                $"""
                 SELECT DISTINCT TOP (512) CAST([display_term] AS nvarchar(4000)) AS [Value]
                 FROM sys.dm_fts_parser({parserQuery}, 1033, 0, 0)
                 WHERE [special_term] = N'Exact Match'
                   AND [display_term] <> N''
                 ORDER BY [Value]
                 """)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<ResolvedCorpusScope?> ResolveScopeAsync(
        string kind, Guid? rootId, string? cwd, CancellationToken cancellationToken)
    {
        if (kind == "all" && rootId is null && cwd is null)
            return new ResolvedCorpusScope("all", [], null);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (kind == "root" && rootId.HasValue && cwd is null)
        {
            var exists = await context.SourceRootConfigurations.AsNoTracking().AnyAsync(
                root => root.Id == rootId.Value && root.State != (int)SourceRootState.Deleting,
                cancellationToken).ConfigureAwait(false);
            return exists ? new ResolvedCorpusScope("root", [rootId.Value], null) : null;
        }

        if (kind != "workspace" || rootId.HasValue || !TryCanonicalWorkspaceSearchCwd(cwd, out var canonicalCwd))
            return null;

        var roots = await context.SourceRootConfigurations.AsNoTracking()
            .Where(root => root.State != (int)SourceRootState.Deleting)
            .Select(root => new { root.Id, root.CanonicalPath })
            .ToArrayAsync(cancellationToken).ConfigureAwait(false);
        var ids = roots
            .Where(root => IsContained(canonicalCwd, root.CanonicalPath) ||
                           IsContained(root.CanonicalPath, canonicalCwd))
            .Select(root => root.Id).Order().ToArray();
        return ids.Length == 0 ? null : new ResolvedCorpusScope("workspace", ids, canonicalCwd);
    }

    public async ValueTask<IReadOnlyList<EligiblePassageCandidate>> SearchAsync(
        string query, ResolvedCorpusScope scope, int limit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentNullException.ThrowIfNull(scope);
        if (limit is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(limit));
        return await SearchCoreAsync(query, scope, CandidateBudget, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<IReadOnlyList<EligiblePassageCandidate>> ReadLexicalCandidatesAsync(
        string query, ResolvedCorpusScope scope, CancellationToken cancellationToken) =>
        SearchCoreAsync(query, scope, 100, cancellationToken);

    public ValueTask<IReadOnlyList<EligiblePassageCandidate>> ReadLiteralCandidatesAsync(
        string query, ResolvedCorpusScope scope, CancellationToken cancellationToken) =>
        SearchCoreAsync(query, scope, 100, cancellationToken, literal: true);

    private async ValueTask<IReadOnlyList<EligiblePassageCandidate>> SearchCoreAsync(
        string query, ResolvedCorpusScope scope, int budget, CancellationToken cancellationToken, bool literal = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentNullException.ThrowIfNull(scope);
        if (query.Length > 2048) throw new ArgumentOutOfRangeException(nameof(query));
        if (scope.Kind is not ("all" or "root" or "workspace")) throw new ArgumentException("Unknown scope.", nameof(scope));

        var rootIdsJson = JsonSerializer.Serialize(scope.RootIds);
        var scopeKind = scope.Kind;
        var cwd = scope.CanonicalCwd ?? string.Empty;
        var cwdPrefix = cwd.EndsWith('\\') ? cwd : cwd + '\\';
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await EnsureServingAsync(context, cancellationToken).ConfigureAwait(false);
        FormattableString selection = $"""
                 SET NOCOUNT ON;
                 DECLARE @query nvarchar(2048) = {query};
                 DECLARE @budget int = {budget};
                 -- One read-only batch: retry starts by discarding any session-local partial work.
                 DROP TABLE IF EXISTS #corpusScope;
                 DROP TABLE IF EXISTS #corpusFullText;
                 DROP TABLE IF EXISTS #corpusChosen;
                 DROP TABLE IF EXISTS #corpusChunks;
                 SELECT DISTINCT [artifact].[Id] AS [ArtifactId], [artifact].[SourceRevision]
                 INTO #corpusScope
                 FROM [Artifacts] AS [artifact]
                 INNER JOIN [PipelineRecords] AS [record] ON [record].[Id] = [artifact].[PipelineRecordId]
                 CROSS APPLY (SELECT TOP (1) [canonicalChunk].[SourceRevision]
                     FROM [TextChunks] AS [canonicalChunk]
                     WHERE [canonicalChunk].[ArtifactId] = [artifact].[Id]
                       AND [canonicalChunk].[SourceRevision] = [artifact].[SourceRevision]) AS [chunk]
                 /*publication-bindings*/
                 WHERE /*publication-eligibility*/
                   AND ({scopeKind} = N'all' OR COALESCE([owner].[SourceRootId], [retained].[SourceRootId]) IN (
                       SELECT [Id] FROM OPENJSON({rootIdsJson}) WITH ([Id] uniqueidentifier '$')))
                   AND ({scopeKind} <> N'workspace' OR
                       (CASE WHEN [publication].[OwnerSourceRevisionId] IS NOT NULL THEN [owner].[CanonicalPath] ELSE [retained].[CanonicalPath] END COLLATE Latin1_General_100_CI_AS = {cwd} OR
                        LEFT(CASE WHEN [publication].[OwnerSourceRevisionId] IS NOT NULL THEN [owner].[CanonicalPath] ELSE [retained].[CanonicalPath] END, LEN({cwdPrefix})) COLLATE Latin1_General_100_CI_AS = {cwdPrefix}));
                 CREATE UNIQUE CLUSTERED INDEX [IX_scope] ON #corpusScope ([ArtifactId], [SourceRevision]);
                 CREATE TABLE #corpusChosen ([ChunkId] bigint NOT NULL PRIMARY KEY, [FullTextRank] int NULL);
                 /*candidate-key-selection*/
                 SELECT TOP ({budget})
                     [chunk].[Id] AS [ChunkId], [chunk].[Ordinal] AS [Ordinal], [chunk].[Content] AS [Content],
                     [requested].[FullTextRank] AS [FullTextRank],
                     [chunk].[ContentHash] AS [ChunkHash], [state].[CorpusEpoch] AS [CorpusEpoch],
                     [chunk].[ContextHeader] AS [ContextHeader],
                     [chunk].[PassagePolicyFingerprint] AS [PassagePolicyFingerprint],
                     [chunk].[SearchInputHash] AS [SearchInputHash],
                     [chunk].[StartOffset] AS [StartOffset], [chunk].[Length] AS [Length],
                     [artifact].[Id] AS [ArtifactId], [artifact].[ContentHash] AS [ArtifactHash],
                     CAST(NULL AS nvarchar(max)) AS [DocumentMetadataJson],
                     [record].[Id] AS [PipelineRecordId],
                     [record].[Revision] AS [PipelineRecordRevision],
                     COALESCE([owner].[Id], [retained].[Id]) AS [OwnerSourceRevisionId],
                     COALESCE([owner].[SourceRootId], [retained].[SourceRootId]) AS [RootId],
                     COALESCE([retained].[OriginKind], 0) AS [OriginKind],
                     CASE WHEN [publication].[OwnerSourceRevisionId] IS NOT NULL THEN [owner].[CanonicalPath]
                          WHEN [retained].[Id] IS NOT NULL THEN [retained].[CanonicalPath]
                          ELSE [source].[StableKey] COLLATE Latin1_General_100_BIN2 END AS [SourceIdentity]
                 FROM #corpusChosen AS [requested]
                 INNER JOIN [TextChunks] AS [chunk] WITH (FORCESEEK) ON [chunk].[Id] = [requested].[ChunkId]
                 INNER JOIN [IndexState] AS [state] ON [state].[Id] = 1
                 INNER JOIN [Artifacts] AS [artifact]
                   ON [chunk].[ArtifactId] = [artifact].[Id]
                  AND [chunk].[SourceRevision] = [artifact].[SourceRevision]
                 INNER JOIN [PipelineRecords] AS [record]
                   ON [artifact].[PipelineRecordId] = [record].[Id]
                  AND [artifact].[SourceRevision] = [record].[Revision]
                 INNER JOIN [SourceIdentities] AS [source]
                   ON [record].[SourceIdentityId] = [source].[Id]
                 /*publication-bindings*/
                 WHERE [record].[IsDeleted] = 0
                   AND /*publication-eligibility*/
                   AND [chunk].[Length] > 0 AND [chunk].[Length] <= 2048
                   AND ({scopeKind} = N'all' OR COALESCE([owner].[SourceRootId], [retained].[SourceRootId]) IN (
                        SELECT [scopeRoot].[Id] FROM OPENJSON({rootIdsJson})
                        WITH ([Id] uniqueidentifier '$') AS [scopeRoot]))
                   AND ({scopeKind} <> N'workspace' OR
                        (CASE WHEN [publication].[OwnerSourceRevisionId] IS NOT NULL THEN [owner].[CanonicalPath]
                              ELSE [retained].[CanonicalPath] END COLLATE Latin1_General_100_CI_AS = {cwd} OR
                         LEFT(CASE WHEN [publication].[OwnerSourceRevisionId] IS NOT NULL THEN [owner].[CanonicalPath]
                                   ELSE [retained].[CanonicalPath] END, LEN({cwdPrefix})) COLLATE Latin1_General_100_CI_AS = {cwdPrefix}))
                 ORDER BY /*candidate-order*/
                 OPTION (LOOP JOIN, FORCE ORDER, MAXDOP 1);
                 DROP TABLE #corpusChosen;
                 DROP TABLE IF EXISTS #corpusFullText;
                 DROP TABLE #corpusScope;
                 DROP TABLE IF EXISTS #corpusChunks;
                 """;
        // Only application-owned SQL fragments are composed. Every request value
        // remains a parameter, including the unnormalised literal query.
        var command = FormattableStringFactory.Create(selection.Format
            .Replace("/*candidate-key-selection*/", literal ? LiteralKeySelection : KeywordKeySelection, StringComparison.Ordinal)
            .Replace("/*candidate-order*/", literal ? "[requested].[ChunkId]" : "[requested].[FullTextRank] DESC, [requested].[ChunkId]", StringComparison.Ordinal),
            selection.GetArguments());
        var rows = await context.Database.SqlQuery<CandidateRow>(SqlPublishedPassageSelection.Bind(command))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var candidates = rows.Select(static row => new EligiblePassageCandidate(
            row.RootId, row.OwnerSourceRevisionId, row.PipelineRecordId,
            row.PipelineRecordRevision, row.ArtifactId, row.ArtifactHash,
            row.ChunkId, row.ChunkHash, row.StartOffset, row.Length,
            row.Content, row.SourceIdentity, row.FullTextRank, row.OriginKind,
            row.CorpusEpoch, row.ContextHeader, row.PassagePolicyFingerprint, row.SearchInputHash)).ToArray();
        return await AttachProofsAsync(context, candidates, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<EligibleContext?> ReadAsync(
        CorpusEvidenceBinding binding, int contextCharacters, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (contextCharacters is < 0 or > 4096) throw new ArgumentOutOfRangeException(nameof(contextCharacters));
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await EnsureServingAsync(context, cancellationToken).ConfigureAwait(false);
        var rows = await context.Database.SqlQuery<CandidateRow>(SqlPublishedPassageSelection.Bind(
                $"""
                 SELECT TOP (1)
                     [chunk].[Id] AS [ChunkId], [chunk].[Ordinal] AS [Ordinal], [chunk].[Content] AS [Content],
                     0 AS [FullTextRank],
                     [chunk].[ContentHash] AS [ChunkHash], [state].[CorpusEpoch] AS [CorpusEpoch],
                     [chunk].[ContextHeader] AS [ContextHeader],
                     [chunk].[PassagePolicyFingerprint] AS [PassagePolicyFingerprint],
                     [chunk].[SearchInputHash] AS [SearchInputHash],
                     [chunk].[StartOffset] AS [StartOffset], [chunk].[Length] AS [Length],
                     [artifact].[Id] AS [ArtifactId], [artifact].[ContentHash] AS [ArtifactHash],
                     [artifact].[DocumentMetadataJson] AS [DocumentMetadataJson],
                     [record].[Id] AS [PipelineRecordId],
                     [record].[Revision] AS [PipelineRecordRevision],
                     COALESCE([owner].[Id], [retained].[Id]) AS [OwnerSourceRevisionId],
                     COALESCE([owner].[SourceRootId], [retained].[SourceRootId]) AS [RootId],
                     COALESCE([retained].[OriginKind], 0) AS [OriginKind],
                     CASE WHEN [publication].[OwnerSourceRevisionId] IS NOT NULL THEN [owner].[CanonicalPath]
                          WHEN [retained].[Id] IS NOT NULL THEN [retained].[CanonicalPath]
                          ELSE [source].[StableKey] COLLATE Latin1_General_100_BIN2 END AS [SourceIdentity]
                 FROM [TextChunks] AS [chunk]
                 INNER JOIN [IndexState] AS [state] ON [state].[Id] = 1
                 INNER JOIN [Artifacts] AS [artifact]
                   ON [chunk].[ArtifactId] = [artifact].[Id]
                  AND [chunk].[SourceRevision] = [artifact].[SourceRevision]
                 INNER JOIN [PipelineRecords] AS [record] WITH (FORCESEEK)
                   ON [artifact].[PipelineRecordId] = [record].[Id]
                  AND [artifact].[SourceRevision] = [record].[Revision]
                 INNER JOIN [SourceIdentities] AS [source]
                   ON [record].[SourceIdentityId] = [source].[Id]
                 /*publication-bindings*/
                 WHERE [chunk].[Id] = {binding.ChunkId}
                   AND [state].[CorpusEpoch] = {binding.CorpusEpoch}
                   AND [record].[IsDeleted] = 0
                   AND /*publication-eligibility*/
                   AND [chunk].[Length] > 0 AND [chunk].[Length] <= 2048
                 """))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var row = rows.SingleOrDefault();
        if (row is null || row.RootId != binding.RootId ||
            row.OwnerSourceRevisionId != binding.OwnerSourceRevisionId ||
            row.PipelineRecordId != binding.PipelineRecordId ||
            row.PipelineRecordRevision != binding.PipelineRecordRevision ||
            row.ArtifactId != binding.ArtifactId || row.ArtifactHash != binding.ArtifactHash ||
            row.ChunkHash != binding.ChunkHash ||
            Hash(row.SourceIdentity) != binding.SourceIdentityHash ||
            binding.CitedStart < row.StartOffset ||
            (long)binding.CitedStart + binding.CitedLength > (long)row.StartOffset + row.Length)
            return null;

        // Slice canonical text directly: passage overlap and ordinals do not describe
        // how neighbouring bodies concatenate. Never hydrate an entire artifact.
        const int scanLimit = 16 * 1024;
        // Near document end all requested context may shift before the citation.
        // Reserve that full amount plus guard/line headroom within the same 16 Ki read.
        var windowStart = Math.Max(0, binding.CitedStart - contextCharacters - scanLimit / 4);
        var canonical = await context.Database.SqlQuery<CanonicalWindowRow>(
                $"""
                 SELECT CAST(DATALENGTH([SearchText]) / 2 AS int) AS [CanonicalLength],
                        SUBSTRING([SearchText] COLLATE Latin1_General_100_BIN2,
                                  {windowStart + 1}, {scanLimit}) AS [Text]
                 FROM [Artifacts]
                 WHERE [Id] = {row.ArtifactId} AND [SourceRevision] = {row.PipelineRecordRevision}
                   AND [ContentHash] = {row.ArtifactHash}
                 """)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (canonical?.Text is null || row.Length != row.Content.Length || Hash(row.Content) != row.ChunkHash ||
            row.StartOffset < windowStart ||
            (long)row.StartOffset + row.Length > (long)windowStart + canonical.Text.Length ||
            !canonical.Text.AsSpan(row.StartOffset - windowStart, row.Length).SequenceEqual(row.Content.AsSpan()))
            return null;
        var joined = canonical.Text;
        var joinedStart = windowStart;
        var citationEnd = binding.CitedStart + binding.CitedLength;
        var desiredBefore = Math.Min(contextCharacters / 2, binding.CitedStart - joinedStart);
        var desiredAfter = Math.Min(contextCharacters - desiredBefore,
            joinedStart + joined.Length - citationEnd);
        desiredBefore = Math.Min(contextCharacters - desiredAfter, binding.CitedStart - joinedStart);
        var start = binding.CitedStart - desiredBefore;
        var end = citationEnd + desiredAfter;
        if (start > joinedStart && char.IsLowSurrogate(joined[start - joinedStart])) start++;
        if (end < joinedStart + joined.Length && end > start && char.IsHighSurrogate(joined[end - joinedStart - 1])) end--;
        var candidate = new EligiblePassageCandidate(row.RootId, row.OwnerSourceRevisionId,
            row.PipelineRecordId, row.PipelineRecordRevision, row.ArtifactId, row.ArtifactHash,
            row.ChunkId, row.ChunkHash, row.StartOffset, row.Length, row.Content,
            row.SourceIdentity, 0, row.OriginKind, row.CorpusEpoch, row.ContextHeader,
            row.PassagePolicyFingerprint, row.SearchInputHash);
        var disclosureText = BuildDisclosureWindow(joined, joinedStart, start, end,
            joinedStart == 0,
            joinedStart + joined.Length == canonical.CanonicalLength, out var guardStart);
        var proofRequests = new List<ProofRequest>
        {
            new(row.ArtifactId, row.ArtifactHash, row.StartOffset, row.Length),
            new(row.ArtifactId, row.ArtifactHash, start, end - start)
        };
        if (disclosureText is not null)
            proofRequests.Add(new(row.ArtifactId, row.ArtifactHash, guardStart, disclosureText.Length));
        var proofs = await ReadProofWindowsAsync(context, proofRequests, cancellationToken).ConfigureAwait(false);
        candidate = candidate with { DisclosureProof = proofs[0] };
        return new EligibleContext(candidate, start, joined.Substring(start - joinedStart, end - start),
            end - start - binding.CitedLength < contextCharacters, row.DocumentMetadataJson, disclosureText,
            proofs[1], disclosureText is null ? null : proofs[2]);
    }

    internal static string? BuildDisclosureWindow(
        string joined, int joinedStart, int start, int end,
        bool hasDocumentStart, bool hasDocumentEnd, out int guardStart)
    {
        // The detector accepts at most 16 Ki UTF-16 units. A fixed halo alone
        // can start inside a long credential value, hiding its assignment label.
        // Scan complete surrounding lines instead; if a line boundary is not
        // available within the retained-read/detector budget, fail closed.
        const int halo = 2048;
        const int scanLimit = 16 * 1024;
        var first = Math.Max(0, start - joinedStart - halo);
        var last = Math.Min(joined.Length, end - joinedStart + halo);
        while (first > 0 && joined[first - 1] is not ('\r' or '\n')) first--;
        while (last < joined.Length && joined[last] is not ('\r' or '\n')) last++;
        if (last < joined.Length) last++;
        guardStart = joinedStart + first;
        if (last - first > scanLimit ||
            first == 0 && !hasDocumentStart ||
            last == joined.Length && !hasDocumentEnd)
            return null;
        return joined.Substring(first, last - first);
    }

    private sealed class CanonicalWindowRow
    {
        public int CanonicalLength { get; init; }
        public string? Text { get; init; }
    }

    private sealed class CandidateRow
    {
        public Guid CorpusEpoch { get; init; }
        public string ContextHeader { get; init; } = string.Empty;
        public string PassagePolicyFingerprint { get; init; } = string.Empty;
        public string SearchInputHash { get; init; } = string.Empty;
        public Guid? RootId { get; init; }
        public int OriginKind { get; init; }
        public Guid? OwnerSourceRevisionId { get; init; }
        public Guid PipelineRecordId { get; init; }
        public long PipelineRecordRevision { get; init; }
        public Guid ArtifactId { get; init; }
        public string? DocumentMetadataJson { get; init; }
        public string ArtifactHash { get; init; } = string.Empty;
        public long ChunkId { get; init; }
        public int Ordinal { get; init; }
        public int FullTextRank { get; init; }
        public string ChunkHash { get; init; } = string.Empty;
        public int StartOffset { get; init; }
        public int Length { get; init; }
        public string Content { get; init; } = string.Empty;
        public string SourceIdentity { get; init; } = string.Empty;
    }

    private sealed class FullTextStateRow
    {
        public int IndexPresent { get; init; }
        public int PopulationComplete { get; init; }
    }

    private static string Hash(string value) => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static bool TryCanonicalWorkspaceSearchCwd(string? cwd, out string canonical)
    {
        if (!TryCanonicalCwd(cwd?.Replace('/', '\\'), out canonical))
            return false;

        var relativePath = canonical[3..];
        return !relativePath.Contains(':') && !relativePath.Any(char.IsControl) &&
            !relativePath.Split('\\').Any(IsInvalidWindowsDirectoryComponent);
    }

    internal static bool IsInvalidWindowsDirectoryComponent(string component)
    {
        if (component.EndsWith(' ') || component.EndsWith('.')) return true;
        var stem = component.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                                 stem.StartsWith("LPT", StringComparison.Ordinal)) &&
             "123456789¹²³".Contains(stem[^1]));
    }

    internal static bool TryCanonicalCwd(string? cwd, out string canonical)
    {
        canonical = string.Empty;
        if (string.IsNullOrWhiteSpace(cwd) || cwd.Length > 2048 ||
            cwd.Length < 3 || !char.IsAsciiLetter(cwd[0]) || cwd[1] != ':' || cwd[2] != '\\' ||
            cwd.Contains('/') || cwd.IndexOfAny(['*', '?', '"', '<', '>', '|']) >= 0)
            return false;

        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
            if (!string.Equals(full, cwd, StringComparison.OrdinalIgnoreCase)) return false;
            canonical = full;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static bool IsContained(string root, string path)
    {
        var basePath = Path.TrimEndingDirectorySeparator(root);
        return string.Equals(basePath, path, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(basePath.EndsWith('\\') ? basePath : basePath + '\\',
                   StringComparison.OrdinalIgnoreCase);
    }
}
