using FluxKnowledge.Application.Contracts;
using FluxKnowledge.OutlookHost;
using Xunit;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Sources;

namespace FluxKnowledge.OutlookHost.Tests;

public sealed class DesktopHostApplicationTests
{
    [Fact]
    public async Task Database_unavailable_during_read_only_Visio_discovery_does_not_start_Outlook_or_replay_work()
    {
        var order = new List<string>();
        var application = new DesktopHostApplication(new UnavailableVisioRunner(order),
            new RecordingOutlookApplication(order, OutlookHostExitReason.NoDurableWork));

        var exitCode = await Program.RunAsync(["--run-once"], new Factory(application), CancellationToken.None);

        Assert.Equal(1, exitCode);
        Assert.Equal(["visio-read"], order);
    }

    private sealed class UnavailableVisioRunner(List<string> order) : IPendingVisioDocumentRunner
    {
        public ValueTask<string> RunOneAsync(CancellationToken ct)
        {
            order.Add("visio-read");
            return ValueTask.FromException<string>(new DatabaseStartupUnavailableException(2));
        }
    }
    private sealed class Factory(IOutlookHostApplication application) : IOutlookHostApplicationFactory
    {
        public IOutlookHostApplication Create(OutlookHostOptions options) => application;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scheduled_desktop_run_continues_to_Outlook_after_the_Visio_result(bool processed)
    {
        var order = new List<string>();
        await using var application = new DesktopHostApplication(
            new RecordingVisioRunner(order, processed),
            new RecordingOutlookApplication(order, OutlookHostExitReason.NoDurableWork));

        var result = await application.RunOnceAsync(CancellationToken.None);

        Assert.Equal(["visio", "outlook"], order);
        Assert.Equal(OutlookHostExitReason.NoDurableWork, result.Reason);
    }

    [Theory]
    [InlineData("visio-registration-unavailable")]
    [InlineData("visio-cleanup-unproven")]
    [InlineData("visio-existing-session-refused")]
    [InlineData("visio-extractor-already-running")]
    public async Task Scheduled_desktop_run_still_processes_Outlook_after_a_Visio_failure_or_contention(string reason)
    {
        var order = new List<string>();
        await using var application = new DesktopHostApplication(
            new RefusedVisioRunner(order, reason),
            new RecordingOutlookApplication(order, OutlookHostExitReason.Completed));

        var result = await application.RunOnceAsync(CancellationToken.None);

        Assert.Equal(["visio", "outlook"], order);
        Assert.Equal(OutlookHostExitReason.Completed, result.Reason);
    }

    [Fact]
    public async Task Scheduled_desktop_run_reports_Visio_completion_and_Outlook_no_work_separately()
    {
        var order = new List<string>();
        using var resultOutput = new StringWriter();
        await using var application = new DesktopHostApplication(
            new RecordingVisioRunner(order, true),
            new RecordingOutlookApplication(order, OutlookHostExitReason.NoDurableWork), outcomeOutput: resultOutput);

        var result = await application.RunOnceAsync(CancellationToken.None);

        Assert.Equal(OutlookHostExitReason.NoDurableWork, result.Reason);
        var lines = resultOutput.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Collection(lines,
            line =>
            {
                using var outcome = System.Text.Json.JsonDocument.Parse(line);
                Assert.Equal("visio", outcome.RootElement.GetProperty("workload").GetString());
                Assert.Equal("visio-extracted", outcome.RootElement.GetProperty("outcomeCode").GetString());
            },
            line =>
            {
                using var outcome = System.Text.Json.JsonDocument.Parse(line);
                Assert.Equal("outlook", outcome.RootElement.GetProperty("workload").GetString());
                Assert.Equal("NoDurableWork", outcome.RootElement.GetProperty("outcomeCode").GetString());
            });
    }

    [Fact]
    public async Task Scheduled_desktop_run_propagates_cancellation_before_Outlook()
    {
        var order = new List<string>();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await using var application = new DesktopHostApplication(
            new RefusedVisioRunner(order, "visio-cleanup-unproven"),
            new RecordingOutlookApplication(order, OutlookHostExitReason.Completed));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => application.RunOnceAsync(cancelled.Token).AsTask());

        Assert.Empty(order);
    }

    private sealed class RefusedVisioRunner(List<string> order, string reason) : IPendingVisioDocumentRunner
    {
        public ValueTask<string> RunOneAsync(CancellationToken cancellationToken)
        {
            order.Add("visio");
            return ValueTask.FromException<string>(new RetainedProcessorException(reason));
        }
    }
    private sealed class RecordingVisioRunner(List<string> order, bool processed) : IPendingVisioDocumentRunner
    {
        public ValueTask<string> RunOneAsync(CancellationToken cancellationToken)
        {
            order.Add("visio");
            return ValueTask.FromResult(processed ? "visio-extracted" : "visio-no-work");
        }
    }

    private sealed class RecordingOutlookApplication(List<string> order, OutlookHostExitReason reason) : IOutlookHostApplication
    {
        public ValueTask<OutlookHostRunResult> RunOnceAsync(CancellationToken cancellationToken)
        {
            order.Add("outlook");
            return ValueTask.FromResult(new OutlookHostRunResult(reason));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
