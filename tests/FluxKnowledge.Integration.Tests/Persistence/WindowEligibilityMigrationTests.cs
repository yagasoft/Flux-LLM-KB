using FluxKnowledge.Domain.Outlook;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Integration.Tests.Indexing;
using FluxKnowledge.Integration.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using System.Diagnostics;
using Xunit;

namespace FluxKnowledge.Integration.Tests.Persistence;

[Collection("sql-full-text")]
public sealed class WindowEligibilityMigrationTests(NativeSqlServerFixture fixture) : IClassFixture<NativeSqlServerFixture>
{
    [NativeSqlServerFact]
    public async Task Reviewed_residency_fingerprints_match_EF_predecessor_and_successor()
    {
        await using var db=SqlTestData.CreateFactory(fixture).CreateDbContext();
        var scripts=Path.Combine(FluxKnowledge.Testing.RepositoryFiles.Root(),"scripts","deploy");
        var contract=await File.ReadAllTextAsync(Path.Combine(scripts,"incremental-passage-window-eligibility-migration.psm1"));
        var query=await File.ReadAllTextAsync(Path.Combine(scripts,"gpu-model-residency-schema.sql"));
        var migrator=db.GetService<IMigrator>();
        async Task<string> FingerprintAsync()
        {
            await db.Database.OpenConnectionAsync();
            try
            {
                await using var command=db.Database.GetDbConnection().CreateCommand();
                command.CommandText=query;
                return Assert.IsType<string>(await command.ExecuteScalarAsync());
            }
            finally { await db.Database.CloseConnectionAsync(); }
        }
        await migrator.MigrateAsync("20261119125051_AddMediaTranscriptionGpuRequests");
        var oldFingerprint=await FingerprintAsync();
        await migrator.MigrateAsync();
        var newFingerprint=await FingerprintAsync();
        Assert.True(contract.Contains($"ResidencyOldSchemaSha256 = '{oldFingerprint}'", StringComparison.Ordinal) &&
            contract.Contains($"ResidencySchemaSha256 = '{newFingerprint}'", StringComparison.Ordinal),
            $"Observed EF schema 83 fingerprint {oldFingerprint} and schema 84 fingerprint {newFingerprint}.");
    }

