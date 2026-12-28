# Companion step for a successful routine incremental release. Never execute adapter code.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SourceRoot,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Commit,
    [string]$InstallationRoot = 'I:\FluxKnowledge',
    [string]$ProfileRoot = [Environment]::GetFolderPath('UserProfile')
)
$ErrorActionPreference = 'Stop'
if (!$ProfileRoot -or ![IO.Path]::IsPathRooted($ProfileRoot)) { throw 'Missing user profile.' }
if (!$InstallationRoot -or ![IO.Path]::IsPathRooted($InstallationRoot)) { throw 'Missing installation root.' }
$target = Join-Path $InstallationRoot 'ClaudeCode\flux-hook.ps1'
$settings = Join-Path $ProfileRoot '.claude\settings.json'
foreach ($file in $target,$settings) {
    if (![IO.File]::Exists($file)) { return @{status='not-installed'} }
    for ($item=$file; $item; $item=[IO.Path]::GetDirectoryName($item)) {
        if ([IO.File]::GetAttributes($item) -band [IO.FileAttributes]::ReparsePoint) {
            return @{status='linked-path'}
        }
    }
}
$registration = [IO.File]::ReadAllText($settings) | ConvertFrom-Json
foreach ($event in 'UserPromptSubmit','PreCompact','Stop') {
    $command = 'pwsh -NoProfile -ExecutionPolicy Bypass -File "' + $target.Replace('\','/') + '" ' + $event
    $commands = @($registration.hooks.$event | ForEach-Object { $_.hooks } |
        Where-Object { $_.type -ceq 'command' -and $_.command -ceq $command })
    if ($commands.Count -ne 1) { return @{status='registration-mismatch'} }
}

$utf8 = [Text.UTF8Encoding]::new($false,$true)
function Get-AdapterDigest([string]$Text) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($utf8.GetBytes($Text))).Replace('-','') }
    finally { $sha.Dispose() }
}
if ([IO.FileInfo]::new($target).Length -gt 1MB) { return @{status='unmanaged-or-edited'} }
$previous = $utf8.GetString([IO.File]::ReadAllBytes($target))
$parts = $previous -split "\n",2
$prefix = '# FluxKnowledge managed SHA256 '
# Adopt only the reviewed pre-management adapter with local failure logging.
$legacy = (Get-AdapterDigest $previous) -ceq 'DB2B9D9978893B310CD12E8572245159FBDF88B58ED73D08EFB7D7B0A9859141'
if (!$legacy -and ($parts.Count -ne 2 -or !$parts[0].Equals(($prefix + (Get-AdapterDigest $parts[1])),[StringComparison]::Ordinal))) {
    return @{status='unmanaged-or-edited'}
}

# Read the exact release blob, even if the checkout has moved since publication.
$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
$start.WorkingDirectory = $SourceRoot
$start.Arguments = "--no-replace-objects cat-file blob " + $Commit + ":scripts/claude-code/flux-hook.ps1"
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$git = [Diagnostics.Process]::Start($start)
$buffer = [IO.MemoryStream]::new()
try {
    $errors = $git.StandardError.ReadToEndAsync()
    $copy = $git.StandardOutput.BaseStream.CopyToAsync($buffer)
    if (!$git.WaitForExit(10000)) { $git.Kill(); throw 'Timed out reading the release adapter.' }
    $copy.GetAwaiter().GetResult() | Out-Null
    if ($git.ExitCode -ne 0 -or !$buffer.Length -or $buffer.Length -gt 1MB) { throw 'Invalid release adapter.' }
    $body = $utf8.GetString($buffer.ToArray())
}
finally { $buffer.Dispose(); $git.Dispose() }
$digest = Get-AdapterDigest $body
if (!$legacy -and $body.Equals($parts[1], [StringComparison]::Ordinal)) { return @{status='current';sha256=$digest} }
$candidate = $prefix + $digest + [char]10 + $body
$id = [guid]::NewGuid().ToString('N')
$stage = "$target.$id.stage"
$backup = "$target.$id.previous"
try {
    [IO.File]::WriteAllText($stage,$candidate,$utf8)
    if (!$utf8.GetString([IO.File]::ReadAllBytes($target)).Equals($previous,[StringComparison]::Ordinal)) {
        return @{status='concurrent-change'}
    }
    [IO.File]::Replace($stage,$target,$backup)
    if (!$utf8.GetString([IO.File]::ReadAllBytes($target)).Equals($candidate,[StringComparison]::Ordinal)) {
        return @{status='verification-failed';backup=$backup}
    }
    if (!$utf8.GetString([IO.File]::ReadAllBytes($backup)).Equals($previous,[StringComparison]::Ordinal)) {
        # Preserve both versions if the user edited the file again during restoration.
        $displaced = "$target.$id.displaced"
        [IO.File]::Replace($backup,$target,$displaced)
        return @{status='concurrent-change';displaced=$displaced}
    }
    return @{status='updated';sha256=$digest;backup=$backup}
}
finally { if ([IO.File]::Exists($stage)) { [IO.File]::Delete($stage) } }
