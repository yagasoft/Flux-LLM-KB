using System.Reflection;

namespace FluxKnowledge.Integration.Tests.Support;

internal static class CliBuildOutput
{
    internal static string GetEntryPath()
    {
        var path = typeof(CliBuildOutput).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(attribute => attribute.Key == "FluxKnowledge.Cli.TargetPath")?.Value;
        if (path is null || !Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            !File.Exists(Path.ChangeExtension(path, "deps.json")) || !File.Exists(Path.ChangeExtension(path, "runtimeconfig.json")))
            throw new InvalidOperationException("The standalone CLI build output is incomplete. Build the integration test project with its project references before running this test.");
        return path;
    }
}
