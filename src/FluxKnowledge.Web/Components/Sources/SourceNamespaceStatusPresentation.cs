namespace FluxKnowledge.Web.Components.Sources;

internal static class SourceNamespaceStatusPresentation
{
    internal static string Describe(string? reason, bool unattributed = false) => (reason, unattributed) switch
    {
        ("watcher-paths-incomplete", _) => "The file watcher could not identify every changed path.",
        ("journal-subtree-destination-unresolved", _) => "A folder moved and its destination could not be checked.",
        ("journal-namespace-change-unattributed", _) or (null or "journal-subtree-changed", true) =>
            "A journal change could not be matched to a folder in this source.",
        ("journal-subtree-changed", _) => "A changed folder still needs to be checked.",
        ("metadata-enumeration-incomplete", _) => "The last metadata scan could not check every folder.",
        _ => "Some paths still need a metadata check."
    };
}
