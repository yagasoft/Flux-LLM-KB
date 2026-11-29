using FluxKnowledge.Application.Ports;
using Microsoft.Extensions.Logging;

namespace FluxKnowledge.Application.Indexing;

/// <summary>Release a candidate only after its local native work and activation attempt have unwound.</summary>
public static class PublicationCandidateCleanup
{
    public static ValueTask TryAbandonAsync(IIndexGenerationPublisher publisher,
        IndexGenerationCandidateSnapshot candidate, ILogger? logger, Exception? originalFailure = null) =>
        candidate.SegmentedCandidateId is { } id
            ? TryAbandonAsync(id, token => publisher.AbandonAsync(candidate, token), logger, originalFailure)
            : ValueTask.CompletedTask;

    public static async ValueTask TryAbandonAsync(Guid id, Func<CancellationToken, ValueTask> abandon,
        ILogger? logger, Exception? originalFailure = null)
    {
        // Activation cancellation must not cancel the separate, exact-owner cleanup attempt.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await abandon(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception cleanup)
        {
            // Catalogue maintenance can recover the durable pin after proven process exit.
            if (originalFailure is not null)
                originalFailure.Data["candidate-abandonment-failure"] = cleanup.GetType().Name;
            PublicationDiagnostics.Failure(logger, id, "candidate-abandonment", cleanup);
        }
    }
}