    [NativeSqlServerFact]
    public async Task Populated_schema_79_upgrades_through_84_preserving_canonical_data_and_blocked_receipts()
    {
        await using var environment=await SqlToUsearchRebuildTests.PipelineEnvironment.CreateAsync(fixture,"A canonical migration control.",segmented:true);
        await environment.AddRetainedAndPumpAsync("An independently owned retained migration control.");
        await using var db=environment.Factory.CreateDbContext();
        await SqlSourceDeletionPendingQueueIndex.EnsureAsync(db,default);
        var exportId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var spoolPath = $@"ready\{exportId:N}";
        var completedAt = new DateTimeOffset(2026, 11, 17, 22, 0, 0, TimeSpan.Zero);
        db.OutlookCaptureExports.Add(new()
        {
            Id = exportId, EntryId = "identityless-fixture", SourceFingerprint = new string('a', 64),
            ManifestHash = new string('b', 64), RelativeSpoolPath = spoolPath, State = (int)OutlookExportState.Blocked,
            BlockedReasonCode = "ready-manifest-identity-mismatch", FencingToken = 1
        });
        db.OutlookCaptureOperations.Add(new()
        {
            Id = Guid.NewGuid(), Kind = "ingest-ready-export", OperationId = operationId,
            RequestFingerprint = new string('c', 64), ResourceId = exportId, CompletedAtUtc = completedAt
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var artifacts=await db.Artifacts.OrderBy(value => value.Id).Select(value => new {value.Id,value.ContentHash,value.SearchText}).ToArrayAsync();
        var chunks=await db.TextChunks.OrderBy(value => value.Id).Select(value => new {value.Id,value.ArtifactId,value.Content,value.ContentHash}).ToArrayAsync();
        var vectors=await db.Vectors.OrderBy(value => value.VectorId).Select(value => new {value.VectorId,value.TextChunkId,value.PayloadChecksum}).ToArrayAsync();
        var publications=await db.DocumentPublications.OrderBy(value => value.PipelineRecordId).Select(value => new {value.PipelineRecordId,value.OwnerSourceRevisionId}).ToArrayAsync();
        Assert.NotEmpty(chunks);
        var migrations=db.Database.GetMigrations().ToArray();
        var position=Array.FindIndex(migrations,value => value.EndsWith("_PersistPassageWindowEligibility",StringComparison.Ordinal));
        Assert.True(position>0);
        var targetPosition = Array.IndexOf(migrations, "20261119201434_AddGpuModelResidencies");
        Assert.Equal(83, targetPosition);
        var area=Path.Combine(@"I:\Codex Workspaces\Staging\FluxKnowledge","WindowEligibilitySql-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(area);
        try
        {
            await db.GetService<IMigrator>().MigrateAsync(migrations[position-1]);
            var source=FluxKnowledge.Testing.RepositoryFiles.Root();
            var start=new ProcessStartInfo("pwsh") {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
            foreach(var argument in new[] {"-NoProfile","-File",Path.Combine(source,"tests/native/passage-window-eligibility-migration-sql.ps1"),"-SourceRoot",source,"-ReceiptDirectory",area})
                start.ArgumentList.Add(argument);
            start.Environment["FLUXKNOWLEDGE_WINDOW_ELIGIBILITY_DISPOSABLE_SQL"]=fixture.ConnectionString;
            using var process=Process.Start(start)!;
            var output=process.StandardOutput.ReadToEndAsync();var errors=process.StandardError.ReadToEndAsync();
            using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(3));
            try{await process.WaitForExitAsync(deadline.Token);}catch{process.Kill(true);await process.WaitForExitAsync();throw;}
            Assert.True(process.ExitCode==0,await output+await errors);
            Assert.Equal(migrations[..(targetPosition + 1)], (await db.Database.GetAppliedMigrationsAsync()).ToArray());
            Assert.Equal(artifacts,await db.Artifacts.OrderBy(value => value.Id).Select(value => new {value.Id,value.ContentHash,value.SearchText}).ToArrayAsync());
            Assert.Equal(chunks,await db.TextChunks.OrderBy(value => value.Id).Select(value => new {value.Id,value.ArtifactId,value.Content,value.ContentHash}).ToArrayAsync());
            Assert.Equal(vectors,await db.Vectors.OrderBy(value => value.VectorId).Select(value => new {value.VectorId,value.TextChunkId,value.PayloadChecksum}).ToArrayAsync());
            Assert.Equal(publications,await db.DocumentPublications.OrderBy(value => value.PipelineRecordId).Select(value => new {value.PipelineRecordId,value.OwnerSourceRevisionId}).ToArrayAsync());
            Assert.Empty(await db.TextChunkWindowEligibilities.ToArrayAsync());
            Assert.Empty(await db.TextChunkWindowBackfillStates.ToArrayAsync());
            var blocked = await db.OutlookCaptureExports.AsNoTracking().SingleAsync(row => row.Id == exportId);
            Assert.Equal((int)OutlookExportState.Blocked, blocked.State);
            Assert.Equal("ready-manifest-identity-mismatch", blocked.BlockedReasonCode);
            Assert.Equal(spoolPath, blocked.RelativeSpoolPath);
            Assert.Equal(new string('b', 64), blocked.ManifestHash);
            Assert.Null(blocked.ProfileId);
            Assert.Null(blocked.FolderId);
            Assert.Null(blocked.WatchedWithdrawalAtUtc);
            var operation = await db.OutlookCaptureOperations.AsNoTracking().SingleAsync(row => row.OperationId == operationId);
            Assert.Equal(exportId, operation.ResourceId);
            Assert.Null(operation.ProfileId);
            Assert.Equal(completedAt, operation.CompletedAtUtc);
        }
        finally{await db.Database.MigrateAsync();}
    }
}
