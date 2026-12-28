using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FluxKnowledge.Integrations.Codex;
using FluxKnowledge.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FluxKnowledge.Integration.Tests.Codex;

public sealed class HookAdapterDiagnosticsTests
{
    [Theory]
    [InlineData("powershell.exe", "codex")]
    [InlineData("pwsh", "codex")]
    [InlineData("pwsh", "claude")]
    public async Task Transport_failure_logs_only_metadata_and_log_failure_never_blocks(string shell, string adapter)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapPost("/native/v1/codex/hooks/UserPromptSubmit", () => Results.Text("secret-response", statusCode: 503));
        await app.StartAsync();
        var root = Directory.CreateTempSubdirectory("HookTest-").FullName;
        try
        {
            var path = await WriteAdapterAsync(root, adapter, app.Urls.Single());
            var local = Path.Combine(root, "profile");
            const string input = """{"session_id":"secret-id","prompt":"secret-prompt","cwd":"secret-path"}""";
            var result = await RunAsync(shell, path, local, input);
            Assert.Contains("unavailable", result.GetProperty("systemMessage").GetString());
            var log = Assert.Single(Directory.GetFiles(local, "*.jsonl", SearchOption.AllDirectories));
            var line = Assert.Single(await File.ReadAllLinesAsync(log));
            Assert.DoesNotContain("secret", line);
            var entry = JsonDocument.Parse(line).RootElement;
            Assert.Equal(adapter, entry.GetProperty("adapter").GetString());
            Assert.Equal("UserPromptSubmit", entry.GetProperty("event").GetString());
            Assert.Equal("transport", entry.GetProperty("phase").GetString());
            Assert.Equal(503, entry.GetProperty("status").GetInt32());
            Assert.Contains("Exception", entry.GetProperty("exception").GetString());
            Assert.True(entry.GetProperty("utc").TryGetDateTimeOffset(out _));
            File.Delete(log);
            Directory.CreateDirectory(log);
            var blocked = await RunAsync(shell, path, local, input);
            Assert.Equal(result.GetRawText(), blocked.GetRawText());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Claude_handles_bad_input_without_logging_it_and_preserves_long_prompts()
    {
        var root = Directory.CreateTempSubdirectory("HookInput-").FullName;
        try
        {
            var path = await WriteAdapterAsync(root, "claude", "http://127.0.0.1:1");
            await RunAsync("pwsh", path, root, """{"secret-prompt":""");
            var log = Assert.Single(Directory.GetFiles(root, "*.jsonl", SearchOption.AllDirectories));
            var line = Assert.Single(await File.ReadAllLinesAsync(log));
            Assert.DoesNotContain("secret-prompt", line);
            Assert.Equal("input", JsonDocument.Parse(line).RootElement.GetProperty("phase").GetString());
            var prompt = new string('a', 2047) + "😀";
            var body = await RunAsync("pwsh", path, root, JsonSerializer.Serialize(new { session_id = "id", prompt }), dryRun: true);
            Assert.Equal(prompt, body.GetProperty("prompt").GetString());
            Assert.False(body.TryGetProperty("cwd", out _));
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task<string> WriteAdapterAsync(string root, string adapter, string address)
    {
        var source = adapter == "codex"
            ? Encoding.UTF8.GetString(NativeCodexPluginManifestWriter.RenderNativeHookAdapterUtf8())
            : await File.ReadAllTextAsync(Path.Combine(RepositoryFiles.Root(), "scripts", "claude-code", "flux-hook.ps1"));
        var path = Path.Combine(root, adapter + ".ps1");
        const string production = "http://127.0.0.1:5137";
        Assert.Contains(production, source);
        var isolated = source.Replace(production, address);
        Assert.DoesNotContain(production + "/", isolated);
        await File.WriteAllTextAsync(path, isolated);
        return path;
    }

    private static async Task<JsonElement> RunAsync(string shell, string path, string local, string input,
        bool dryRun = false)
    {
        var start = new ProcessStartInfo(shell)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", path, "UserPromptSubmit" }
        };
        if (dryRun) start.ArgumentList.Add("-DryRun");
        start.Environment["LOCALAPPDATA"] = local;
        using var child = Process.Start(start)!;
        try
        {
            var stdout = child.StandardOutput.ReadToEndAsync();
            var stderr = child.StandardError.ReadToEndAsync();
            await child.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(input));
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal("", await stderr);
            Assert.Equal(0, child.ExitCode);
            using var response = JsonDocument.Parse(await stdout);
            if (!dryRun) Assert.True(response.RootElement.GetProperty("continue").GetBoolean());
            return response.RootElement.Clone();
        }
        finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
    }
}
