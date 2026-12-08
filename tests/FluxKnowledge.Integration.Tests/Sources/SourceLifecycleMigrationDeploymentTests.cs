using System.Diagnostics;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Integration.Tests.Support;
using FluxKnowledge.Testing;
using Xunit;

namespace FluxKnowledge.Integration.Tests.Sources;

public sealed class SourceLifecycleMigrationDeploymentTests(NativeSqlServerFixture fixture) : IClassFixture<NativeSqlServerFixture>
{
    [NativeSqlServerFact]
    public async Task Release_sql_is_atomic_and_admits_only_the_verified_predecessor_and_candidate()
    {
        await using var database = await fixture.CreateMigrationDatabaseAsync("20261120221703_ScheduleAncestorMetadataReconciliation");
        await using (var db = database.CreateContext())
            await SqlSourceDeletionPendingQueueIndex.EnsureAsync(db, default);
        var source = RepositoryFiles.Root();
        var start = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "-NoProfile", "-File", Path.Combine(source, "tests/native/source-lifecycle-migration-sql.ps1"), "-SourceRoot", source })
            start.ArgumentList.Add(argument);
        start.Environment["FLUXKNOWLEDGE_JOURNAL_DISPOSABLE_SQL"] = database.ConnectionString;
        start.Environment["FLUXKNOWLEDGE_LIFECYCLE_EF_REFERENCE_SQL"] = fixture.ConnectionString;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        catch
        {
            process.Kill(true);
            await process.WaitForExitAsync();
            throw;
        }
        Assert.True(process.ExitCode == 0, await output + await errors);
    }
}
