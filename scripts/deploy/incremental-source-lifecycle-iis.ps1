function Get-SourceLifecycleTextHash([string]$Text) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Text)))
}

function Assert-SourceLifecycleUnlinked([string]$Path) {
    if (![IO.Path]::IsPathFullyQualified($Path)) { throw 'source-lifecycle-absolute-path-required' }
    for ($current=[IO.Path]::GetFullPath($Path); $current; $current=[IO.Path]::GetDirectoryName($current)) {
        if ([IO.File]::GetAttributes($current) -band [IO.FileAttributes]::ReparsePoint) {
            throw "source-lifecycle-linked-path: $current"
        }
    }
}

function Get-SourceLifecycleFileHash([string]$Path) {
    Assert-SourceLifecycleUnlinked $Path
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

function Get-SourceLifecycleHoldState([string]$Path,[string]$ReleaseId) {
    $parent=[IO.Path]::GetDirectoryName($Path)
    Assert-SourceLifecycleUnlinked $parent
    $entries=@([IO.Directory]::EnumerateFileSystemEntries($parent,[IO.Path]::GetFileName($Path)))
    if ($entries.Count -eq 0) { return 'Absent' }
    if ($entries.Count -ne 1 -or $entries[0] -ine $Path) { throw 'source-lifecycle-release-hold-path-unproved' }
    $attributes=[IO.File]::GetAttributes($Path)
    if ($attributes -band ([IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Directory)) {
        throw 'source-lifecycle-release-hold-path-unproved'
    }
    $bytes=Get-SourceAccessConfigurationBytes $Path
    $expected=[Text.Encoding]::UTF8.GetBytes(($ReleaseId | ConvertTo-Json -Compress))
    if (![Linq.Enumerable]::SequenceEqual[byte]($bytes,$expected)) { throw 'source-lifecycle-release-hold-not-owned' }
    'Owned'
}

function Move-SourceLifecyclePacket([string]$Packet,[string]$Destination,[string]$ReleaseId) {
    $source=[IO.Path]::GetFullPath($Packet)
    $target=[IO.Path]::GetFullPath($Destination)
    if ($ReleaseId -cnotmatch '^\d{8}T\d{6}Z-[a-f0-9]{12}$' -or [IO.Path]::GetFileName($source) -cne $ReleaseId -or
        [IO.Path]::GetFileName($target) -cne $ReleaseId -or [IO.Path]::GetPathRoot($source) -ine [IO.Path]::GetPathRoot($target) -or
        (Test-Path -LiteralPath $target)) { throw 'source-lifecycle-packet-move-target-unproved' }
    Assert-SourceLifecycleUnlinked $source
    Assert-SourceLifecycleUnlinked ([IO.Path]::GetDirectoryName($target))
    [IO.Directory]::Move($source,$target)
}

function Open-SourceLifecyclePrivateParent([string]$Path,[byte[]]$Permissions) {
    Assert-SourceLifecycleUnlinked ([IO.Path]::GetDirectoryName($Path))
    if (Test-Path -LiteralPath $Path) {
        [FluxSourceAccessInstallFile]::OpenPrivateDirectory($Path)
    } else {
        [FluxSourceAccessInstallFile]::CreatePrivateDirectory($Path,$Permissions)
    }
}

function Write-SourceLifecycleReceipt([string]$Path,[string]$Workspace,$Value) {
    $name=[IO.Path]::GetFileName($Path)
    if ($name -cnotin @('source-lifecycle-plan.json','source-lifecycle-release.json','source-lifecycle-held-proof.json',
            'source-lifecycle-checkpoints.json') -or [IO.Path]::GetPathRoot($Workspace) -ine [IO.Path]::GetPathRoot($Path) -or
        [IO.Path]::GetDirectoryName($Path) -ieq $Workspace) { throw 'source-lifecycle-receipt-workspace-unproved' }
    Assert-SourceLifecycleUnlinked $Workspace
    Assert-SourceLifecycleUnlinked ([IO.Path]::GetDirectoryName($Path))
    $temporary=Join-Path $Workspace ($name+'.'+[Guid]::NewGuid().ToString('N')+'.tmp')
    $bytes=[Text.UTF8Encoding]::new($false).GetBytes(($Value | ConvertTo-Json -Depth 30 -Compress))
    try {
        $stream=[IO.FileStream]::new($temporary,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None,4096,[IO.FileOptions]::WriteThrough)
        try { $stream.Write($bytes); $stream.Flush($true) } finally { $stream.Dispose() }
        [IO.File]::Move($temporary,$Path,$true)
    } finally {
        if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
    }
}

function Get-SourceLifecyclePayloadHash([string]$Path) {
    Assert-SourceLifecycleUnlinked $Path
    Get-HybridPayloadFingerprint $Path
}

function Get-SourceLifecyclePermissionsHash([string]$Path) {
    $configModule=Get-Module -Name 'incremental-source-access-config'
    & $configModule {param($target) Get-DirectConfigurationPermissionsHash (Get-Acl -LiteralPath $target)} $Path
}

function Get-SourceLifecycleCheckoutCommit([string]$Checkout) {
    Assert-SourceLifecycleUnlinked $Checkout
    $root=@(& git -C $Checkout rev-parse --show-toplevel)
    if ($LASTEXITCODE -or $root.Count -ne 1 -or [IO.Path]::GetFullPath($root[0]) -ine $Checkout) {
        throw 'source-lifecycle-checkout-root-invalid'
    }
    $changes=@(& git -C $Checkout status --porcelain=v1 --untracked-files=all)
    if ($LASTEXITCODE -or $changes.Count) { throw 'source-lifecycle-clean-checkout-required' }
    $commit=@(& git -C $Checkout rev-parse HEAD)
    if ($LASTEXITCODE -or $commit.Count -ne 1 -or $commit[0] -cnotmatch '^[a-f0-9]{40}$') {
        throw 'source-lifecycle-checkout-commit-invalid'
    }
    $commit[0]
}

function Assert-SourceLifecycleResumeTool([string]$Checkout,[string]$Current,[string]$Original,[string]$Expected,[string]$Schema) {
    if (!$Expected) {
        if ($Current -cne $Original) { throw 'source-lifecycle-resume-tool-drift' }
        return
    }
    if ($Schema -cne 'New' -or $Current -cne $Expected -or $Original -cnotmatch '^[a-f0-9]{40}$') {
        throw 'source-lifecycle-recovery-tool-unreviewed'
    }
    $line=@(& git -C $Checkout rev-list --parents -n 1 $Current)
    if ($LASTEXITCODE -or $line.Count -ne 1 -or $line[0] -cne "$Current $Original") {
        throw 'source-lifecycle-recovery-tool-parent-unproved'
    }
    $allowed=@('scripts/deploy/update-native-iis-incremental.ps1','scripts/deploy/incremental-source-lifecycle-iis.ps1')
    $paths=@(& git -C $Checkout diff --name-only --no-renames $Original $Current)
    if ($LASTEXITCODE -or $paths.Count -ne $allowed.Count -or @($paths | Where-Object {$_ -cnotin $allowed}).Count) {
        throw 'source-lifecycle-recovery-tool-scope-unproved'
    }
}

function Get-SourceLifecycleCandidatePath([string]$Path,[string]$Checkout) {
    $candidate=[IO.Path]::GetFullPath($Path)
    if ($candidate -inotlike 'I:\*' -or $candidate -ilike 'I:\FluxKnowledge*' -or $candidate -ieq $Checkout) {
        throw 'source-lifecycle-candidate-must-be-external-to-installation'
    }
    Assert-SourceLifecycleUnlinked $candidate
    $candidate
}

function Assert-SourceLifecycleExclusivePool([string]$AppCmdPath,[string]$PoolName) {
    $owners=@(& $AppCmdPath list app "/apppool.name:$PoolName" /text:app.name)
    if ($LASTEXITCODE -ne 0 -or $owners.Count -ne 1 -or $owners[0] -cne ($PoolName+'/')) {
        throw 'source-lifecycle-iis-pool-shared'
    }
}

function Assert-SourceLifecycleRepairIntentsSettled([string]$Root) {
    Assert-SourceLifecycleUnlinked $Root
    if (@([IO.Directory]::EnumerateFileSystemEntries($Root,'root-read-grant.pending.json')).Count) {
        throw 'source-lifecycle-root-permission-intent-unsettled'
    }
    $journal=Join-Path $Root 'journal'
    Assert-SourceLifecycleUnlinked $journal
    # The broker's journal contains only outstanding ACL-write intents. Its
    # normal success path removes the intent after confirming the descriptor.
    $pending=[IO.Directory]::EnumerateFileSystemEntries($journal).GetEnumerator()
    try {
        if ($pending.MoveNext()) { throw 'source-lifecycle-per-file-permission-intents-unsettled' }
    } finally { $pending.Dispose() }
}

function Get-SourceLifecycleIisBinding {
    $manager=New-IncrementalIisServerManager
    try {
        $pool=$manager.ApplicationPools[$SiteName]
        $site=$manager.Sites[$SiteName]
        if (!$pool -or !$site) { throw 'source-lifecycle-canonical-iis-missing' }
        $application=$site.Applications['/']
        if ($site.Applications.Count -ne 1 -or !$application -or $application.ApplicationPoolName -cne $SiteName -or
            $application.VirtualDirectories.Count -ne 1 -or !$application.VirtualDirectories['/']) {
            throw 'source-lifecycle-canonical-iis-application-changed'
        }
        Assert-CanonicalPath $application.VirtualDirectories['/'].PhysicalPath $CanonicalDeployRoot 'source-lifecycle-canonical-iis-path-changed'
        $binding=@($site.Bindings)
        if ($pool.ProcessModel.IdentityType.ToString() -cne 'LocalSystem' -or $site.State.ToString() -cne 'Started' -or
            $binding.Count -ne 1 -or $binding[0].Protocol -cne 'http' -or $binding[0].BindingInformation -cne '127.0.0.1:5137:') {
            throw 'source-lifecycle-canonical-localsystem-iis-required'
        }
        Assert-SourceLifecycleExclusivePool (Join-Path $env:SystemRoot 'System32/inetsrv/appcmd.exe') $SiteName
        [ordered]@{Identity='LocalSystem'; Site=$SiteName; App=$CanonicalDeployRoot; Binding=$binding[0].BindingInformation;
            StartMode=[string]$pool.StartMode; IdleTimeout=$pool.ProcessModel.IdleTimeout.ToString();
            Preload=[bool]$application.GetAttributeValue('preloadEnabled')}
    } finally { $manager.Dispose() }
}

function Get-SourceLifecycleOperatorTask([string]$Root) {
    $name='FluxKnowledge.SourceJournalOperator'
    $launcher=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'PowerShell/7/pwsh.exe'
    $arguments='-NoLogo -NoProfile -NonInteractive -File "'+(Join-Path $Root 'run-source-journal-allowlist-operator.ps1')+'" -BindingPath "'+(Join-Path $Root 'binding.json')+'"'
    $task=Get-ScheduledTask -TaskPath '\' -TaskName $name -ErrorAction Stop
    $scheduler=New-Object -ComObject 'Schedule.Service'
    $scheduler.Connect()
    $registered=$scheduler.GetFolder('\').GetTask($name)
    $security=$registered.GetSecurityDescriptor(7)
    $descriptor=[Security.AccessControl.RawSecurityDescriptor]::new($security)
    $bytes=[byte[]]::new($descriptor.BinaryLength)
    $descriptor.GetBinaryForm($bytes,0)
    [FluxSourceAccessInstallFile]::ValidateDescriptor($bytes,$false)
    if (@($descriptor.DiscretionaryAcl | Where-Object {$_.SecurityIdentifier.Value -cnotin @('S-1-5-18','S-1-5-32-544')}).Count -or
        $task.Principal.UserId -cnotin @('SYSTEM','S-1-5-18') -or $task.Principal.LogonType -cne 'ServiceAccount' -or
        $task.Principal.RunLevel -cne 'Highest' -or @($task.Actions).Count -ne 1 -or $task.Actions[0].Execute -ine $launcher -or
        $task.Actions[0].Arguments -cne $arguments -or $task.Actions[0].WorkingDirectory -ine $Root -or
        $task.Settings.MultipleInstances -cne 'IgnoreNew') { throw 'source-lifecycle-operator-task-binding-invalid' }
    $xml=[xml]$registered.Xml
    $enabled=$xml.SelectSingleNode("//*[local-name()='Settings']/*[local-name()='Enabled']")
    if ($enabled) { $null=$enabled.ParentNode.RemoveChild($enabled) }
    [ordered]@{Name=$name; Launcher=$launcher; Arguments=$arguments; Enabled=[bool]$registered.Enabled;
        Running=[bool]($registered.State -in @(2,4) -or $registered.GetInstances(0).Count -gt 0);
        Sha256=(Get-SourceLifecycleTextHash ($xml.OuterXml+'|'+$security))}
}

function Get-SourceLifecycleOperatorProcesses($Task) {
    foreach ($row in @(Get-CimInstance Win32_Process -Filter "Name='pwsh.exe'" -OperationTimeoutSec 5 -ErrorAction Stop)) {
        if (!$row.ExecutablePath -or !$row.CommandLine) {
            $observed=@(Get-CimInstance Win32_Process -Filter "Name='pwsh.exe' AND ProcessId=$([uint32]$row.ProcessId)" -OperationTimeoutSec 5 -ErrorAction Stop)
            if ($observed.Count -eq 0) { continue }
            if ($observed.Count -ne 1 -or !$observed[0].ExecutablePath -or !$observed[0].CommandLine) {
                throw 'source-lifecycle-operator-process-inventory-incomplete'
            }
            $row=$observed[0]
        }
        if ($row.CommandLine -inotlike '*run-source-journal-allowlist-operator.ps1*') { continue }
        if ($row.CommandLine -cnotlike "*$($Task.Arguments)") {
            if ($row.CommandLine -ilike '*I:\FluxKnowledgeSourceJournalOperator\*') {throw 'source-lifecycle-operator-process-binding-invalid'}
            continue
        }
        $owner=Invoke-CimMethod -InputObject $row -MethodName GetOwnerSid -OperationTimeoutSec 5 -ErrorAction Stop
        if ($row.ExecutablePath -ine $Task.Launcher -or $owner.ReturnValue -ne 0 -or $owner.Sid -cne 'S-1-5-18') {
            throw 'source-lifecycle-operator-process-binding-invalid'
        }
        $row
    }
}

function Get-SourceLifecycleConfigurationHash([string]$Path) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData((Get-SourceAccessConfigurationBytes $Path)))
}

function Get-SourceLifecycleCheckpointHash([string]$ConnectionString) {
    $connection=[Data.SqlClient.SqlConnection]::new($ConnectionString)
    try {
        $connection.Open()
        $command=$connection.CreateCommand()
        try {
            $command.CommandTimeout=20
            $command.CommandText=@'
SELECT CONVERT(varchar(64), HASHBYTES('SHA2_256', CONVERT(varbinary(max),
    COALESCE((SELECT * FROM [dbo].[SourceVolumeJournalCheckpoints]
        ORDER BY [VolumeIdentity] FOR JSON PATH, INCLUDE_NULL_VALUES), N'[]') + N'|' +
    COALESCE((SELECT [SourceRootId],[VolumeIdentity],[PolicyFingerprint],[BaselineEpoch],[BaselineStartUsn],
            [CoveredUsn],[Generation],[NamespaceGeneration],[UnresolvedThroughUsn] FROM [dbo].[SourceRootScanStates]
        ORDER BY [SourceRootId] FOR JSON PATH, INCLUDE_NULL_VALUES), N'[]'))), 2);
'@
            $hash=$command.ExecuteScalar()
            if ($hash -cnotmatch '^[A-F0-9]{64}$') { throw 'source-lifecycle-checkpoint-observation-invalid' }
            $hash
        } finally { $command.Dispose() }
    } finally { $connection.Dispose() }
}

function Test-SourceLifecycleCopyPrefix([string]$Partial,[string]$Reviewed) {
    # A matching hard link is not owned by this copy. The existing native
    # reader also rejects placeholders, reparse points and mismatched paths.
    $written=[FluxSourceAccessInstallFile]::Read($Partial,[long]::MaxValue)
    try {
        $original=[IO.File]::Open($Reviewed,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        try {
            if ($written.Length -gt $original.Length) { return $false }
            $writtenHash=[Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
            $originalHash=[Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
            try {
                $buffer=[byte[]]::new(262144)
                $remaining=$written.Length
                while ($remaining -gt 0) {
                    $count=[int][Math]::Min($remaining,$buffer.Length)
                    $written.ReadExactly($buffer,0,$count)
                    $writtenHash.AppendData($buffer,0,$count)
                    $original.ReadExactly($buffer,0,$count)
                    $originalHash.AppendData($buffer,0,$count)
                    $remaining-=$count
                }
                [Linq.Enumerable]::SequenceEqual[byte]($writtenHash.GetHashAndReset(),$originalHash.GetHashAndReset())
            } finally { $originalHash.Dispose(); $writtenHash.Dispose() }
        } finally { $original.Dispose() }
    } finally { $written.Dispose() }
}

function Copy-SourceLifecyclePayload([string]$From,[string]$To,[string]$Expected,[switch]$ResumeIncomplete) {
    $exists=Test-Path -LiteralPath $To
    if ((Get-SourceLifecyclePayloadHash $From) -cne $Expected -or ($exists -and !$ResumeIncomplete)) {
        throw 'source-lifecycle-copy-precondition-failed'
    }
    Assert-SourceLifecycleUnlinked ([IO.Path]::GetDirectoryName($To))
    if (!$exists) {
        $null=New-Item -ItemType Directory -Path $To -ErrorAction Stop
    } else {
        Assert-SourceLifecycleUnlinked $To
        if (!(Test-Path -LiteralPath $To -PathType Container)) { throw 'source-lifecycle-copy-interruption-unrecognised' }
        foreach ($item in Get-ChildItem -LiteralPath $To -Recurse -Force) {
            Assert-SourceLifecycleUnlinked $item.FullName
            $reviewed=Join-Path $From ([IO.Path]::GetRelativePath($To,$item.FullName))
            if ($item.PSIsContainer) {
                if (!(Test-Path -LiteralPath $reviewed -PathType Container)) { throw 'source-lifecycle-copy-interruption-unrecognised' }
            } elseif (!(Test-Path -LiteralPath $reviewed -PathType Leaf) -or !(Test-SourceLifecycleCopyPrefix $item.FullName $reviewed)) {
                throw 'source-lifecycle-copy-interruption-unrecognised'
            }
        }
    }
    # Recovery-tree writes must remain in the writer process. An exited writer
    # must not leave a copy child that could outlive the audit's owner proof.
    foreach ($item in Get-ChildItem -LiteralPath $From -Recurse -Force) {
        Assert-SourceLifecycleUnlinked $item.FullName
        $target=Join-Path $To ([IO.Path]::GetRelativePath($From,$item.FullName))
        if ($item.PSIsContainer) {
            $null=[IO.Directory]::CreateDirectory($target)
        } else {
            $null=[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            if (![IO.File]::Exists($target) -or [IO.FileInfo]::new($target).Length -ne $item.Length) {
                $reviewed=[IO.File]::Open($item.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
                try {
                    $mode=if ([IO.File]::Exists($target) -and $ResumeIncomplete) {[IO.FileMode]::Append}else{[IO.FileMode]::CreateNew}
                    $output=[IO.FileStream]::new($target,$mode,[IO.FileAccess]::Write,[IO.FileShare]::None,131072,[IO.FileOptions]::WriteThrough)
                    try {
                        $reviewed.Position=$output.Length
                        $reviewed.CopyTo($output)
                        $output.Flush($true)
                    } finally { $output.Dispose() }
                } finally { $reviewed.Dispose() }
            }
        }
    }
    if ((Get-SourceLifecyclePayloadHash $To) -cne $Expected) {
        throw 'source-lifecycle-copy-unverified'
    }
}

function Install-SourceLifecyclePayload([string]$Role,[string]$Live,[string]$Recovery,
    [string]$ReleaseId,[string]$Before,[string]$After) {
    $old="$Live.$ReleaseId.previous"
    $staged="$Live.$ReleaseId.candidate"
    $copying="$staged.copying"
    if (Test-Path -LiteralPath $Live) {
        $liveHash=Get-SourceLifecyclePayloadHash $Live
        if ($liveHash -ceq $After) {
            if ((Get-SourceLifecyclePayloadHash $old) -cne $Before -or (Test-Path -LiteralPath $staged) -or (Test-Path -LiteralPath $copying)) {
                throw "source-lifecycle-installed-backup-unproved: $Role"
            }
            return
        }
        if ($liveHash -cne $Before -or (Test-Path -LiteralPath $old)) { throw "source-lifecycle-installed-payload-drift: $Role" }
        if (!(Test-Path -LiteralPath $staged)) {
            Copy-SourceLifecyclePayload (Join-Path $Recovery $Role) $copying $After -ResumeIncomplete
            if ((Get-SourceLifecyclePermissionsHash $copying) -cne (Get-SourceLifecyclePermissionsHash $Live)) {
                Set-Acl -LiteralPath $copying -AclObject (Get-Acl -LiteralPath $Live)
            }
            [IO.Directory]::Move($copying,$staged)
        }
        if ((Test-Path -LiteralPath $copying) -or (Get-SourceLifecyclePayloadHash $staged) -cne $After -or
            (Get-SourceLifecyclePermissionsHash $staged) -cne (Get-SourceLifecyclePermissionsHash $Live)) {
            throw "source-lifecycle-staged-payload-drift: $Role"
        }
        [IO.Directory]::Move($Live,$old)
    }
    if ((Test-Path -LiteralPath $copying) -or (Get-SourceLifecyclePayloadHash $old) -cne $Before -or (Get-SourceLifecyclePayloadHash $staged) -cne $After -or
        (Get-SourceLifecyclePermissionsHash $old) -cne (Get-SourceLifecyclePermissionsHash $staged)) {
        throw "source-lifecycle-install-interrupted-payload-unproved: $Role"
    }
    [IO.Directory]::Move($staged,$Live)
    if ((Get-SourceLifecyclePayloadHash $Live) -cne $After) { throw "source-lifecycle-install-unverified: $Role" }
}

function Assert-SourceLifecycleTransportResponse([string]$Json,[string[]]$Volumes,[string]$Pipe,[bool]$Direct) {
    $data=ConvertFrom-UniqueConfigurationJson ([Text.Encoding]::UTF8.GetBytes($Json))
    $keys=@('version','volumesChecked','approvedVolumes','removedVolumes','pipeName','callerSid','repairTransport')
    $expected=[Collections.Generic.HashSet[string]]::new($Volumes,[StringComparer]::OrdinalIgnoreCase)
    if ($data.Count -ne $keys.Count -or @($data.Keys | Where-Object {$_ -cnotin $keys}).Count -or
        ($data['version'] -isnot [int] -and $data['version'] -isnot [long]) -or $data['version'] -ne 1 -or
        ($data['volumesChecked'] -isnot [int] -and $data['volumesChecked'] -isnot [long]) -or $data['volumesChecked'] -ne $expected.Count -or
        $data['approvedVolumes'] -isnot [array] -or $data['approvedVolumes'].Count -ne $expected.Count -or
        @($data['approvedVolumes'] | Where-Object {$_ -isnot [string]}).Count -or
        !$expected.SetEquals([string[]]$data['approvedVolumes']) -or $data['removedVolumes'] -isnot [array] -or $data['removedVolumes'].Count -ne 0 -or
        ($null -ne $data['pipeName'] -and $data['pipeName'] -isnot [string]) -or [string]$data['pipeName'] -cne $Pipe -or
        $data['callerSid'] -isnot [string] -or $data['callerSid'] -cne 'S-1-5-18' -or $data['repairTransport'] -isnot [string] -or
        $data['repairTransport'] -cne $(if($Direct){'Disabled'}else{'NotApproved'})) {
        throw 'source-lifecycle-held-journal-transport-unverified'
    }
}

function Assert-SourceLifecycleHeldTransport([string]$Origin,[string[]]$Volumes,[string]$Pipe,[bool]$Direct) {
    $route=if($Direct){'/health/source-journal-direct'}else{'/health/source-journal-helper'}
    $response=Invoke-FixedLoopbackProbe -Uri ($Origin+$route) -TimeoutSeconds 12
    try { Assert-SourceLifecycleTransportResponse ($response.Content.ReadAsStringAsync().GetAwaiter().GetResult()) $Volumes $Pipe $Direct }
    finally { $response.Dispose() }
}

function Assert-SourceLifecycleOperatorSettled($OwnerModule,$Binding,[string]$Root) {
    & $OwnerModule {
        param($binding,$root)
        if (Test-Path -LiteralPath (Join-Path $root 'refresh-pending.json')) { throw 'source-lifecycle-operator-refresh-unsettled' }
        foreach ($entry in Get-ChildItem -LiteralPath $binding.ReceiptDirectory -File -Filter '*.json') {
            if ($entry.Name -notmatch '^(http|source-journal-allowlist)-[0-9a-f-]{36}\.json$') { continue }
            $record=ConvertFrom-UniqueConfigurationJson (Read-AllowlistFile $entry.FullName 2097152 -Private)
            $terminal=if ($entry.Name.StartsWith('http-')) { @('succeeded','rejected','rolled-back') } else { @('Completed','Reverted') }
            if ($record.Status -cin $terminal) { continue }
            if ($entry.Name.StartsWith('http-') -and
                (Get-ConfiguredSourceJournalAllowlistResult -Binding $binding -OperationId ([guid]$record.OperationId) `
                    -ExpectedApprovedVolumes $record.ExpectedApprovedVolumes -ApprovedVolumes $record.ApprovedVolumes)) { continue }
            throw 'source-lifecycle-operator-operation-unsettled'
        }
    } $Binding $Root
}

function Invoke-IncrementalSourceLifecycleRelease {
    param([string]$CandidateRoot,[string]$DatabaseIdentity,[string]$PlanSha256,[string]$ResumeId,[string]$RecoveryToolCommit,[switch]$Execute)
    if ($PSVersionTable.PSVersion -lt [version]'7.5' -or !$IsWindows) { throw 'source-lifecycle-pwsh-7.5-on-windows-required' }
    Import-Module WebAdministration -ErrorAction Stop
    Import-Module (Join-Path $PSScriptRoot 'incremental-source-lifecycle-release.psm1') -ErrorAction Stop
    $configModule=Import-Module (Join-Path $PSScriptRoot 'incremental-source-access-config.psm1') -PassThru -ErrorAction Stop
    $operatorModule=Import-Module (Join-Path $PSScriptRoot 'source-journal-allowlist-activation.psm1') -PassThru -ErrorAction Stop
    $checkout=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
    $commit=Get-SourceLifecycleCheckoutCommit $checkout
    $sql=Get-DeploymentSqlConnectionString
    $sqlBytes=Read-SourceLifecycleMigrationSql
    $contract=Get-SourceLifecycleMigrationContract
    $operatorRoot='I:\FluxKnowledgeSourceJournalOperator'
    $helperTaskName='FluxKnowledge.SourceAccess'
    $releaseId=if ($ResumeId) {$ResumeId}else{[DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ')+'-'+[Guid]::NewGuid().ToString('N').Substring(0,12)}
    $activePacket=Join-Path $IncrementalRecoveryRoot $releaseId
    $recovery=$activePacket
    $runtimeParent=Split-Path -Parent $ValidationHoldPath
    $rollbackArchive=Join-Path $runtimeParent 'SourceLifecycleRolledBack'
    $rolledBackPacket=Join-Path $rollbackArchive $releaseId
    $preparationRoot=Join-Path $runtimeParent 'SourceLifecyclePreparing'
    $preparationPacket=Join-Path $preparationRoot $releaseId
    $receiptWorkspace=Join-Path $runtimeParent 'SourceLifecycleReceiptWork'
    $configPath=Join-Path $CanonicalLiveRoot 'Config/appsettings.Production.json'
    $companionConfig=Join-Path (Split-Path -Parent $InteractiveHostRoot) 'appsettings.Production.json'
    $backupPath="$configPath.$releaseId.previous"
    $payloads=[ordered]@{Web=$CanonicalDeployRoot;OutlookHost=$InteractiveHostRoot;Cli=(Join-Path $SourceJournalHelperRoot 'payload')}
    $hold={Assert-HybridDeploymentHoldOwner -Path $ValidationHoldPath -ReleaseId $releaseId}
    $readDb={Get-SourceJournalDatabaseState -ConnectionString $sql}
    $readSchema={Get-SourceLifecycleMigrationStateKind (& $readDb) $DatabaseIdentity}
    $readReleaseHold={Get-SourceLifecycleHoldState $ValidationHoldPath $releaseId}
    $gate=[Threading.Mutex]::new($false,'Global\FluxKnowledge.IncrementalIisUpdate.v1')
    $managerOwned=$false
    $directoryLease=$null
    $receiptLease=$null
    $writer=$null
    $native=$null
    $operatorExitHandles=[Collections.Generic.List[Diagnostics.Process]]::new()
    $operation=@{Released=$null;Phase='';ReleaseProofSha256='';ValidatedBoundary='';Packet=$recovery}
    try {
        if ($Execute) {
            try { $managerOwned=$gate.WaitOne(0) } catch [Threading.AbandonedMutexException] { $managerOwned=$true }
            if (!$managerOwned) { throw 'source-lifecycle-deployment-busy' }
        }
        $packetChoices=@(@($activePacket,$rolledBackPacket,$preparationPacket) | Where-Object {Test-Path -LiteralPath $_})
        if ($packetChoices.Count -gt 1 -or (!$ResumeId -and $packetChoices.Count)) {
            throw 'source-lifecycle-release-archive-location-ambiguous'
        }
        if ($ResumeId) {
            if ($packetChoices.Count -ne 1) { throw 'source-lifecycle-release-archive-not-found' }
            $recovery=$packetChoices[0]
            $operation.Packet=$recovery
        }
        $planPath=Join-Path $recovery 'source-lifecycle-plan.json'
        $statePath=Join-Path $recovery 'source-lifecycle-release.json'
        $checkpointPath=Join-Path $recovery 'source-lifecycle-checkpoints.json'
        $releaseProofPath=Join-Path $recovery 'source-lifecycle-held-proof.json'
        $prepareCopies=!$ResumeId
        if ($ResumeId) {
            $directoryLease=[FluxSourceAccessInstallFile]::OpenPrivateDirectory($recovery)
            $planBytes=Get-SourceAccessConfigurationBytes $planPath
            $actualPlanHash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($planBytes))
            if ($actualPlanHash -cne $PlanSha256) { throw 'source-lifecycle-resume-plan-drift' }
            $plan=ConvertFrom-UniqueConfigurationJson $planBytes
            $record=if (Test-Path -LiteralPath $statePath) {
                ConvertFrom-UniqueConfigurationJson (Get-SourceAccessConfigurationBytes $statePath)
            } else { @{Phase='Preparing';ReleaseId=$releaseId;PlanSha256=$actualPlanHash} }
            $schemaKind=& $readSchema
            $allowedPhase=if ($schemaKind -ceq 'Old') {@('Preparing','Prepared','MigrationAttempted','RollbackReleaseAttempted','RolledBack')}else{
                @('MigrationAttempted','MigrationConfirmed','CandidateHeld','ReleaseAttempted')
            }
            Assert-SourceLifecycleResumeTool $checkout $commit $plan.Commit $RecoveryToolCommit $schemaKind
            if ($plan.Version -ne 1 -or $record.ReleaseId -cne $releaseId -or $record.PlanSha256 -cne $actualPlanHash -or
                $record.Phase -cnotin $allowedPhase -or
                $plan.DatabaseIdentity -cne $DatabaseIdentity -or $plan.UpSha256 -cne $contract.UpSha256 -or
                $plan.SchemaContractSha256 -cne $contract.SchemaSqlSha256) {
                throw 'source-lifecycle-resume-boundary-unproved'
            }
            $operation.Phase=$record.Phase
            $holdState=& $readReleaseHold
            if ($record.Phase -cin @('ReleaseAttempted','RollbackReleaseAttempted','RolledBack')) {
                if ($record.ReleaseProofSha256 -isnot [string] -or $record.ReleaseProofSha256 -cnotmatch '^[A-F0-9]{64}$') {
                    throw 'source-lifecycle-resume-held-proof-binding-required'
                }
                $operation.ReleaseProofSha256=$record.ReleaseProofSha256
                if ($record.Phase -ceq 'RolledBack' -and $holdState -cne 'Absent') {throw 'source-lifecycle-rollback-disposition-unproved'}
            } elseif ($record.Phase -cin @('Preparing','Prepared') -and $holdState -ceq 'Absent') {
                $prepareCopies=$true
            } elseif ($holdState -cne 'Owned' -or $record.Phase -ceq 'Preparing') {
                throw 'source-lifecycle-resume-owned-hold-required'
            }
            if (($recovery -ieq $rolledBackPacket -and $record.Phase -cne 'RolledBack') -or
                ($recovery -ieq $preparationPacket -and (!$prepareCopies -or $record.Phase -cne 'Preparing')) -or
                ($CandidateRoot -and !$prepareCopies)) {
                throw 'source-lifecycle-resume-copy-or-disposition-boundary-unproved'
            }
            $currentConfigHash=Get-SourceLifecycleConfigurationHash $configPath
            if ($currentConfigHash -cne $plan.Config.Before -and $currentConfigHash -cne $plan.Config.After) {
                throw 'source-lifecycle-resume-config-unrecognised'
            }
            $config=New-SourceJournalDirectConfigurationChange -Path $(if($currentConfigHash -ceq $plan.Config.Before){$configPath}else{$backupPath}) `
                -ExpectedBeforeSha256 $plan.Config.Before
            $config.Path=$configPath
            $config.Attempted=($currentConfigHash -ceq $plan.Config.After)
        } else {
            if (Test-Path -LiteralPath $ValidationHoldPath) { throw 'source-lifecycle-existing-hold-refused' }
            Assert-IncrementalIisPreflight
            Assert-SourceLifecycleUnlinked $IncrementalRecoveryRoot
            Assert-HybridGpuDrainPreflight -ConnectionString $sql
            $db=& $readDb
            if ((Get-SourceLifecycleMigrationStateKind $db $DatabaseIdentity) -cne 'Old' -or !$db.CanAlter) {
                throw 'source-lifecycle-alter-capable-exact-predecessor-required'
            }
            $candidate=Get-SourceLifecycleCandidatePath $CandidateRoot $checkout
            $web=Join-Path $candidate 'Web'
            $outlook=Join-Path $candidate 'OutlookHost'
            Test-ApplicationPayload $web
            Test-InteractiveHostPayload $outlook
            Assert-RepositoryRecoveryCandidateCommit $web $commit
            Assert-RepositoryRecoveryCandidateCommit $outlook $commit
            $config=New-SourceJournalDirectConfigurationChange -Path $configPath `
                -ExpectedBeforeSha256 (Get-SourceLifecycleConfigurationHash $configPath)
            $operator=Get-SourceLifecycleOperatorTask $operatorRoot
            $helper=Get-SourceJournalHelperTaskObservation -InstallRoot $SourceJournalHelperRoot -TaskName $helperTaskName
            if (!$operator.Enabled -or !$operator.Running -or @(Get-SourceLifecycleOperatorProcesses $operator).Count -ne 1 -or
                !$helper.Enabled -or !$helper.Running) { throw 'source-lifecycle-running-predecessor-services-required' }
            $companion=Get-RepositoryRecoveryTaskObservation
            $before=[ordered]@{}
            foreach ($role in $payloads.Keys) { $before[$role]=Get-SourceLifecyclePayloadHash $payloads[$role] }
            $payloadAcls=[ordered]@{}
            foreach ($role in @('Web','OutlookHost')) {
                $payloadAcls[$role]=Get-SourceLifecyclePermissionsHash $payloads[$role]
            }
            $candidateHashes=[ordered]@{Web=(Get-SourceLifecyclePayloadHash $web); OutlookHost=(Get-SourceLifecyclePayloadHash $outlook)}
            if ($candidateHashes.Web -ceq $before.Web -or $candidateHashes.OutlookHost -ceq $before.OutlookHost) {
                throw 'source-lifecycle-both-payloads-must-be-successors'
            }
            $operatorPackage=[ordered]@{}
            foreach ($name in @((Import-PowerShellDataFile (Join-Path $PSScriptRoot 'source-journal-allowlist-package.psd1')).Files)+'binding.json') {
                if ($name -cnotmatch '^[A-Za-z0-9][A-Za-z0-9.-]+\.(ps1|psm1|cs|sql|json)$') {
                    throw 'source-lifecycle-operator-package-name-invalid'
                }
                $operatorPackage[$name]=Get-SourceLifecycleFileHash (Join-Path $operatorRoot $name)
            }
            $helperPolicies=[ordered]@{}
            foreach ($name in @('policy.json','journal-policy.json','root-read-plan.json')) {
                $helperPolicies[$name]=Get-SourceLifecycleFileHash (Join-Path $SourceJournalHelperRoot $name)
            }
            $plan=[ordered]@{Version=1;Commit=$commit;Iis=(Get-SourceLifecycleIisBinding);DatabaseIdentity=$DatabaseIdentity;
                Predecessor=$contract.Baseline;Target=$contract.Target;Migrations=@($contract.Migrations);UpSha256=$contract.UpSha256;
                SchemaContractSha256=$contract.SchemaSqlSha256;Before=$before;Candidate=$candidateHashes;PayloadAcls=$payloadAcls;
                Config=[ordered]@{Before=$config.BeforeHash;After=$config.AfterHash;Acl=$config.BeforePermissionsSha256;
                    ApprovedVolumes=@($config.ApprovedVolumes);JournalPipe=$config.PriorJournalPipe;RepairPipe=$config.PriorRepairPipe;
                    OperatorOrigin=$config.PriorOperatorOrigin};
                Companion=[ordered]@{Task=$companion.IdentityHash;Launcher=$companion.LauncherSha256;Enabled=[bool]$companion.Enabled;
                    Config=(Get-SourceLifecycleFileHash $companionConfig)};
                Helper=[ordered]@{Task=$helper.DefinitionSha256;Security=$helper.SecuritySha256;Policies=$helperPolicies};
                Operator=[ordered]@{Task=$operator.Sha256;Package=$operatorPackage}}
            $planJson=ConvertTo-Json -InputObject $plan -Depth 15 -Compress
            $actualPlanHash=Get-SourceLifecycleTextHash $planJson
            if ($PlanSha256 -and $actualPlanHash -cne $PlanSha256) { throw 'source-lifecycle-apply-plan-drift' }
        }
        $operatorBinding=Read-SourceJournalAllowlistOperatorBinding (Join-Path $operatorRoot 'binding.json')
        $operatorPort=([uri]$operatorBinding.OperatorOrigin).Port
        if ($operatorBinding.StageName -cne '' -or $operatorBinding.DashboardOrigin -cne 'http://127.0.0.1:5137' -or
            $operatorBinding.ReceiptDirectory -cne (Join-Path $operatorRoot 'Receipts') -or
            $operatorBinding.DatabaseIdentity -cne $DatabaseIdentity -or $operatorBinding.OperatorOrigin -cne $plan.Config.OperatorOrigin -or
            $operatorBinding.JournalPipeName -cne $plan.Config.JournalPipe -or
            $config.AfterHash -cne $plan.Config.After -or $config.BeforePermissionsSha256 -cne $plan.Config.Acl) {
            throw 'source-lifecycle-operator-or-configuration-binding-drift'
        }
        if ((Get-SourceJournalDatabaseState -ConnectionString (Get-RepositoryRecoveryCompanionConnectionString)).Identity -cne $DatabaseIdentity) {
            throw 'source-lifecycle-companion-database-drift'
        }
        Assert-SourceLifecycleOperatorSettled $operatorModule $operatorBinding $operatorRoot
        # Evaluate the reviewed predecessor bytes even on forward recovery,
        # where the live file already contains the direct configuration.
        $sourceJournalChange=[pscustomobject]@{Before=$config.Before;After=$config.Before}
        $repairMode=Get-DeploymentSourceJournalRepairMode -AllowlistOnly
        if (!$repairMode.AppEnabled -or !$repairMode.HelperEnabled -or
            $repairMode.ExpectedJournalPolicySha256 -cne $plan.Helper.Policies['journal-policy.json']) {
            throw 'source-lifecycle-enabled-helper-predecessor-unproved'
        }

        $assertTarget={
            if ((ConvertTo-Json -InputObject (Get-SourceLifecycleIisBinding) -Compress) -cne (ConvertTo-Json -InputObject $plan.Iis -Compress) -or
                (Get-SourceLifecycleFileHash $companionConfig) -cne $plan.Companion.Config -or
                (Get-SourceLifecyclePayloadHash $payloads.Cli) -cne $plan.Before.Cli) { throw 'source-lifecycle-target-drift' }
            foreach ($name in $plan.Helper.Policies.Keys) {
                if ((Get-SourceLifecycleFileHash (Join-Path $SourceJournalHelperRoot $name)) -cne $plan.Helper.Policies[$name]) {
                    throw 'source-lifecycle-helper-policy-drift'
                }
            }
            foreach ($name in $plan.Operator.Package.Keys) {
                if ((Get-SourceLifecycleFileHash (Join-Path $operatorRoot $name)) -cne $plan.Operator.Package[$name]) {
                    throw 'source-lifecycle-operator-package-drift'
                }
            }
            Assert-SourceAccessConfigurationChange $config -Original:(!$config.Attempted)
            $aclHash=& $configModule {param($path) Get-DirectConfigurationPermissionsHash (Get-Acl -LiteralPath $path)} $configPath
            if ($aclHash -cne $plan.Config.Acl) { throw 'source-lifecycle-configuration-permissions-drift' }
        }
        $readOperator={
            $observed=Get-SourceLifecycleOperatorTask $operatorRoot
            if ($observed.Sha256 -cne $plan.Operator.Task) { throw 'source-lifecycle-operator-task-drift' }
            $observed
        }
        $readCompanion={
            $observed=Get-RepositoryRecoveryTaskObservation
            if ($observed.IdentityHash -cne $plan.Companion.Task -or $observed.LauncherSha256 -cne $plan.Companion.Launcher) {
                throw 'source-lifecycle-companion-task-drift'
            }
            $observed
        }
        $helperCurrent=Get-SourceJournalHelperTaskObservation -InstallRoot $SourceJournalHelperRoot -TaskName $helperTaskName
        if ($helperCurrent.DefinitionSha256 -cne $plan.Helper.Task -or $helperCurrent.SecuritySha256 -cne $plan.Helper.Security) {
            throw 'source-lifecycle-helper-task-drift'
        }
        $helperState=@{InstallRoot=$SourceJournalHelperRoot;TaskName=$helperTaskName;OriginalTask=$helperCurrent}
        $native=New-SourceJournalHelperNativeTaskPorts -State $helperState -AssertApplicationStopped {
            & $hold
            Assert-StoppedPoolRecoveryBaseline
        } -Probe {
            Assert-SourceLifecycleHeldTransport 'http://127.0.0.1:5137' $plan.Config.ApprovedVolumes $plan.Config.JournalPipe $false
        }
        $sourceJournalNativePorts=$native
        $assertRetired={
            & $native.AssertExited
            $timer=[Diagnostics.Stopwatch]::StartNew()
            do {
                $observed=& $readOperator
                if (!$observed.Enabled -and !$observed.Running -and !@(Get-SourceLifecycleOperatorProcesses $observed).Count -and
                    !@($operatorExitHandles | Where-Object {!$_.HasExited}).Count -and
                    !@(Get-NetTCPConnection -State Listen -ErrorAction Stop | Where-Object LocalPort -eq $operatorPort).Count) { return }
                Start-Sleep -Milliseconds 200
            } while ($timer.Elapsed.TotalSeconds -lt 15)
            throw 'source-lifecycle-operator-exit-unproved'
        }
        $assertLegacyServices={
            $operator=& $readOperator
            $helper=& $native.ReadTask
            $process=@(Get-SourceLifecycleOperatorProcesses $operator)
            if (!$operator.Enabled -or !$operator.Running -or $process.Count -ne 1 -or !$helper.Enabled -or !$helper.Running -or
                $helper.DefinitionSha256 -cne $plan.Helper.Task -or $helper.SecuritySha256 -cne $plan.Helper.Security -or
                @(Get-SourceJournalHelperNativeProcesses -Executable $helper.Executable -IsExitedProcess $native.IsExitedProcess).Count -ne 1 -or
                !@(Get-NetTCPConnection -State Listen -ErrorAction Stop | Where-Object {
                    $_.LocalPort -eq $operatorPort -and $_.OwningProcess -eq $process[0].ProcessId}).Count) {
                throw 'source-lifecycle-predecessor-native-services-unproved'
            }
            Assert-DeploymentSourceJournalCliWritersStopped
        }
        $assertStopped={
            & $hold
            Assert-StoppedPoolRecoveryBaseline
            if ((& $readCompanion).Enabled) { throw 'source-lifecycle-companion-not-disabled' }
            Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
            & $assertRetired
            Assert-SourceLifecycleRepairIntentsSettled $SourceJournalHelperRoot
            Assert-DeploymentSourceJournalCliWritersStopped
            & $assertTarget
        }
        $assertInstalled={
            param($kind)
            & $assertTarget
            $expected=if ($kind -ceq 'New') {$plan.Candidate}else{$plan.Before}
            foreach ($role in @('Web','OutlookHost')) {
                if ((Get-SourceLifecyclePayloadHash $payloads[$role]) -cne $expected[$role] -or
                    (Get-SourceLifecyclePermissionsHash $payloads[$role]) -cne $plan.PayloadAcls[$role]) {
                    throw "source-lifecycle-installed-payload-drift: $role"
                }
            }
            if ((& $readSchema) -cne $kind -or [bool]$config.Attempted -ne ($kind -ceq 'New')) {
                throw 'source-lifecycle-installed-schema-or-config-drift'
            }
        }
        $assertPrepared={
            & $assertInstalled 'Old'
            $operator=& $readOperator
            $helper=& $native.ReadTask
            $companion=& $readCompanion
            if (!$operator.Enabled -or !$operator.Running -or $companion.Enabled -ne $plan.Companion.Enabled -or
                !$helper.Enabled -or !$helper.Running -or (Get-WebAppPoolState -Name $SiteName).Value -cne 'Started' -or
                (Test-Path -LiteralPath $ValidationHoldPath)) {
                throw 'source-lifecycle-predecessor-admission-drift'
            }
        }
        if ($prepareCopies) { & $assertPrepared } else { & $assertTarget }
        if ($prepareCopies -and $CandidateRoot) {
            if ($ResumeId) { $candidate=Get-SourceLifecycleCandidatePath $CandidateRoot $checkout }
            foreach ($role in @('Web','OutlookHost')) {
                if ((Get-SourceLifecyclePayloadHash (Join-Path $candidate $role)) -cne $plan.Candidate[$role]) {
                    throw "source-lifecycle-preparation-reviewed-input-drift: $role"
                }
            }
        }
        $reviewedNew=@("Web=$($plan.Candidate.Web)","OutlookHost=$($plan.Candidate.OutlookHost)","Cli=$($plan.Before.Cli)")
        $reviewedOld=@("Web=$($plan.Before.Web)","OutlookHost=$($plan.Before.OutlookHost)","Cli=$($plan.Before.Cli)")
        $ExpectedSourceJournalDatabaseIdentity=$DatabaseIdentity
        $stopIis={
            & $hold
            $null=Get-SourceLifecycleIisBinding
            if ((Get-WebAppPoolState -Name $SiteName).Value -cne 'Stopped') { Stop-HybridIisAfterGpuDrain }
            Assert-StoppedPoolRecoveryBaseline
        }
        $assertCheckpoints={
            $checkpoint=ConvertFrom-UniqueConfigurationJson (Get-SourceAccessConfigurationBytes $checkpointPath)
            if ($checkpoint.ReleaseId -cne $releaseId -or $checkpoint.PlanSha256 -cne $actualPlanHash -or
                $checkpoint.Sha256 -cne (Get-SourceLifecycleCheckpointHash $sql)) { throw 'source-lifecycle-journal-checkpoints-drift' }
        }
        $checkpointRecordHash={
            if (Test-Path -LiteralPath $checkpointPath) { Get-SourceLifecycleFileHash $checkpointPath } else { '' }
        }
        $assertBoundary={
            param($kind,[string]$holdState)
            if ((& $readReleaseHold) -cne $holdState) {throw 'source-lifecycle-release-hold-state-changed'}
            & $assertInstalled $kind
            $companion=& $readCompanion
            if ($holdState -ceq 'Owned' -or !$plan.Companion.Enabled) {
                if ($companion.Enabled -or $companion.State -ceq 'Running') {throw 'source-lifecycle-companion-active-outside-admission'}
                Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
            }
            if ($kind -ceq 'New') {
                & $assertRetired
                Assert-SourceLifecycleRepairIntentsSettled $SourceJournalHelperRoot
            } else { & $assertLegacyServices }
            Invoke-RequiredLoopbackProbes -Origin 'http://127.0.0.1:5137' -TimeoutSeconds $ReadinessTimeoutSeconds
            if ($holdState -ceq 'Owned') {
                if ($kind -ceq 'New') {
                    Assert-SourceLifecycleHeldTransport 'http://127.0.0.1:5137' $plan.Config.ApprovedVolumes '' $true
                } else { & $native.Probe }
                if ($kind -ceq 'New' -or (Test-Path -LiteralPath $checkpointPath)) { & $assertCheckpoints }
            } else {
                $endpoint=if ($kind -ceq 'New') {'direct'}else{'helper'}
                $reply=Invoke-WebRequest -Uri "http://127.0.0.1:5137/health/source-journal-$endpoint" -NoProxy -TimeoutSec 12 `
                    -MaximumRedirection 0 -SkipHttpErrorCheck
                if ($reply.StatusCode -ne 409) { throw 'source-lifecycle-unheld-transport-response-unproved' }
            }
            if ((& $readReleaseHold) -cne $holdState) {throw 'source-lifecycle-release-hold-state-changed'}
        }
        $assertReleaseProof={
            param($kind,$holdState)
            $bytes=Get-SourceAccessConfigurationBytes $releaseProofPath
            $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
            $receipt=ConvertFrom-UniqueConfigurationJson $bytes
            if ($hash -cne $operation.ReleaseProofSha256 -or $receipt.Version -ne 1 -or $receipt.ReleaseId -cne $releaseId -or
                $receipt.PlanSha256 -cne $actualPlanHash -or $receipt.Kind -cne $kind -or
                $receipt.CheckpointRecordSha256 -cne (& $checkpointRecordHash)) {
                throw 'source-lifecycle-held-release-proof-drift'
            }
            & $assertBoundary $kind $holdState
            $operation.ValidatedBoundary=$kind
            if ($holdState -ceq 'Absent') {
                # Reconstitute the admission token only after verifying the
                # saved held proof and the exact released installation.
                $operation.Released=[pscustomobject]@{Path=$ValidationHoldPath;ReleaseId=$releaseId}
            }
        }
        $ports=@{
            WritePhase={
                param($phase)
                Write-SourceLifecycleReceipt -Path $statePath -Workspace $receiptWorkspace -Value ([ordered]@{Phase=$phase;ReleaseId=$releaseId;PlanSha256=$actualPlanHash;
                    ReleaseProofSha256=$operation.ReleaseProofSha256})
                $operation.Phase=$phase
            }
            AssertPrepared=$assertPrepared
            CreateHold={if (!(New-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $releaseId)) {throw 'source-lifecycle-hold-not-created'}}
            AssertHold=$hold
            ReadSchema=$readSchema
            StopAll={
                $null=& $readCompanion
                $null=Disable-ScheduledTask -TaskName $InteractiveHostTaskName -TaskPath '\' -ErrorAction Stop
                Stop-ScheduledTask -TaskName $InteractiveHostTaskName -TaskPath '\' -ErrorAction Stop
                Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
                & $stopIis
                Assert-DeploymentSourceJournalCliWritersStopped
                Assert-SourceLifecycleRepairIntentsSettled $SourceJournalHelperRoot
                $operator=& $readOperator
                $null=Disable-ScheduledTask -TaskName 'FluxKnowledge.SourceJournalOperator' -TaskPath '\' -ErrorAction Stop
                foreach ($row in @(Get-SourceLifecycleOperatorProcesses $operator)) {
                    $process=$null
                    try {
                        $process=[Diagnostics.Process]::GetProcessById([int]$row.ProcessId)
                        $null=$process.SafeHandle
                        $created=$process.StartTime.ToUniversalTime()
                        if ($created.AddTicks(-($created.Ticks%10)) -ne $row.CreationDate.ToUniversalTime()) {
                            throw 'source-lifecycle-operator-process-incarnation-changed'
                        }
                        $operatorExitHandles.Add($process)
                        $process=$null
                    } catch [ArgumentException] { } # Inventory and scheduler must still prove exit below.
                    finally {if ($process) {$process.Dispose()}}
                }
                Stop-ScheduledTask -TaskName 'FluxKnowledge.SourceJournalOperator' -TaskPath '\' -ErrorAction Stop
                & $native.DisableTask
                & $native.StopTask
                & $assertRetired
                Assert-SourceLifecycleRepairIntentsSettled $SourceJournalHelperRoot
                Assert-SourceLifecycleOperatorSettled $operatorModule $operatorBinding $operatorRoot
            }
            AssertStopped=$assertStopped
            SaveCheckpoints={
                if (Test-Path -LiteralPath $checkpointPath) { throw 'source-lifecycle-checkpoint-record-exists' }
                Write-SourceLifecycleReceipt -Path $checkpointPath -Workspace $receiptWorkspace -Value ([ordered]@{ReleaseId=$releaseId;PlanSha256=$actualPlanHash;
                    Sha256=(Get-SourceLifecycleCheckpointHash $sql)})
            }
            AssertCheckpoints=$assertCheckpoints
            Migrate={Invoke-SourceLifecycleMigrationSql -SqlBytes $sqlBytes -ConnectionString $sql -ExpectedDatabaseIdentity $DatabaseIdentity}
            InstallCandidate={
                foreach ($role in @('Web','OutlookHost')) {
                    Install-SourceLifecyclePayload $role $payloads[$role] $recovery $releaseId $plan.Before[$role] $plan.Candidate[$role]
                }
                if (!$config.Attempted) { Set-SourceJournalDirectConfigurationChange -Change $config -BackupPath $backupPath }
                & $assertInstalled 'New'
            }
            StartCandidate={
                $null=Get-SourceLifecycleIisBinding
                $ReviewedSourceJournalPayloads=$reviewedNew
                Start-IndexCompatibleWebAppPool -Name $SiteName -RequiredHoldReleaseId $releaseId
            }
            VerifyCandidate={
                Invoke-RequiredLoopbackProbes -Origin 'http://127.0.0.1:5137' -TimeoutSeconds $ReadinessTimeoutSeconds
                Assert-SourceLifecycleHeldTransport 'http://127.0.0.1:5137' $plan.Config.ApprovedVolumes '' $true
                & $assertInstalled 'New'
                & $assertRetired
            }
            StopCandidate=$stopIis
            RestorePredecessor={
                if ($config.Attempted) {
                    Restore-SourceJournalDirectConfigurationChange -Change $config -BackupPath $backupPath
                    $config.Attempted=$false
                }
                & $assertInstalled 'Old'
                $companion=& $readCompanion
                if ($companion.Enabled) {
                    $null=Disable-ScheduledTask -TaskName $InteractiveHostTaskName -TaskPath '\' -ErrorAction Stop
                    Stop-ScheduledTask -TaskName $InteractiveHostTaskName -TaskPath '\' -ErrorAction Stop
                }
                Wait-InteractiveHostStopped -TaskName $InteractiveHostTaskName -TimeoutSeconds $ReadinessTimeoutSeconds
                if (!(& $native.ReadTask).Enabled) { & $native.EnableTask }
                if (!(& $native.ReadTask).Running) { & $native.StartTask }
                $operator=& $readOperator
                if (!$operator.Enabled) { $null=Enable-ScheduledTask -TaskName $operator.Name -TaskPath '\' -ErrorAction Stop }
                if (!$operator.Running) { Start-ScheduledTask -TaskName $operator.Name -TaskPath '\' -ErrorAction Stop }
                $timer=[Diagnostics.Stopwatch]::StartNew()
                do {
                    $operator=& $readOperator
                    $helper=& $native.ReadTask
                    $process=@(Get-SourceLifecycleOperatorProcesses $operator)
                    if ($operator.Enabled -and $operator.Running -and $process.Count -eq 1 -and $helper.Enabled -and $helper.Running -and
                        @(Get-SourceJournalHelperNativeProcesses -Executable $helper.Executable -IsExitedProcess $native.IsExitedProcess).Count -eq 1 -and
                        @(Get-NetTCPConnection -State Listen -ErrorAction Stop | Where-Object {
                            $_.LocalPort -eq $operatorPort -and $_.OwningProcess -eq $process[0].ProcessId}).Count) {
                        break
                    }
                    if ($timer.Elapsed.TotalSeconds -ge 15) {throw 'source-lifecycle-predecessor-native-services-unproved'}
                    Start-Sleep -Milliseconds 200
                } while ($true)
                Assert-DeploymentSourceJournalCliWritersStopped
                $ReviewedSourceJournalPayloads=$reviewedOld
                $null=Get-SourceLifecycleIisBinding
                Start-IndexCompatibleWebAppPool -Name $SiteName -RequiredHoldReleaseId $releaseId
                Invoke-RequiredLoopbackProbes -Origin 'http://127.0.0.1:5137' -TimeoutSeconds $ReadinessTimeoutSeconds
                & $native.Probe
            }
            SaveReleaseProof={
                param($kind)
                & $assertBoundary $kind 'Owned'
                Write-SourceLifecycleReceipt -Path $releaseProofPath -Workspace $receiptWorkspace -Value ([ordered]@{Version=1;ReleaseId=$releaseId;
                    PlanSha256=$actualPlanHash;Kind=$kind;CheckpointRecordSha256=(&$checkpointRecordHash)})
                $operation.ReleaseProofSha256=Get-SourceLifecycleFileHash $releaseProofPath
            }
            ReadReleaseHold=$readReleaseHold
            AssertReleaseBoundary=$assertReleaseProof
            ReleaseHold={
                param($kind)
                if ($operation.ValidatedBoundary -cne $kind -or (& $readReleaseHold) -cne 'Owned') {
                    throw 'source-lifecycle-hold-release-admission-unproved'
                }
                $ReviewedSourceJournalPayloads=if ($kind -ceq 'New') {$reviewedNew}else{$reviewedOld}
                $operation.Released=Remove-DeploymentValidationHold -Path $ValidationHoldPath -ReleaseId $releaseId -RequireOwned
            }
            RestoreCompanion={
                param($kind)
                if ($operation.ValidatedBoundary -cne $kind -or !$operation.Released -or (& $readReleaseHold) -cne 'Absent') {
                    throw 'source-lifecycle-companion-release-admission-unproved'
                }
                $companion=& $readCompanion
                if ($plan.Companion.Enabled -and !$companion.Enabled) {
                    $ReviewedSourceJournalPayloads=if ($kind -ceq 'New') {$reviewedNew}else{$reviewedOld}
                    $null=Enable-IndexCompatibleOutlookTask -TaskName $InteractiveHostTaskName -ReleasedHold $operation.Released -ExpectedReleaseId $releaseId
                }
            }
            VerifyReleased={
                param($kind)
                & $assertBoundary $kind 'Absent'
                if ((& $readCompanion).Enabled -ne $plan.Companion.Enabled) { throw 'source-lifecycle-companion-policy-unproved' }
            }
            ArchiveRollback={
                if ($operation.Phase -cne 'RolledBack' -or $operation.ValidatedBoundary -cne 'Old' -or
                    (& $readReleaseHold) -cne 'Absent') { throw 'source-lifecycle-rollback-disposition-unproved' }
                foreach ($role in @('Web','OutlookHost')) {
                    if ((Get-SourceLifecyclePayloadHash (Join-Path $recovery $role)) -cne $plan.Candidate[$role]) {
                        throw "source-lifecycle-rollback-packet-payload-drift: $role"
                    }
                }
                if ($recovery -ieq $rolledBackPacket) { return }
                $archiveLease=$null
                try {
                    $archiveLease=Open-SourceLifecyclePrivateParent $rollbackArchive $privateAcl
                    $directoryLease.Dispose() # The no-delete handle fences the source until this exact move.
                    Move-SourceLifecyclePacket $recovery $rolledBackPacket $releaseId
                    $operation.Packet=$rolledBackPacket
                } finally { if ($archiveLease) {$archiveLease.Dispose()} }
            }
        }
        $holdState=''
        if ($operation.Phase -cin @('ReleaseAttempted','RollbackReleaseAttempted','RolledBack')) {
            $holdState=& $readReleaseHold
            & $assertReleaseProof $(if ($operation.Phase -ceq 'ReleaseAttempted') {'New'}else{'Old'}) $holdState
        }
        if (!$Execute) {
            [ordered]@{Mode=$(if($ResumeId){'recovery-plan-only'}else{'plan-only'});ReleaseId=$ResumeId;Phase=$operation.Phase;Hold=$holdState;
                PlanSha256=$actualPlanHash;Plan=$plan;
                RecoveryReferenceAudit='privileged metadata seal after the release writer has completed and closed';
                Rollback='Restore the exact predecessor before DDL. Recover forward after commit.'} | ConvertTo-Json -Depth 15
            return
        }
        # Only this process writes recovery metadata and archived payloads. The
        # established audit may reconcile that exact writer after proving exit.
        $writer=Start-RecoveryReferenceWrite -ConnectionString $sql -RecoveryRoot $CanonicalRecoveryRoot -OwnerExitSufficient
        $descriptor=[Security.AccessControl.RawSecurityDescriptor]::new('O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)')
        $privateAcl=[byte[]]::new($descriptor.BinaryLength)
        $descriptor.GetBinaryForm($privateAcl,0)
        $receiptLease=Open-SourceLifecyclePrivateParent $receiptWorkspace $privateAcl
        if (!$ResumeId) {
            $preparationLease=Open-SourceLifecyclePrivateParent $preparationRoot $privateAcl
            try {
                $directoryLease=[FluxSourceAccessInstallFile]::CreatePrivateDirectory($preparationPacket,$privateAcl)
                $operation.Packet=$preparationPacket
                $preparationPlan=Join-Path $preparationPacket 'source-lifecycle-plan.json'
                Write-SourceLifecycleReceipt -Path $preparationPlan -Workspace $receiptWorkspace -Value $plan
                if ((Get-SourceLifecycleFileHash $preparationPlan) -cne $actualPlanHash) { throw 'source-lifecycle-saved-plan-unverified' }
                $directoryLease.Dispose()
                Move-SourceLifecyclePacket $preparationPacket $activePacket $releaseId
                $operation.Packet=$activePacket
                $directoryLease=[FluxSourceAccessInstallFile]::OpenPrivateDirectory($activePacket)
            } finally { $preparationLease.Dispose() }
            & $ports.WritePhase 'Preparing'
        } elseif ($recovery -ieq $preparationPacket) {
            $directoryLease.Dispose()
            Move-SourceLifecyclePacket $preparationPacket $activePacket $releaseId
            $operation.Packet=$activePacket
            $directoryLease=[FluxSourceAccessInstallFile]::OpenPrivateDirectory($activePacket)
            $recovery=$activePacket
            $planPath=Join-Path $recovery 'source-lifecycle-plan.json'
            $statePath=Join-Path $recovery 'source-lifecycle-release.json'
            $checkpointPath=Join-Path $recovery 'source-lifecycle-checkpoints.json'
            $releaseProofPath=Join-Path $recovery 'source-lifecycle-held-proof.json'
            & $ports.WritePhase 'Preparing'
        }
        if ($prepareCopies) {
            foreach ($role in @('Web','OutlookHost')) {
                $archived=Join-Path $recovery $role
                if ($CandidateRoot) {
                    Copy-SourceLifecyclePayload (Join-Path $candidate $role) $archived $plan.Candidate[$role] -ResumeIncomplete:([bool]$ResumeId)
                } elseif (!(Test-Path -LiteralPath $archived -PathType Container) -or
                    !(Get-ChildItem -LiteralPath $archived -File -Recurse -Force | Select-Object -First 1) -or
                    (Get-SourceLifecyclePayloadHash $archived) -cne $plan.Candidate[$role]) {
                    throw 'source-lifecycle-preparation-review-candidate-root-required'
                }
            }
        }
        Invoke-SourceLifecycleRelease -Ports $ports -ResumePhase $operation.Phase
        $recoveryReferenceAudit=Complete-DeploymentRecoveryReferenceWrite -Lease $writer -ConnectionString $sql `
            -WebRoot (Join-Path $operation.Packet 'Web') -IndexRoot (Join-Path $CanonicalLiveRoot 'Data/Index')
        if ($operation.Phase -ceq 'RolledBack') {
            [ordered]@{Mode='rolled-back';ReleaseId=$releaseId;PlanSha256=$actualPlanHash;Recovery=$operation.Packet;Schema=$plan.Predecessor;
                RecoveryReferenceAudit=$recoveryReferenceAudit} | ConvertTo-Json -Depth 4
        } else {
            [ordered]@{Mode='applied';ReleaseId=$releaseId;PlanSha256=$actualPlanHash;Recovery=$recovery;Schema=$plan.Target;
                CompanionEnabled=$plan.Companion.Enabled;HelperRetired=$true;OperatorRetired=$true;
                RecoveryReferenceAudit=$recoveryReferenceAudit} | ConvertTo-Json -Depth 4
        }
    } catch {
        if ($Execute) {throw "Source lifecycle release $releaseId (phase '$($operation.Phase)', recovery $($operation.Packet)) failed. $($_.Exception.Message)"}
        throw
    } finally {
        try {
            if ($native) { Close-SourceJournalHelperNativeTaskPorts $native }
            foreach ($process in $operatorExitHandles) { $process.Dispose() }
            if ($directoryLease) { $directoryLease.Dispose() }
            if ($receiptLease) { $receiptLease.Dispose() }
            if ($writer) {
                try {
                    if (!$writer.Disposed -and $operation.Phase -ceq 'RolledBack' -and $operation.Packet -ieq $rolledBackPacket) {
                        Complete-RecoveryReferenceWrite -Lease $writer
                    }
                } finally { Close-RecoveryReferenceWrite -Lease $writer }
            }
        } finally {
            if ($managerOwned) { $gate.ReleaseMutex() }
            $gate.Dispose()
        }
    }
}
