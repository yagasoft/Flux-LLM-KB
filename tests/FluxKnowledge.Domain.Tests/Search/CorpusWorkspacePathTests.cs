using FluxKnowledge.Infrastructure.SqlServer.Search;
using Xunit;

namespace FluxKnowledge.Domain.Tests.Search;

public sealed class CorpusWorkspacePathTests
{
    [Theory]
    [InlineData(@"E:\Work (1)\Code\Sample")]
    [InlineData("E:/Work (1)/Code/Sample")]
    [InlineData(@"E:\Work (1)/Code\Sample")]
    public void Workspace_search_canonicalizes_Windows_separators(string input)
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.True(SqlCorpusRetrievalReader.TryCanonicalWorkspaceSearchCwd(input, out var path));
        Assert.Equal(@"E:\Work (1)\Code\Sample", path);
    }

    [Theory]
    [InlineData("E:workspace/project")]
    [InlineData("E:/workspace/../sibling")]
    [InlineData("E:/workspace/.")]
    [InlineData("E:/workspace/NUL.txt")]
    [InlineData("E:/workspace/notes:stream")]
    [InlineData("//?/E:/workspace/project")]
    [InlineData("//server/share/project")]
    public void Workspace_search_rejects_noncanonical_or_special_paths(string input) =>
        Assert.False(SqlCorpusRetrievalReader.TryCanonicalWorkspaceSearchCwd(input, out _));
}
