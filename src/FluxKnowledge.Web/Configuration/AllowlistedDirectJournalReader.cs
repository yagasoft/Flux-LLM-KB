using FluxKnowledge.Application.Ports;

namespace FluxKnowledge.Web.Configuration;

/// <summary>Applies the app's transport boundary before opening a volume directly.</summary>
internal sealed class AllowlistedDirectJournalReader(SourceJournalOptions options, ISourceChangeJournalReader inner)
    : ISourceChangeJournalReader
{
    public ValueTask<JournalCapability> QueryAsync(string volumeIdentity, CancellationToken cancellationToken)
    {
        RequireApproved(volumeIdentity, cancellationToken);
        return inner.QueryAsync(volumeIdentity, cancellationToken);
    }

    public ValueTask<JournalPage> ReadAsync(JournalCursor cursor, int maximumBytes, CancellationToken cancellationToken)
    {
        RequireApproved(cursor.VolumeIdentity, cancellationToken);
        return inner.ReadAsync(cursor, maximumBytes, cancellationToken);
    }

    private void RequireApproved(string volume, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!options.Enabled || !options.ApprovedVolumes.Contains(volume, StringComparer.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("SourceJournalVolumeNotApproved");
    }
}
