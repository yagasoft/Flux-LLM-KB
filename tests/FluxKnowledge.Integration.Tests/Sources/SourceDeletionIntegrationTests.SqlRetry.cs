using System.Data.Common;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Sources;
using FluxKnowledge.Domain.Sources;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Integration.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace FluxKnowledge.Integration.Tests.Sources;

public sealed partial class SourceDeletionIntegrationTests
{
    [NativeSqlServerFact]
    public async Task Real_sql_timeout_defers_the_exact_cutover_and_a_restarted_worker_completes_it()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new SqlRetryClock(now);
        var deleting = await SeedRootAsync("sql-retry-cutover", SourceRootState.Deleting, now);
        var waitingId = await AddDeletionAsync(deleting, now);
        await using (var setup = CreateContext())
        {
            await setup.SourceDeletionOperations.Where(operation => operation.Id == waitingId).ExecuteUpdateAsync(set =>
                set.SetProperty(operation => operation.Phase, "rebuild-index")
                    .SetProperty(operation => operation.LastProgressAtUtc, now));
        }

        var faulted = new SqlSourceDeletionStore(new TimeoutCutoverFactory(_fixture.ConnectionString), clock);
        Assert.False(await new SourceDeletionCoordinator(faulted).RunOneAsync(default));
        await using (var check = CreateContext())
        {
            var deferred = await check.SourceDeletionOperations.SingleAsync(operation => operation.Id == waitingId);
            Assert.Equal(0, deferred.State);
            Assert.Equal("rebuild-index", deferred.Phase);
            Assert.Equal("source-delete-sql-timeout", deferred.ReasonCode);
            Assert.Equal(now, deferred.LastProgressAtUtc);
            Assert.Equal(0, deferred.MembershipRowsDeleted);
            Assert.Null(deferred.LeaseId);
        }

        var other = await SeedRootAsync("sql-retry-other", SourceRootState.Deleting, now);
        var otherId = await AddDeletionAsync(other, now.AddSeconds(1));
        var resumed = new SqlSourceDeletionStore(SqlTestData.CreateFactory(_fixture), clock);
        var otherWork = Assert.IsType<SourceDeletionWorkItem>(await resumed.ClaimNextAsync(default));
        Assert.Equal(otherId, otherWork.OperationId);
        Assert.Null(await resumed.ClaimNextAsync(default));

        clock.Now = now.AddMinutes(1);
        Assert.True(await new SourceDeletionCoordinator(resumed).RunOneAsync(default));
        await using var completed = CreateContext();
        Assert.False(await completed.SourceRootConfigurations.AnyAsync(root => root.Id == deleting.RootId));
        Assert.True(await completed.SourceRootConfigurations.AnyAsync(root => root.Id == other.RootId));
        Assert.Equal(3, await completed.SourceDeletionOperations.Where(operation => operation.Id == waitingId)
            .Select(operation => operation.State).SingleAsync());
    }

    [NativeSqlServerFact]
    public async Task A_second_sql_failure_in_the_same_unit_stops_automatic_retry_across_workers_and_waiting()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new SqlRetryClock(now);
        var deleting = await SeedRootAsync("sql-retry-budget", SourceRootState.Deleting, now);
        var operationId = await AddDeletionAsync(deleting, now);
        var factory = SqlTestData.CreateFactory(_fixture);
        var first = new SqlSourceDeletionStore(factory, clock);
        var original = Assert.IsType<SourceDeletionWorkItem>(await first.ClaimNextAsync(default));
        await first.FailAsync(original, "source-delete-sql-deadlock", default);

        clock.Now = now.AddMinutes(1);
        var second = new SqlSourceDeletionStore(factory, clock);
        var active = Assert.IsType<SourceDeletionWorkItem>(await second.ClaimNextAsync(default));
        Assert.Equal(operationId, active.OperationId);
        Assert.NotEqual(original.LeaseId, active.LeaseId);
        await second.FailAsync(original, "source-delete-io-failed", default);
        await second.DeferAsync(active, "source-delete-search-queries-active", default);
        var sameUnit = Assert.IsType<SourceDeletionWorkItem>(await second.ClaimNextAsync(default));
        Assert.Equal(original.Phase, sameUnit.Phase);
        await second.FailAsync(sameUnit, "source-delete-sql-timeout", default);

        clock.Now = now.AddHours(1);
        Assert.Null(await new SqlSourceDeletionStore(factory, clock).ClaimNextAsync(default));
        await using var check = CreateContext();
        var attention = await check.SourceDeletionOperations.SingleAsync();
        Assert.Equal(4, attention.State);
        Assert.Equal("attention", attention.Phase);
        Assert.Equal("accepted", attention.ResumePhase);
        Assert.Equal("source-delete-sql-timeout", attention.ReasonCode);
        Assert.Null(attention.LastProgressAtUtc);
        Assert.True(await check.SourceRootConfigurations.AnyAsync(root => root.Id == deleting.RootId &&
            root.State == (int)SourceRootState.Deleting));
    }

    private sealed class SqlRetryClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TimeoutCutoverFactory(string connection) : IDbContextFactory<FluxKnowledgeDbContext>
    {
        public FluxKnowledgeDbContext CreateDbContext() => new(new DbContextOptionsBuilder<FluxKnowledgeDbContext>()
            .UseSqlServer(connection).AddInterceptors(new TimeoutCutoverCommand()).Options);
    }

    private sealed class TimeoutCutoverCommand : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM [SourceRootConfigurations] WITH (UPDLOCK, HOLDLOCK)", StringComparison.Ordinal))
            {
                command.CommandTimeout = 1;
                command.CommandText = "WAITFOR DELAY '00:00:03';\n" + command.CommandText;
            }
            return ValueTask.FromResult(result);
        }
    }
}
