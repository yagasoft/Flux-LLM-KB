using FluxKnowledge.Application.IntegrationV1;
using FluxKnowledge.Infrastructure.SqlServer.Persistence;
using FluxKnowledge.Infrastructure.SqlServer.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace FluxKnowledge.Integration.Tests.Mcp;

public sealed class HookAuditWriterTests
{
    [Fact]
    public async Task Withheld_event_prepares_only_an_empty_audit_record()
    {
        var capture = new CaptureBeforeSql();
        var writer = new SqlCodexHookAuditWriter(capture);
        await writer.AppendAsync(new CodexHookAuditEvent(CodexHookAuditOutcome.CaptureWithheld,
            DateTimeOffset.UtcNow, ExceptionText: "must not surface"), CancellationToken.None);

        var row = Assert.IsType<AuditEventEntity>(capture.Entity);
        Assert.Equal("codex_hook.capture_withheld", row.EventType);
        Assert.Equal("information", row.Severity);
        Assert.Equal("{}", row.DetailsJson);
    }

    private sealed class CaptureBeforeSql : SaveChangesInterceptor, IDbContextFactory<FluxKnowledgeDbContext>
    {
        public object? Entity { get; private set; }

        public FluxKnowledgeDbContext CreateDbContext() => new(new DbContextOptionsBuilder<FluxKnowledgeDbContext>()
            .UseSqlServer().AddInterceptors(this).Options);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Entity = Assert.Single(eventData.Context!.ChangeTracker.Entries()).Entity;
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(1));
        }
    }
}
