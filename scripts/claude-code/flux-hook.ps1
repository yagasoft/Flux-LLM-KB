<#
  Claude Code -> FluxKnowledge hook adapter.
  Flux only exposes the Codex hook route (/native/v1/codex/hooks/{event}). Claude Code's hook
  input differs in two ways, which this script bridges:
    - no turn_id: generated at UserPromptSubmit and reused for PreCompact/Stop in the same session;
    - Stop may lack last_assistant_message: rebuilt from the transcript's final assistant text.
  Fails open: any error returns {"continue":true} so a Flux outage never blocks a session.
  Usage (from hooks): pwsh -NoProfile -File flux-hook.ps1 <UserPromptSubmit|PreCompact|Stop> [-DryRun]
#>
param(
    [Parameter(Mandatory = $true)][ValidateSet('UserPromptSubmit', 'PreCompact', 'Stop')][string]$EventName,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$phase = 'input'

function Write-FluxHookFailure([System.Exception]$failure) {
    # Messages, ErrorRecords, response bodies and invocation text may contain private input.
    try {
        if (-not [IO.Path]::IsPathRooted($env:LOCALAPPDATA)) { return }
        $dir = [IO.Path]::Combine($env:LOCALAPPDATA, 'FluxKnowledge', 'Hooks')
        $null = [IO.Directory]::CreateDirectory($dir)
        $path = [IO.Path]::Combine($dir, 'claude.jsonl')
        $entry = [ordered]@{
            utc = [DateTime]::UtcNow.ToString('o')
            adapter = 'claude'
            event = $EventName
            phase = $phase
            exception = $failure.GetType().FullName
            hresult = $failure.HResult
            cause = $failure.GetBaseException().GetType().FullName
        }
        if ($null -ne $failure.Response.StatusCode) { $entry.status = [int]$failure.Response.StatusCode }
        $cause = $failure.GetBaseException()
        if ($cause -is [System.Net.Sockets.SocketException]) { $entry.socketError = [int]$cause.SocketErrorCode }
        if ([IO.File]::Exists($path) -and [IO.FileInfo]::new($path).Length -ge 1MB) {
            [IO.File]::Delete($path + '.1')
            [IO.File]::Move($path, $path + '.1')
        }
        $line = ($entry | ConvertTo-Json -Compress) + [Environment]::NewLine
        [IO.File]::AppendAllText($path, $line, [Text.UTF8Encoding]::new($false))
    } catch { } # Diagnostic I/O must never interfere with the hook response.
}
$endpoint = "http://127.0.0.1:5137/native/v1/codex/hooks/$EventName"

function Get-LastAssistantText([string]$path) {
    if (-not $path -or -not (Test-Path -LiteralPath $path)) { return $null }
    $lines = @(Get-Content -LiteralPath $path -Tail 2000 -Encoding utf8)
    $parts = [System.Collections.Generic.List[string]]::new()
    for ($i = $lines.Count - 1; $i -ge 0; $i--) {
        try { $o = $lines[$i] | ConvertFrom-Json -Depth 64 } catch { continue }
        if ($o.isSidechain) { continue }
        if ($o.type -eq 'user') {
            $c = $o.message.content
            $isPrompt = ($c -is [string]) -or (@($c | Where-Object { $_.type -eq 'text' }).Count -gt 0)
            # Final message only (matches Codex): stop at the tool result before it, or at the prompt.
            if ($isPrompt -or $parts.Count -gt 0) { break }
            continue
        }
        if ($o.type -eq 'assistant') {
            $texts = @($o.message.content | Where-Object { $_.type -eq 'text' } | ForEach-Object { $_.text })
            for ($t = $texts.Count - 1; $t -ge 0; $t--) { $parts.Insert(0, $texts[$t]) }
        }
    }
    if ($parts.Count -eq 0) { return $null }
    return ($parts -join "`n`n").Trim()
}

try {
    $utf8 = [System.Text.UTF8Encoding]::new($false)
    [Console]::OutputEncoding = $utf8
    $reader = [System.IO.StreamReader]::new([Console]::OpenStandardInput(), $utf8, $false)
    try { $raw = $reader.ReadToEnd() } finally { $reader.Dispose() }
    $in = $raw | ConvertFrom-Json -AsHashtable -Depth 64

    $sessionId = [string]$in['session_id']
    if (-not $sessionId) { throw 'missing session_id' }
    $phase = 'state'
    # Keep turn IDs across adapter updates and changes of elevation.
    if (-not [IO.Path]::IsPathFullyQualified($env:LOCALAPPDATA)) { throw 'missing profile directory' }
    $stateDir = [IO.Path]::Combine($env:LOCALAPPDATA, 'FluxKnowledge', 'Hooks', 'state')
    if (-not $DryRun) { $null = [IO.Directory]::CreateDirectory($stateDir) }
    $key = $sessionId -replace '[^A-Za-z0-9_-]', '_'
    $turnFile = [IO.Path]::Combine($stateDir, $key)
    $previous = [IO.Path]::Combine($PSScriptRoot, 'state', $key)

    if ($EventName -eq 'UserPromptSubmit') {
        $turnId = [guid]::NewGuid().ToString()
        if (-not $DryRun) { Set-Content -LiteralPath $turnFile -Value $turnId -NoNewline -Encoding utf8 }
    }
    elseif ([IO.File]::Exists($turnFile)) { $turnId = [IO.File]::ReadAllText($turnFile).Trim() }
    elseif ([IO.File]::Exists($previous)) { $turnId = [IO.File]::ReadAllText($previous).Trim() }
    else { $turnId = [guid]::NewGuid().ToString() }

    $out = [ordered]@{
        session_id      = $sessionId
        turn_id         = $turnId
        hook_event_name = $EventName
        transcript_path = $in['transcript_path']
        model           = if ($in['model']) { [string]$in['model'] } else { 'claude-code' }
    }
    if (-not [string]::IsNullOrWhiteSpace([string]$in['cwd'])) { $out.cwd = [string]$in['cwd'] }
    $phase = 'mapping'
    switch ($EventName) {
        'UserPromptSubmit' {
            # Let the server skip oversized prompts. Truncation can split a UTF-16 pair.
            $p = [regex]::Replace([string]$in['prompt'], '(?s)<system-reminder>.*?</system-reminder>', ' ')
            $p = ([regex]::Replace($p, '\s+', ' ')).Trim()
            if (-not $p) { '{"continue":true}'; exit 0 }
            $out.prompt = $p
        }
        'PreCompact' { $out.trigger = $in['trigger']; $out.custom_instructions = $in['custom_instructions'] }
        'Stop' {
            $out.stop_hook_active = [bool]$in['stop_hook_active']
            $msg = [string]$in['last_assistant_message']
            if ([string]::IsNullOrWhiteSpace($msg)) { $msg = Get-LastAssistantText ([string]$in['transcript_path']) }
            if ([string]::IsNullOrWhiteSpace($msg)) { '{"continue":true}'; exit 0 }   # nothing to capture
            $out.last_assistant_message = $msg
        }
    }

    $body = $out | ConvertTo-Json -Depth 8 -Compress
    if ($DryRun) { $body; exit 0 }

    $phase = 'transport'
    $response = Invoke-RestMethod -Method Post -Uri $endpoint -ContentType 'application/json; charset=utf-8' `
        -Body $utf8.GetBytes($body) -TimeoutSec 12

    $phase = 'response'
    $result = [ordered]@{ continue = $true }
    if ($EventName -eq 'UserPromptSubmit') {
        $ctx = [string]$response.hookSpecificOutput.additionalContext
        if (-not [string]::IsNullOrWhiteSpace($ctx)) {
            $result.hookSpecificOutput = [ordered]@{ hookEventName = 'UserPromptSubmit'; additionalContext = $ctx }
        }
    }
    $sys = [string]$response.systemMessage
    if (-not [string]::IsNullOrWhiteSpace($sys)) { $result.systemMessage = ($sys -replace 'Native Codex hook', 'Flux hook') }
    $result | ConvertTo-Json -Compress -Depth 8
}
catch {
    if ($DryRun) { "ERROR: $phase $($_.Exception.GetType().FullName)"; exit 1 }
    Write-FluxHookFailure $_.Exception
    [ordered]@{ continue = $true; systemMessage = 'Flux hook unavailable; continuing.' } | ConvertTo-Json -Compress
}
exit 0
