namespace FluxKnowledge.Application.IntegrationV1;

internal static class CompactCitation
{
    internal static string WorkspacePath(string source, string cwd)
    {
        var prefix = cwd.TrimEnd('\\') + "\\";
        if (!source.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return source;
        var relative = source[prefix.Length..];
        return relative.Contains(':') || relative.Contains('/') ||
            relative.Split('\\').Any(segment => segment is "" or "." or "..") ? source : relative;
    }
}
