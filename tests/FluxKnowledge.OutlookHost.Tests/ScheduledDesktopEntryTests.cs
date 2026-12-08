using System.Text.Json;
using FluxKnowledge.Application.Sources;
using Xunit;

namespace FluxKnowledge.OutlookHost.Tests;

public sealed class ScheduledDesktopEntryTests
{
    [Theory]
    [InlineData("visio-registration-unavailable", true)]
    [InlineData("source-work-not-admitted", false)]
    [InlineData("visio-extractor-already-running", true)]
    [InlineData("visio-execution-gate-busy", true)]
    [InlineData("visio-extracted", false)]
    public async Task Scheduled_entry_preserves_both_workload_outcomes(string code, bool throws)
    {
        using var receipts = new StringWriter();
        var outlook = new NoWorkOutlook();
        var factory = new IsolatedFactory(new DesktopHostApplication(
            new VisioAdapter(code, throws), outlook, outcomeOutput: receipts));

        var exitCode = await Program.RunAsync(["--run-once"], factory, CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.True(factory.ScheduledMode);
        Assert.True(outlook.Invoked);
        Assert.True(outlook.Disposed);
        var events = receipts.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<Receipt>(line, JsonSerializerOptions.Web)).ToArray();
        Assert.Collection(events,
            visio => { Assert.NotNull(visio); Assert.Equal("visio", visio.Workload); Assert.Equal(code, visio.OutcomeCode); },
            mail => { Assert.NotNull(mail); Assert.Equal("outlook", mail.Workload); Assert.Equal("NoDurableWork", mail.OutcomeCode); });
        Assert.NotEqual(Guid.Empty, events[0]!.InvocationId);
        Assert.Equal(events[0]!.InvocationId, events[1]!.InvocationId);
    }

    [Fact]
    public async Task Scheduled_entry_surfaces_a_systemic_Visio_gate_failure()
    {
        var outlook = new NoWorkOutlook();
        var factory = new IsolatedFactory(new DesktopHostApplication(
            new VisioAdapter("visio-execution-gate-unavailable", true), outlook));

        var failure = await Assert.ThrowsAsync<RetainedProcessorException>(
            () => Program.RunAsync(["--run-once"], factory, CancellationToken.None));

        Assert.Equal("visio-execution-gate-unavailable", failure.OutcomeCode);
        Assert.False(outlook.Invoked);
        Assert.True(outlook.Disposed);
    }

    private sealed record Receipt(Guid InvocationId, string Workload, string OutcomeCode);

    private sealed class IsolatedFactory(IOutlookHostApplication app) : IOutlookHostApplicationFactory
    {
        internal bool ScheduledMode { get; private set; }
        public IOutlookHostApplication Create(OutlookHostOptions options)
        {
            ScheduledMode = options.Enabled;
            return app;
        }
    }

    private sealed class VisioAdapter(string outcome, bool throws) : IPendingVisioDocumentRunner
    {
        public ValueTask<string> RunOneAsync(CancellationToken cancellationToken) => throws
            ? ValueTask.FromException<string>(new RetainedProcessorException(outcome))
            : ValueTask.FromResult(outcome);
    }

    private sealed class NoWorkOutlook : IOutlookHostApplication
    {
        internal bool Invoked { get; private set; }
        internal bool Disposed { get; private set; }

        public ValueTask<OutlookHostRunResult> RunOnceAsync(CancellationToken cancellationToken)
        {
            Invoked = true;
            return ValueTask.FromResult(new OutlookHostRunResult(OutlookHostExitReason.NoDurableWork));
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
