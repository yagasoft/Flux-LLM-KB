[CmdletBinding()]
param([Parameter(Mandatory)][string]$SourceRoot)
$ErrorActionPreference = 'Stop'
$helper = Join-Path $SourceRoot 'scripts/deploy/update-claude-adapter.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) ('FluxClaudeAdapter-' + [guid]::NewGuid().ToString('N'))
$repo = Join-Path $root 'test repo'
$profileRoot = Join-Path $root 'test profile'
$appRoot = Join-Path $root 'installation'
$hooks = Join-Path $appRoot 'ClaudeCode'
$profileHooks = Join-Path $profileRoot '.claude/hooks/fluxknowledge'
$inactive = Join-Path $profileHooks 'flux-hook.ps1'
$target = Join-Path $hooks 'flux-hook.ps1'
$settings = Join-Path $profileRoot '.claude/settings.json'
$source = Join-Path $repo 'scripts/claude-code/flux-hook.ps1'
function Assert-AdapterTest($condition, $reason) { if (!$condition) { throw $reason } }
function Invoke-TestSync {
    & $helper -SourceRoot $repo -Commit $commit -ProfileRoot $profileRoot -InstallationRoot $appRoot
}
try {
    $null = [IO.Directory]::CreateDirectory($hooks)
    $null = [IO.Directory]::CreateDirectory($profileHooks)
    [IO.File]::WriteAllText($inactive, 'preserve this profile copy')
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($source))
    git init -q $repo
    if ($LASTEXITCODE) { throw 'Test repo init failed' }
    $definition = @{}
    foreach ($event in 'UserPromptSubmit','PreCompact','Stop') {
        $command = 'pwsh -NoProfile -ExecutionPolicy Bypass -File "' + $target.Replace('\','/') + '" ' + $event
        $definition[$event] = @(@{hooks=@(@{type='command';command=$command})})
    }
    $json = @{hooks=$definition} | ConvertTo-Json -Depth 10
    [IO.File]::WriteAllText($settings, $json)
    [IO.File]::WriteAllText($source, "throw 'release contents must not be executed'")
    git -C $repo -c core.autocrlf=false add scripts/claude-code/flux-hook.ps1
    git -C $repo -c user.name=Test -c user.email=test@example.invalid -c commit.gpgsign=false commit -qm initial
    if ($LASTEXITCODE) { throw 'Test commit failed' }
    $commit = git -C $repo rev-parse HEAD
    [IO.File]::WriteAllText($source, 'throw "dirty checkout"')
    Assert-AdapterTest ((Invoke-TestSync).status -eq 'not-installed') 'Missing adapter was installed'
    [IO.File]::WriteAllText($target, 'private edit')
    Assert-AdapterTest ((Invoke-TestSync).status -eq 'unmanaged-or-edited') 'Unmanaged adapter changed'
    $oldHash = (Get-FileHash -LiteralPath $target).Hash
    $old = "# FluxKnowledge managed SHA256 $oldHash" + [char]10 + 'private edit'
    [IO.File]::WriteAllText($target, $old)
    [IO.File]::WriteAllText($settings, $json.Replace('ps1\" Stop','ps1\" Other'))
    Assert-AdapterTest ((Invoke-TestSync).status -eq 'registration-mismatch') 'Unexpected registration changed'
    [IO.File]::WriteAllText($settings, $json)
    [IO.File]::WriteAllText($settings, $json.Replace($target.Replace('\','/'),$inactive.Replace('\','/')))
    Assert-AdapterTest ((Invoke-TestSync).status -eq 'registration-mismatch') 'Profile registration admitted'
    [IO.File]::WriteAllText($settings, $json)
    $originalAcl = (Get-Acl $target).Sddl.Replace('D:AI(', 'D:(')
    $result = Invoke-TestSync
    Assert-AdapterTest ($result.status -eq 'updated') 'Update failed'
    Assert-AdapterTest ([IO.File]::ReadAllText($target).EndsWith("throw 'release contents must not be executed'")) 'Wrong source bytes'
    Assert-AdapterTest ([IO.File]::ReadAllText($result.backup) -ceq $old) 'Backup mismatch'
    Assert-AdapterTest ((Invoke-TestSync).status -eq 'current') 'Reapplied identical bytes'
    [IO.File]::AppendAllText($target, 'updated by user')
    Assert-AdapterTest ((Invoke-TestSync).status -eq 'unmanaged-or-edited') 'Edit was overwritten'
    Assert-AdapterTest ([IO.File]::ReadAllText($target).EndsWith('updated by user')) 'Edit was lost'
    Assert-AdapterTest ([IO.File]::ReadAllText($settings) -ceq $json) 'Settings were rewritten'
    Assert-AdapterTest ([IO.File]::ReadAllText($inactive) -ceq 'preserve this profile copy') 'Profile copy changed'
    Assert-AdapterTest ((Get-Acl $target).Sddl.Replace('D:AI(', 'D:(') -ceq $originalAcl) 'Permissions changed'
    'Claude installation adapter update checks passed'
}
finally {
    if ((Resolve-Path -LiteralPath $root).Path -cne $root) { throw 'Unexpected cleanup path.' }
    Remove-Item -LiteralPath $root -Recurse -Force
}
