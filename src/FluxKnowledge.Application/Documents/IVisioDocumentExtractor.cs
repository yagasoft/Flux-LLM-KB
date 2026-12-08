using FluxKnowledge.Application.Ports;

namespace FluxKnowledge.Application.Documents;

/// <summary>Extracts interpreted Visio content from verified retained VSDX bytes only.</summary>
public interface IVisioDocumentExtractor
{
    /// <summary>Returns a stable safe reason when this interactive-machine capability is unavailable.</summary>
    string? GetUnavailableReason();

    /// <summary>
    /// A result, a known processor refusal, or requested cancellation requires confirmed native
    /// cleanup or evidence that no native resources were created. An uncertain cleanup must
    /// report visio-cleanup-unproven so the caller preserves its durable hold.
    /// </summary>
    ValueTask<VisioDocumentResult> ExtractAsync(
        RetainedSourceBytes retained,
        CancellationToken cancellationToken);
}

/// <summary>Bounded Visio extraction output, including local execution evidence.</summary>
public sealed record VisioDocumentResult(
    DocumentExtractionResult Extraction,
    string MetadataJson,
    int ShapeCount,
    int ConnectionCount,
    long ElapsedMilliseconds,
    long PrivateBytes);
