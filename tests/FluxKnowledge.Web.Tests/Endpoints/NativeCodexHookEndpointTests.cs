using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluxKnowledge.Application.IntegrationV1;
using FluxKnowledge.Application.Knowledge;
using FluxKnowledge.Application.Ports;
using FluxKnowledge.Application.Operations;
using FluxKnowledge.Integrations.Codex;
using FluxKnowledge.Web;
using FluxKnowledge.Web.Endpoints;
using FluxKnowledge.Web.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FluxKnowledge.Web.Tests.Endpoints;

public sealed class NativeCodexHookEndpointTests
{
    [Fact]
    public async Task Loopback_hook_forwards_ordinary_input_without_attestation_headers()
    {
        await using var host = await StartAsync();

        using var response = await host.Client.PostAsJsonAsync(
            "/native/v1/codex/hooks/UserPromptSubmit",
            new { prompt = "Find the retention window.", cwd = @"C:\work" });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"continue\":true,\"hookSpecificOutput\":{\"hookEventName\":\"UserPromptSubmit\",\"additionalContext\":\"Workspace excerpt with evidence_ref\"}}", body);
    }

    [Theory]
    [InlineData("PreCompact", "{\"trigger\":\"manual\"}")]
    [InlineData("Stop", "{\"session_id\":\"session-1\",\"turn_id\":\"turn-1\",\"last_assistant_message\":\"Captured local note.\"}")]
    public async Task Loopback_hook_emits_a_Codex_compatible_success_envelope_without_unsupported_fields(string eventName, string payload)
    {
        await using var host = await StartAsync();
        using var response = await host.Client.PostAsync(
            $"/native/v1/codex/hooks/{eventName}",
            new StringContent(payload, Encoding.UTF8, "application/json"));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"continue\":true}", body);
    }

    [Fact]
    public async Task Loopback_empty_UserPromptSubmit_context_emits_only_common_fields()
    {
        await using var host = await StartAsync([]);
        using var response = await host.Client.PostAsJsonAsync(
            "/native/v1/codex/hooks/UserPromptSubmit",
            new { prompt = "Find no matching local knowledge." });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"continue\":true}", body);
    }

    [Fact]
    public async Task Non_loopback_hook_route_is_rejected()
    {
        await using var host = await StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/native/v1/codex/hooks/PreCompact")
        {
            Content = JsonContent.Create(new { trigger = "manual" })
        };
        request.Headers.Add("X-Test-Remote", "192.0.2.10");

        using var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    public async Task Malformed_hook_input_returns_a_fail_open_Codex_envelope(string body)
    {
        await using var host = await StartAsync();
        using var response = await host.Client.PostAsync(
            "/native/v1/codex/hooks/UserPromptSubmit",
            new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
        var envelope = await ReadAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(envelope.GetProperty("continue").GetBoolean());
        Assert.Equal("Native Codex hook ignored invalid input.", envelope.GetProperty("systemMessage").GetString());
        Assert.Collection(
            host.Audits.Entries,
            audit => Assert.Equal(CodexHookAuditOutcome.InputRejected, audit.Outcome));
    }

    [Fact]
    public async Task Unsupported_hook_name_returns_a_fail_open_envelope_and_records_rejection()
    {
        await using var host = await StartAsync();
        using var response = await host.Client.PostAsync(
            "/native/v1/codex/hooks/Unsupported",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        var envelope = await ReadAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(envelope.GetProperty("continue").GetBoolean());
        Assert.Equal("Native Codex hook ignored invalid input.", envelope.GetProperty("systemMessage").GetString());
        Assert.Collection(
            host.Audits.Entries,
            audit => Assert.Equal(CodexHookAuditOutcome.InputRejected, audit.Outcome));
    }

    [Fact]
    public async Task Stop_with_no_assistant_message_continues_without_an_invalid_input_warning()
    {
        await using var host = await StartAsync();
        using var response = await host.Client.PostAsJsonAsync("/native/v1/codex/hooks/Stop",
            new { session_id = "session-1", turn_id = "turn-1", last_assistant_message = (string?)null });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"continue\":true}", await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Audits.Entries);
    }

    [Fact]
    public async Task Oversized_Stop_without_a_disclosure_guard_fails_closed_without_echoing_the_reply()
    {
        await using var host = await StartAsync();
        using var response = await host.Client.PostAsJsonAsync("/native/v1/codex/hooks/Stop",
            new { session_id = "session-1", turn_id = "turn-1", last_assistant_message = new string('x', 16_385) });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var envelope = await ReadAsync(response);
        Assert.True(envelope.GetProperty("continue").GetBoolean());
        Assert.Equal("FluxKnowledge could not safely summarise this long reply. Nothing was saved.",
            envelope.GetProperty("systemMessage").GetString());
        Assert.Equal(CodexHookAuditOutcome.InputRejected, Assert.Single(host.Audits.Entries).Outcome);
    }

    [Fact]
    public async Task Invalid_Stop_preserves_its_non_empty_fail_open_system_message()
    {
        await using var host = await StartAsync();
        using var response = await host.Client.PostAsync(
            "/native/v1/codex/hooks/Stop",
            new StringContent("{\"session_id\":\"session-1\"}", Encoding.UTF8, "application/json"));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"continue\":true,\"systemMessage\":\"Native Codex hook ignored invalid input.\"}", body);
    }

    [Theory]
    [InlineData(2049)]
    [InlineData(64 * 1024)]
    public async Task Long_prompt_skips_context_without_a_warning_or_a_partial_search(int length)
    {
        await using var host = await StartAsync();
        using var response = await host.Client.PostAsJsonAsync(
            "/native/v1/codex/hooks/UserPromptSubmit",
            new { prompt = new string('x', length - 2) + "😀", cwd = @"C:\work" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"continue\":true}", await response.Content.ReadAsStringAsync());
        var audit = Assert.Single(host.Audits.Entries);
        Assert.Equal(CodexHookAuditOutcome.PreflightNoContext, audit.Outcome);
        Assert.Equal("prompt-too-long", audit.ReasonCode);
        Assert.Equal(0, audit.ExaminedCount);
        Assert.Equal(0, audit.InjectedCount);
        Assert.Null(audit.ExceptionText);
    }

    [Fact]
    public async Task Prompt_at_the_normalised_query_limit_still_gets_context()
    {
        await using var host = await StartAsync();
        using var response = await host.Client.PostAsJsonAsync(
            "/native/v1/codex/hooks/UserPromptSubmit",
            new { prompt = " " + new string('x', 2046) + "😀 ", cwd = @"C:\work" });

        var envelope = await ReadAsync(response);
        Assert.Equal("Workspace excerpt with evidence_ref",
            envelope.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString());
        Assert.Equal(CodexHookAuditOutcome.PreflightContextInjected, Assert.Single(host.Audits.Entries).Outcome);
    }

    [Fact]
    public async Task Long_prompt_does_not_mask_an_invalid_workspace_field()
    {
        await using var host = await StartAsync();
        using var response = await host.Client.PostAsJsonAsync(
            "/native/v1/codex/hooks/UserPromptSubmit",
            new { prompt = new string('x', 2049), cwd = 1 });
        var envelope = await ReadAsync(response);
        Assert.Equal("Native Codex hook ignored invalid input.", envelope.GetProperty("systemMessage").GetString());
        Assert.Equal(CodexHookAuditOutcome.InputRejected, Assert.Single(host.Audits.Entries).Outcome);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private static async Task<TestHost> StartAsync(IReadOnlyList<KnowledgeSearchResult>? knowledgeResults = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<INativeV1Facade>(new Facade(knowledgeResults ??
        [
            new KnowledgeSearchResult(Guid.Empty, "note", "Prior decision", "Use the native loopback boundary.", "knowledge")
        ]));
        builder.Services.AddSingleton<INativeOperationStore>(new OperationStore());
        var audits = new RecordingCodexHookAuditWriter();
        builder.Services.AddSingleton<ICodexHookAuditWriter>(audits);
        builder.Services.AddSingleton<ICodexPromptContextService>(new StubContext());
        builder.Services.AddSingleton<NativeCodexHookService>();
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = context.Request.Headers.TryGetValue("X-Test-Remote", out var remote)
                ? System.Net.IPAddress.Parse(remote.ToString())
                : System.Net.IPAddress.Loopback;
            await next(context);
        });
        app.UseLocalOperatorLoopbackGate();
        app.MapFluxKnowledgeNativeCodexHooks();
        await app.StartAsync();
        return new TestHost(app, app.GetTestClient(), audits);
    }

    private sealed class Facade(IReadOnlyList<KnowledgeSearchResult> knowledgeResults) : INativeV1Facade
    {
        public ValueTask<object> ExecuteQueryAsync(string family, object request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<object>(knowledgeResults);

        public ValueTask<NativeActionPreview> PreviewAsync(string family, object command, string surface, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new NativeActionPreview(Guid.Empty, "confirmation", "fingerprint", DateTimeOffset.MaxValue, [], "saved"));

        public ValueTask<NativeActionReceipt> CommitAsync(string family, object command, string confirmationId, string idempotencyKey, string surface, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new NativeActionReceipt(Guid.Empty, false, "completed", null));
    }

    private sealed class StubContext : ICodexPromptContextService
    {
        public ValueTask<CodexPromptContextResult> BuildAsync(string prompt, string? cwd, CancellationToken cancellationToken) =>
            ValueTask.FromResult(cwd is null
                ? new CodexPromptContextResult(null, "workspace-missing", 0, 0, 0)
                : new CodexPromptContextResult("Workspace excerpt with evidence_ref", "context-injected", 1, 1, 0));
    }

    private sealed class OperationStore : INativeOperationStore
    {
        public ValueTask<NativeActionReceipt?> FindReceiptAsync(string idempotencyKey, string actorSurface, CancellationToken cancellationToken) => ValueTask.FromResult<NativeActionReceipt?>(null);
        public ValueTask<NativeActionReceipt?> TryReplayAsync(string action, string canonicalPayload, string confirmationId, string idempotencyKey, string actorSurface, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<NativeActionPreview> CreatePreviewAsync(NativeActionPreviewRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<NativeActionReceipt> CommitAsync(NativeActionCommitRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class RecordingCodexHookAuditWriter : ICodexHookAuditWriter
    {
        public List<CodexHookAuditEvent> Entries { get; } = [];

        public ValueTask AppendAsync(CodexHookAuditEvent auditEvent, CancellationToken cancellationToken)
        {
            Entries.Add(auditEvent);
            return ValueTask.CompletedTask;
        }
    }

    private sealed record TestHost(WebApplication Application, HttpClient Client, RecordingCodexHookAuditWriter Audits) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Application.DisposeAsync();
        }
    }
}
