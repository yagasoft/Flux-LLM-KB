#Requires -Version 7.5
$ErrorActionPreference='Stop'
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
. (Join-Path $repo 'scripts/deploy/incremental-source-lifecycle-iis.ps1')
. (Join-Path $repo 'scripts/deploy/source-access-install-file.ps1')
Import-Module (Join-Path $repo 'scripts/deploy/incremental-hybrid-passage-rebuild.psm1') -Force
Import-Module (Join-Path $repo 'scripts/deploy/incremental-source-access-config.psm1') -Force

function Assert-Refused([scriptblock]$Action,[string]$Expected) {
    try { & $Action; throw 'Unexpected success' }
    catch { if ($_.Exception.Message -notmatch $Expected) { throw } }
}

$updater=Join-Path $repo 'scripts/deploy/update-native-iis-incremental.ps1'
$candidateInput=[IO.Path]::Combine($repo,'fixture-never-opened')
Assert-Refused { & $updater -ApplySourceLifecycleRelease -PlanOnly -Apply -SourceLifecycleCandidateRoot $candidateInput `
    -ExpectedSourceLifecycleDatabaseIdentity 'fixture' } 'source-lifecycle-release-exclusive-plan-or-apply-required'
Assert-Refused { & $updater -ApplySourceLifecycleRelease -Apply -SourceLifecycleCandidateRoot $candidateInput `
    -ExpectedSourceLifecycleDatabaseIdentity 'fixture' } 'source-lifecycle-release-exclusive-plan-or-apply-required'
Assert-Refused { & $updater -ApplySourceLifecycleRelease -PlanOnly -SourceLifecycleCandidateRoot $candidateInput `
    -ExpectedSourceLifecycleDatabaseIdentity 'fixture' -DisableSourceAccessRecovery } 'source-lifecycle-release-exclusive-plan-or-apply-required'
Assert-Refused { & $updater -ApplySourceLifecycleRelease -PlanOnly -SourceLifecycleCandidateRoot $candidateInput `
    -ExpectedSourceLifecycleDatabaseIdentity 'fixture' -ExpectedSourceLifecycleRecoveryToolCommit ('a' * 40) } 'source-lifecycle-release-exclusive-plan-or-apply-required'

$volumes=[string[]]@('E:','I:')
$direct='{"version":1,"volumesChecked":2,"approvedVolumes":["E:","I:"],"removedVolumes":[],"pipeName":null,"repairTransport":"Disabled","callerSid":"S-1-5-18"}'
Assert-SourceLifecycleTransportResponse $direct $volumes '' $true
$helper=$direct.Replace('"pipeName":null','"pipeName":"test-pipe"').Replace('"Disabled"','"NotApproved"')
Assert-SourceLifecycleTransportResponse $helper $volumes 'test-pipe' $false
foreach ($invalid in @(
    $direct.Replace('"version"','"Version"'),
    $direct.Replace('"volumesChecked":2','"volumesChecked":"2"'),
    $direct.Replace('"E:","I:"','"E:","E:"'),
    $direct.Replace('"removedVolumes":[]','"removedVolumes":null'),
    $direct.Replace('"pipeName":null,',''),
    $direct.Replace('"S-1-5-18"','"S-1-5-19"'))) {
    Assert-Refused {Assert-SourceLifecycleTransportResponse $invalid $volumes '' $true} 'source-lifecycle-held-journal-transport-unverified'
}
$duplicate=$direct.Insert($direct.Length-1,',"version":1')
Assert-Refused {Assert-SourceLifecycleTransportResponse $duplicate $volumes '' $true} 'Duplicate configuration property'

