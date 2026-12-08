using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Application.Sources;

namespace FluxKnowledge.Application.Ports;

public interface IRetainedProcessorBranchStore
{
    /// <summary>
    /// Reports whether the applied SQL schema and immutable C# completion writer
    /// contract are both present. A false result is an inert startup state.
    /// </summary>
    ValueTask<bool> IsRetainedCsharpCodeWriterReadyAsync(
        CancellationToken cancellationToken) => ValueTask.FromResult(false);

    /// <summary>Claims only durable C# CodeParsing branches and materialises the persisted attempt identity.</summary>
    ValueTask<IReadOnlyList<RetainedCsharpCodeClaim>> ClaimCsharpCodeAsync(
        string leaseOwner,
        int maximumCount,
        string processorFingerprint,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyList<RetainedCsharpCodeClaim>>([]);

    /// <summary>Receipt-first serialisable C# completion writer; never creates generic retained members.</summary>
    ValueTask<RetainedCsharpCodeCompletionWriteResult> CompleteRetainedCsharpCodeAsync(
        RetainedCsharpCodeClaim claim,
        RetainedCsharpCodeCompletion completion,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    /// <summary>Writes or replays one local triage receipt; the operation identity is resolved before the action head.</summary>
    ValueTask<OperatorActionIgnoreReceipt> SetOperatorActionIgnoreAsync(
        OperatorActionIgnoreCommand command,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    /// <summary>Lists exact current supported OOXML blocked action versions and open non-forceable receipts; never reads source bytes.</summary>
    ValueTask<IReadOnlyList<OoxmlForceActionSummary>> ListForceEligibleOoxmlActionsAsync(
        int maximumCount,
        CancellationToken cancellationToken) => ValueTask.FromResult<IReadOnlyList<OoxmlForceActionSummary>>([]);

    /// <summary>Creates or replays one durable OOXML force receipt; no transport is exposed by this contract.</summary>
    ValueTask<OoxmlForceRequestReceipt> RequestForceAsync(
        OoxmlForceRequestCommand command,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    /// <summary>Creates or replays one exact capability-bound policy override; no transport is exposed by this contract.</summary>
    ValueTask<OoxmlForceRequestReceipt> RequestPolicyOverrideAsync(
        OoxmlForceRequestCommand command,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    /// <summary>Claims requested force work only; normal claims must never consume it.</summary>
    ValueTask<IReadOnlyList<RetainedProcessorClaim>> ClaimForceAsync(
        string leaseOwner,
        int maximumCount,
        string processorFingerprint,
        CancellationToken cancellationToken) => ValueTask.FromResult<IReadOnlyList<RetainedProcessorClaim>>([]);

    /// <summary>Converges durable force requests against SQL Server current UTC without source reads.</summary>
    ValueTask<int> ReconcileForceRequestsAsync(CancellationToken cancellationToken) =>
        ReconcileForceRequestsAsync(ooxmlDescriptorEnabled: true, cancellationToken);

    /// <summary>Uses current activation configuration only to cancel already-durable requests for a disabled descriptor.</summary>
    ValueTask<int> ReconcileForceRequestsAsync(bool ooxmlDescriptorEnabled, CancellationToken cancellationToken) => ValueTask.FromResult(0);

    ValueTask<IReadOnlyList<RetainedProcessorPromotionCandidate>> ReadPromotionCandidatesAsync(
        int maximumCount,
        CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<RetainedProcessorPromotionCandidate>> ReadPromotionCandidatesAsync(
        int maximumCount,
        SourceCapabilityDescriptor capability,
        CancellationToken cancellationToken) => ReadPromotionCandidatesAsync(maximumCount, cancellationToken);

    /// <summary>Suppresses already-emitted decorative Outlook image outputs; historical OCR requires an explicit source root.</summary>
    ValueTask<int> ReconcileOutlookDecorativeImagesAsync(int maximumCount, IRetainedSourceReader retainedReader, CancellationToken cancellationToken, Guid? historicalOcrRootId = null, bool verifyOnly = false,
        IReadOnlyCollection<OutlookDecorativePublicationTarget>? approvedOcrTargets = null) =>
        ValueTask.FromResult(0);

    /// <summary>Lists only known unsupported media extensions; this is not a broad deferred-work selector.</summary>
    ValueTask<IReadOnlyList<RetainedProcessorPromotionCandidate>> ReadRecognisedUnsupportedMediaCandidatesAsync(
        int maximumCount,
        CancellationToken cancellationToken) => ValueTask.FromResult<IReadOnlyList<RetainedProcessorPromotionCandidate>>([]);

    /// <summary>Records a verified non-ZIP signature for this exact immutable retained input.</summary>
    ValueTask RecordZipSignatureMismatchAsync(RetainedProcessorPromotionCandidate candidate,
        CancellationToken cancellationToken) => ValueTask.CompletedTask;

    ValueTask<bool> PromoteAsync(
        RetainedProcessorPromotionCandidate candidate,
        SourceCapabilityDescriptor capability,
        CancellationToken cancellationToken);

    ValueTask<bool> BlockPromotionAsync(
        RetainedProcessorPromotionCandidate candidate,
        string outcomeCode,
        CancellationToken cancellationToken);

    /// <summary>Keeps retained promotion work replay-eligible while recording a transient capability preflight outcome.</summary>
    ValueTask<bool> DeferPromotionAsync(
        RetainedProcessorPromotionCandidate candidate,
        string outcomeCode,
        CancellationToken cancellationToken) => ValueTask.FromResult(false);

    /// <summary>
    /// Returns generic deferred rows which may be safely redesignated as legacy Office
    /// parser-unavailable work. This is intentionally not a runnable capability selector.
    /// </summary>
    ValueTask<IReadOnlyList<RetainedProcessorPromotionCandidate>> ReadLegacyOfficeDesignationCandidatesAsync(
        int maximumCount,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyList<RetainedProcessorPromotionCandidate>>([]);

    /// <summary>Writes the durable legacy-parser-unavailable successor and supersession relation; never creates a branch.</summary>
    ValueTask<bool> DesignateLegacyOfficeAsync(
        RetainedProcessorPromotionCandidate candidate,
        CancellationToken cancellationToken) => ValueTask.FromResult(false);

    ValueTask<IReadOnlyList<RetainedProcessorClaim>> ClaimAsync(
        string leaseOwner,
        int maximumCount,
        CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<RetainedProcessorClaim>> ClaimAsync(
        string leaseOwner,
        int maximumCount,
        string processorFingerprint,
        CancellationToken cancellationToken) => ClaimAsync(leaseOwner, maximumCount, cancellationToken);

    ValueTask<bool> CommitAsync(
        RetainedProcessorClaim claim,
        RetainedProcessorCompletion completion,
        CancellationToken cancellationToken);

    ValueTask<bool> RetryAsync(
        RetainedProcessorClaim claim,
        string outcomeCode,
        CancellationToken cancellationToken);

    ValueTask<bool> FailAsync(
        RetainedProcessorClaim claim,
        RetainedProcessorFailure failure,
        CancellationToken cancellationToken);

    /// <summary>
    /// Creates or replays one exact document processor successor for a retained source revision.
    /// This is deliberately not a source-wide replay selector.
    /// </summary>
    ValueTask<DocumentReprocessRequestResult> RequestDocumentReprocessAsync(
        DocumentReprocessRequest request,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(DocumentReprocessRequestResult.NotEligible);

    /// <summary>
    /// Claims only the named document successor. It must never claim unrelated work.
    /// </summary>
    ValueTask<RetainedProcessorClaim?> ClaimDocumentBranchAsync(
        Guid branchId,
        SourceRevisionId expectedSourceRevisionId,
        string expectedInputSha256,
        string expectedProcessorFingerprint,
        string leaseOwner,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult<RetainedProcessorClaim?>(null);

    /// <summary>
    /// Creates a v2 ZIP successor for one explicitly named v1 terminal branch whose only
    /// fixed condition is an invalid UTF-8 member. The terminal branch is immutable.
    /// </summary>
    ValueTask<ArchiveZipMemberEncodingFailureReconciliationResult> ReconcileArchiveZipMemberNotUtf8Async(
        Guid branchId,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(ArchiveZipMemberEncodingFailureReconciliationResult.NotEligible);
}

public sealed record RetainedProcessorPromotionCandidate(
    Guid LegacyActivityId,
    SourceRevisionId SourceRevisionId,
    string InputSha256,
    string Extension = "")
{
    public long? SourceConfigurationRevision { get; init; }
    public string? OpaqueMediaReason { get; init; }
}

/// <summary>Processor-derived child manifest. Values are opaque and never use a source locator.</summary>
public record RetainedProcessorDerivedChild(
    string MemberFingerprint,
    string SyntheticLocator,
    string StableSourceIdentity,
    string ContentSha256,
    string StoreRelativePath,
    long ByteLength,
    string Classification,
    int OriginKind,
    string Extension,
    ISourceArtifactPublicationLease? PublicationLease = null)
{
    // Compatibility projection for archive regressions; all values remain manifest-derived and opaque.
    public ArchiveMemberIdentity Identity => new(MemberFingerprint, SyntheticLocator, StableSourceIdentity);

    public static RetainedProcessorDerivedChild ArchiveMember(
        SourceRevisionId parentSourceRevisionId,
        ArchiveMemberIdentity identity,
        string contentSha256,
        string storeRelativePath,
        long byteLength,
        string classification,
        ISourceArtifactPublicationLease? publicationLease = null) => new(identity.MemberFingerprint, $"C:\\retained-archive-members\\{parentSourceRevisionId.Value:N}\\{identity.MemberFingerprint}", identity.StableSourceIdentity,
            contentSha256, storeRelativePath, byteLength, classification, OriginKind: 1, Extension: ".txt", PublicationLease: publicationLease);
}

/// <summary>Compatibility constructor for archive callers; new processors use the generic manifest.</summary>
public sealed record RetainedProcessorMember(
    ArchiveMemberIdentity Identity,
    string ContentSha256,
    string StoreRelativePath,
    long ByteLength,
    string Classification)
    : RetainedProcessorDerivedChild(Identity.MemberFingerprint, Identity.SyntheticLocator, Identity.StableSourceIdentity,
        ContentSha256, StoreRelativePath, ByteLength, Classification, OriginKind: 1, Extension: ".txt");

public sealed record OutlookDecorativePublicationTarget(
    Guid OwnerSourceRevisionId, Guid ChildSourceRevisionId, Guid BranchId, Guid PipelineRecordId, long PipelineRecordRevision);

public sealed record RetainedProcessorCompletion(
    IReadOnlyList<RetainedProcessorDerivedChild> Members,
    string ReceiptFingerprint,
    IReadOnlyList<RetainedProcessorMemberOutcome>? MemberOutcomes = null);

public sealed record RetainedProcessorMemberOutcome(
    string MemberFingerprint,
    long ByteLength,
    string Disposition,
    string ReasonCode);

public sealed record RetainedProcessorFailure(
    string OutcomeCode,
    IReadOnlyList<RetainedProcessorMemberOutcome> MemberOutcomes);

public sealed record ArchiveZipMemberEncodingFailureReconciliationResult(
    bool Created,
    bool WasReplay,
    Guid? SuccessorBranchId)
{
    public bool Accepted => Created || WasReplay;

    public static ArchiveZipMemberEncodingFailureReconciliationResult NotEligible { get; } = new(false, false, null);
}

public sealed record DocumentReprocessRequest(
    SourceRevisionId SourceRevisionId,
    string ExpectedInputSha256,
    string ExpectedProcessorFingerprint,
    Guid? FailedExtractJobId = null,
    long? ExpectedRootConfigurationRevision = null,
    long? ExpectedFailedJobLeaseGeneration = null);

public sealed record DocumentReprocessRequestResult(
    bool Created,
    bool WasReplay,
    Guid? SuccessorBranchId)
{
    public bool Accepted => Created || WasReplay;

    public static DocumentReprocessRequestResult NotEligible { get; } = new(false, false, null);
}

public sealed record RetainedCsharpCodeCompletionWriteResult(
    bool IsCommitted,
    bool IsReplay,
    string OutcomeCode,
    string? CompletionFingerprint);