$work=[IO.Path]::GetFullPath((Join-Path $repo 'work'))
$root=[IO.Path]::GetFullPath((Join-Path $work ('source-lifecycle-test-'+[guid]::NewGuid().ToString('N'))))
$null=New-Item -ItemType Directory -Path $root
try {
    $holdPath=Join-Path $root 'deployment-validation-hold.json'
    $holdId='20261202T110000Z-0123456789ab'
    if ((Get-SourceLifecycleHoldState $holdPath $holdId) -cne 'Absent') {throw 'Hold absence not observed'}
    [IO.File]::WriteAllText($holdPath,('"'+$holdId+'"'))
    if ((Get-SourceLifecycleHoldState $holdPath $holdId) -cne 'Owned') {throw 'Exact hold owner not observed'}
    Assert-Refused { Get-SourceLifecycleHoldState $holdPath '20261202T110000Z-1123456789ab' } 'source-lifecycle-release-hold-not-owned'
    [IO.File]::WriteAllText($holdPath,('"'+$holdId+'"'+"\n"))
    Assert-Refused { Get-SourceLifecycleHoldState $holdPath $holdId } 'source-lifecycle-release-hold-not-owned'
    [IO.File]::Delete($holdPath)
    $null=New-Item -ItemType Directory -Path $holdPath
    Assert-Refused { Get-SourceLifecycleHoldState $holdPath $holdId } 'source-lifecycle-release-hold-path-unproved'

    $ownershipFixture=Join-Path $root 'appcmd-fixture.cmd'
    Set-Content -LiteralPath $ownershipFixture -Value @('@echo off','echo fixture/')
    Assert-SourceLifecycleExclusivePool $ownershipFixture 'fixture'
    Set-Content -LiteralPath $ownershipFixture -Value @('@echo off','echo fixture/','echo separate-site/app')
    Assert-Refused { Assert-SourceLifecycleExclusivePool $ownershipFixture 'fixture' } 'source-lifecycle-iis-pool-shared'
    Set-Content -LiteralPath $ownershipFixture -Value @('@echo off','echo fixture/','exit /b 1')
    Assert-Refused { Assert-SourceLifecycleExclusivePool $ownershipFixture 'fixture' } 'source-lifecycle-iis-pool-shared'

    $helperFixture=Join-Path $root 'helper'
    $journal=Join-Path $helperFixture 'journal'
    $null=New-Item -ItemType Directory -Path $journal
    Assert-SourceLifecycleRepairIntentsSettled $helperFixture
    $intent=Join-Path $journal (('a'*64)+'.json')
    Set-Content -LiteralPath $intent -Value 'unfinished'
    Assert-Refused {Assert-SourceLifecycleRepairIntentsSettled $helperFixture} 'source-lifecycle-per-file-permission-intents-unsettled'
    if ([IO.File]::ReadAllText($intent).TrimEnd() -cne 'unfinished') {throw 'A permission intent was changed'}
    [IO.File]::Move($intent,(Join-Path $helperFixture 'root-read-grant.pending.json'))
    Assert-Refused {Assert-SourceLifecycleRepairIntentsSettled $helperFixture} 'source-lifecycle-root-permission-intent-unsettled'

    $auditParent=Join-Path $root 'Recovery/IncrementalUpdates'
    $archiveParent=Join-Path $root 'Runtime/SourceLifecycleRolledBack'
    $oldPacket=Join-Path $auditParent $holdId
    $archivedPacket=Join-Path $archiveParent $holdId
    $receiptWorkspace=Join-Path $root 'Runtime/SourceLifecycleReceiptWork'
    $null=New-Item -ItemType Directory -Path $oldPacket,$archiveParent,$receiptWorkspace
    $leftover=Join-Path $receiptWorkspace 'abandoned-receipt.tmp'
    [IO.File]::WriteAllText($leftover,'foreign residue')
    $receipt=Join-Path $oldPacket 'source-lifecycle-release.json'
    Write-SourceLifecycleReceipt $receipt $receiptWorkspace ([ordered]@{Phase='RolledBack'})
    if (@(Get-ChildItem -LiteralPath $oldPacket -Force).Count -ne 1 -or
        @(Get-ChildItem -LiteralPath $receiptWorkspace -Force).Count -ne 1 -or [IO.File]::ReadAllText($leftover) -cne 'foreign residue') {
        throw 'Receipt publication left an audit-visible temporary file or changed foreign residue'
    }
    Assert-Refused {Move-SourceLifecyclePacket $oldPacket (Join-Path $archiveParent 'wrong-release') $holdId} 'source-lifecycle-packet-move-target-unproved'
    $null=New-Item -ItemType Directory -Path $archivedPacket
    Assert-Refused {Move-SourceLifecyclePacket $oldPacket $archivedPacket $holdId} 'source-lifecycle-packet-move-target-unproved'
    [IO.Directory]::Delete($archivedPacket)
    Move-SourceLifecyclePacket $oldPacket $archivedPacket $holdId
    if (@(Get-ChildItem -LiteralPath $auditParent -Force).Count -or
        (Get-Content -LiteralPath (Join-Path $archivedPacket 'source-lifecycle-release.json') -Raw | ConvertFrom-Json).Phase -cne 'RolledBack') {
        throw 'The predecessor audit namespace still includes the rolled-back packet, or its proof was lost'
    }

    $recovery=Join-Path $root 'release'
    $new=Join-Path $recovery 'Web'
    $live=Join-Path $root 'live'
    $previous="$live.fixture.previous"
    $staged="$live.fixture.candidate"
    $null=New-Item -ItemType Directory -Path $live,$new
    Set-Content -LiteralPath (Join-Path $live 'app.dll') -Value 'predecessor'
    Set-Content -LiteralPath (Join-Path $new 'app.dll') -Value 'candidate'
    $oldHash=Get-SourceLifecyclePayloadHash $live
    $newHash=Get-SourceLifecyclePayloadHash $new
    $null=New-Item -ItemType Directory -Path $staged
    Set-Content -LiteralPath (Join-Path $staged 'app.dll') -Value 'unexpected'
    Assert-Refused { Install-SourceLifecyclePayload Web $live $recovery fixture $oldHash $newHash } 'source-lifecycle-staged-payload-drift'
    if ((Get-SourceLifecyclePayloadHash $live) -cne $oldHash -or (Test-Path -LiteralPath $previous)) { throw 'Invalid stage replaced its predecessor' }

    Move-Item -LiteralPath $staged -Destination (Join-Path $root 'invalid-candidate')
    $interrupted=Join-Path $root 'interrupted'
    $null=New-Item -ItemType Directory -Path $interrupted
    [IO.File]::WriteAllText((Join-Path $interrupted 'app.dll'),'cand')
    Copy-SourceLifecyclePayload $new $interrupted $newHash -ResumeIncomplete
    if ((Get-SourceLifecyclePayloadHash $interrupted) -cne $newHash) {throw 'Known interrupted copy did not recover'}
    [IO.File]::WriteAllText((Join-Path $interrupted 'app.dll'),'foreign')
    Assert-Refused {Copy-SourceLifecyclePayload $new $interrupted $newHash -ResumeIncomplete} 'source-lifecycle-copy-interruption-unrecognised'
    if ([IO.File]::ReadAllText((Join-Path $interrupted 'app.dll')) -cne 'foreign') {throw 'Unknown destination was changed'}
    $linkedCopy=Join-Path $root 'linked-copy'
    $outside=Join-Path $root 'outside-copy.txt'
    $null=New-Item -ItemType Directory -Path $linkedCopy
    [IO.File]::WriteAllText($outside,'cand')
    $null=New-Item -ItemType HardLink -Path (Join-Path $linkedCopy 'app.dll') -Target $outside
    Assert-Refused {Copy-SourceLifecyclePayload $new $linkedCopy $newHash -ResumeIncomplete} 'Unsafe candidate file'
    if ([IO.File]::ReadAllText($outside) -cne 'cand') {throw 'A hard-linked file outside the copy was changed'}

    $copying="$staged.copying"
    $null=New-Item -ItemType Directory -Path $copying
    [IO.File]::WriteAllText((Join-Path $copying 'app.dll'),'cand')
    Install-SourceLifecyclePayload Web $live $recovery fixture $oldHash $newHash
    if ((Get-SourceLifecyclePayloadHash $live) -cne $newHash -or (Test-Path -LiteralPath $copying)) {
        throw 'Interrupted installed-payload copy did not recover'
    }
    [IO.Directory]::Move($live,(Join-Path $root 'verified-candidate'))
    [IO.Directory]::Move($previous,$live)
    Copy-SourceLifecyclePayload $new $staged $newHash
    [IO.Directory]::Move($live,$previous)
    Install-SourceLifecyclePayload Web $live $recovery fixture $oldHash $newHash
    Install-SourceLifecyclePayload Web $live $recovery fixture $oldHash $newHash
    if ((Get-SourceLifecyclePayloadHash $live) -cne $newHash -or (Get-SourceLifecyclePayloadHash $previous) -cne $oldHash) {
        throw 'Recovery from the rename boundary did not preserve both exact payloads'
    }
    Set-Content -LiteralPath (Join-Path $previous 'app.dll') -Value 'tampered'
    Assert-Refused { Install-SourceLifecyclePayload Web $live $recovery fixture $oldHash $newHash } 'source-lifecycle-installed-backup-unproved'
} finally {
    $resolved=(Resolve-Path -LiteralPath $root).Path
    if ([IO.Path]::GetDirectoryName($resolved) -ine $work -or [IO.Path]::GetFileName($resolved) -cnotmatch '^source-lifecycle-test-[a-f0-9]{32}$') {
        throw 'Unsafe fixture cleanup location'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
'Source lifecycle command admission and atomic payload recovery passed.'
