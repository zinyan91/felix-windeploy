[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PeIsoPath,
    [Parameter(Mandatory)][string]$WindowsIsoPath,
    [ValidatePattern('^WinDeploy-E2E-[0-9a-f]{8}$')]
    [string]$VmName = ('WinDeploy-E2E-' + [guid]::NewGuid().ToString('N').Substring(0,8)),
    [ValidateSet(1,2)][int]$Generation = 2,
    [ValidateSet('Iso','Swm')][string]$SourceKind = 'Iso',
    [ValidateRange(1,10)][int]$BootScreens = 4,
    [switch]$RetainTarget,
    [string]$ExistingTargetVhd,
    [string]$ExistingFixtureManifest,
    [switch]$BiosExistingPartition,
    [switch]$CheckWindowsDesktop,
    [switch]$ProbeFindSource,
    [switch]$ProbeExistingReview,
    [switch]$InstallExistingFromUi,
    [switch]$InstallCleanGptFromUi,
    [switch]$ProbeBiosReview,
    [switch]$InstallExistingBiosFromUi
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'HyperVFixtureConsole.ps1')
. (Join-Path $PSScriptRoot 'WindowsDesktopProbe.ps1')
. (Join-Path $PSScriptRoot 'FindSourceInputs.ps1')

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$tmp = Join-Path $repoRoot '.tmp'
New-Item -ItemType Directory -Path $tmp -Force | Out-Null
if ((Get-Item -LiteralPath $tmp).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Temporary directory is a reparse point.' }
$workDir = Join-Path $tmp $VmName
$reportDir = Join-Path $tmp "$VmName-report"
$PeIsoPath = (Resolve-Path -LiteralPath $PeIsoPath).Path
$WindowsIsoPath = (Resolve-Path -LiteralPath $WindowsIsoPath).Path
if ((Test-Path -LiteralPath $workDir) -or (Test-Path -LiteralPath $reportDir) -or
    (Get-VM -Name $VmName -ErrorAction SilentlyContinue)) { throw "Fixture already exists: $VmName" }
$vmId = $null
$existing = ![string]::IsNullOrWhiteSpace($ExistingTargetVhd)
if ($existing -ne ![string]::IsNullOrWhiteSpace($ExistingFixtureManifest) -or
    ($existing -and ($Generation -ne 2 -or $SourceKind -ne 'Iso'))) {
    throw 'Existing partition fixtures require Gen2, ISO input, a prepared VHDX, and its manifest.'
}

if ($BiosExistingPartition -and ($Generation -ne 1 -or $existing -or $SourceKind -ne 'Iso')) {
    throw 'The shared Windows/System fixture requires Gen1 and ISO input.'
}

if ($InstallExistingBiosFromUi -and (!$BiosExistingPartition -or $ProbeBiosReview)) {
    throw 'The BIOS UI install requires the inactive BIOS fixture.'
}

if ($ProbeBiosReview -and (!$BiosExistingPartition -or $RetainTarget)) {
    throw 'The BIOS review probe requires an inactive BIOS fixture and discards its temporary copy.'
}

if ($InstallCleanGptFromUi -and (!$ProbeFindSource -or $Generation -ne 2 -or !$CheckWindowsDesktop)) {
    throw 'The clean GPT UI install requires Gen2, Find Source inputs and the desktop check.'
}

if ($InstallExistingFromUi -and (!$existing -or $ProbeExistingReview)) {
    throw 'The UI install requires the existing GPT fixture.'
}

if ($ProbeExistingReview -and (!$existing -or $ProbeFindSource -or $RetainTarget)) {
    throw 'The review probe requires the existing GPT fixture and discards its temporary copy.'
}

if ($CheckWindowsDesktop -and ($existing -or $BiosExistingPartition)) {
    throw 'Windows desktop and WinRE checks require a clean install with an answer file and Recovery.'
}

New-Item -ItemType Directory -Path $workDir, $reportDir | Out-Null
$publishDir = Join-Path $workDir 'publish'
$uiPublish = Join-Path $workDir 'ui-publish'
$payloadVhd = Join-Path $workDir 'payload.vhdx'
$targetVhd = Join-Path $workDir 'target.vhdx'
$vmPath = Join-Path $workDir 'vm'
$unattendPath = Join-Path $workDir 'unattend.xml'

function Copy-FixtureOutput {
    $ro = Mount-VHD -Path $payloadVhd -ReadOnly -Passthru
    try {
        $pDisk = $ro | Get-Disk
        if ($ro.Path -ne $payloadVhd -or $pDisk.IsBoot -or $pDisk.IsSystem) { throw 'Unexpected collection disk.' }
        $pPart = $pDisk | Get-Partition | Where-Object { $_.Type -eq 'Basic' } | Select-Object -First 1
        if (-not $pPart) { throw "No Basic partition found on payload.vhdx (Disk $($pDisk.Number))" }
        if ($pPart.DriveLetter -notmatch '^[A-Z]$') {
            $pPart | Add-PartitionAccessPath -AssignDriveLetter
            Start-Sleep -Seconds 1
            $pPart = Get-Partition -DiskNumber $pDisk.Number -PartitionNumber $pPart.PartitionNumber
        }
        $driveChar = $pPart.DriveLetter
        if ($driveChar -notmatch '^[A-Z]$') { throw "Failed to assign drive letter to payload.vhdx partition." }
        Write-Host "   Payload collected from ${driveChar}:\"
        if ([IO.File]::ReadAllText("${driveChar}:\fixture.id") -ne $VmName) { throw 'Payload identity mismatch.' }
        $srcOut = "${driveChar}:\out"
        if (Test-Path -LiteralPath $srcOut) {
            Get-ChildItem -LiteralPath $srcOut -Recurse -File | ForEach-Object { Write-Host "   Found in out: $($_.FullName) ($($_.Length)B)" }
            Copy-Item -Path (Join-Path $srcOut '*') -Destination $peOutReport -Recurse -Force
        }
        else {
            $rootEntries = (Get-ChildItem -LiteralPath "${driveChar}:\" -Force | ForEach-Object { $_.Name }) -join ', '
            Write-Warning "Folder $srcOut not found. Root entries on ${driveChar}:\ = [$rootEntries]"
        }
    }
    finally {
        Dismount-VHD -Path $payloadVhd
    }
}

try {
    $firmware = if ($Generation -eq 1) { 'BiosMbr' } else { 'UefiGpt' }
    $sourceHash = (Get-FileHash -LiteralPath $WindowsIsoPath).Hash
    Write-Host '1. Publishing WinDeploy.IntegrationTests (self-contained win-x64)...'
    $proj = Join-Path $repoRoot 'tests\WinDeploy.IntegrationTests\WinDeploy.IntegrationTests.csproj'
    dotnet publish $proj -c Release -r win-x64 --self-contained true -o $publishDir --artifacts-path (Join-Path $workDir 'build') -p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with code $LASTEXITCODE" }

    $wimlibPath = Join-Path $publishDir 'Tools\wimlib\x64\wimlib-imagex.exe'
    if (-not (Test-Path -LiteralPath $wimlibPath)) { throw "Missing wimlib-imagex.exe in publish output: $wimlibPath" }

    if ($ProbeFindSource -and ($existing -or $BiosExistingPartition -or $SourceKind -ne 'Iso')) {
        throw 'Find Source probe requires the clean ISO scenario.'
    }
    if ($ProbeFindSource -or $ProbeExistingReview -or $InstallExistingFromUi -or $ProbeBiosReview -or $InstallExistingBiosFromUi) {
        $uiProject = Join-Path $repoRoot 'tests\WinDeploy.UiTests\WinDeploy.UiTests.csproj'
        dotnet publish $uiProject -c Release -r win-x64 --self-contained true -o $uiPublish --artifacts-path (Join-Path $workDir 'ui-build') -p:NuGetAudit=false
        if ($LASTEXITCODE -ne 0) { throw 'Find Source probe publish failed.' }
    }

    Write-Host '2. Generating unattend.xml via UnattendGenerator...'
    if (!$existing) {
        & (Join-Path $publishDir 'Felix.WinDeploy.IntegrationTests.exe') --generate-unattend $unattendPath
        if ($LASTEXITCODE -ne 0) { throw "Unattend generation failed with code $LASTEXITCODE" }
    }

    if ($CheckWindowsDesktop) {
        Add-WindowsDesktopProbe -Path $unattendPath
    }

    Write-Host '3. Creating payload.vhdx (16 GiB) and target.vhdx (64 GiB)...'
    $payloadSize = if ($ProbeFindSource) { 48GB } else { 16GB }
    New-VHD -Path $payloadVhd -SizeBytes $payloadSize -Dynamic | Out-Null
    if ($existing) {
        $seed = (Resolve-Path -LiteralPath $ExistingTargetVhd).Path
        $seedInfo = Get-VHD -Path $seed
        if ($seedInfo.Attached -or $seedInfo.ParentPath -or $seedInfo.Size -ne 64GB -or $seedInfo.VhdFormat -ne 'VHDX') {
            throw 'The seed must be a detached standalone 64 GiB VHDX.'
        }
        Copy-Item -LiteralPath $seed -Destination $targetVhd
    } else {
        New-VHD -Path $targetVhd -SizeBytes 64GB -Dynamic | Out-Null
    }

    if ($BiosExistingPartition) {
        $mountedTarget = Mount-VHD -Path $targetVhd -Passthru
        try {
            $targetDisk = $mountedTarget | Get-Disk
            if ($mountedTarget.Path -ne $targetVhd -or $targetDisk.IsBoot -or $targetDisk.IsSystem -or
                $targetDisk.Size -ne 64GB -or $targetDisk.PartitionStyle -ne 'RAW' -or
                $targetDisk.BusType -ne 'File Backed Virtual') { throw 'Unexpected BIOS fixture target.' }
            Initialize-Disk -InputObject $targetDisk -PartitionStyle MBR | Out-Null
            $partition = New-Partition -DiskNumber $targetDisk.Number -UseMaximumSize
            Format-Volume -Partition $partition -FileSystem NTFS -NewFileSystemLabel 'BIOSFixture' -Confirm:$false | Out-Null
            $partition = Get-Partition -DiskNumber $targetDisk.Number -PartitionNumber $partition.PartitionNumber
            $signature = (Get-Disk -Number $targetDisk.Number).Signature
            if ($partition.IsActive -or !$signature) { throw 'Expected one inactive partition on the BIOS fixture.' }
            $biosFixture = [ordered]@{
                Signature = '{0:X8}' -f $signature
                Offset = $partition.Offset
                Size = $partition.Size
            } | ConvertTo-Json
        } finally { Dismount-VHD -Path $targetVhd }
    }

    $mounted = Mount-VHD -Path $payloadVhd -Passthru
    try {
        $disk = $mounted | Get-Disk
        if ($mounted.Path -ne $payloadVhd -or $disk.IsBoot -or $disk.IsSystem -or $disk.Size -ne $payloadSize -or
            $disk.PartitionStyle -ne 'RAW' -or $disk.BusType -ne 'File Backed Virtual') { throw 'Unexpected payload disk.' }
        Initialize-Disk -InputObject $disk -PartitionStyle GPT | Out-Null
        $part = New-Partition -DiskNumber $disk.Number -UseMaximumSize -AssignDriveLetter
        Format-Volume -Partition $part -FileSystem NTFS -NewFileSystemLabel 'WSPayload' -Confirm:$false | Out-Null
        $driveRoot = "$($part.DriveLetter):\"
        Write-Host "   Payload mounted at $driveRoot"

        Copy-Item -LiteralPath $publishDir -Destination (Join-Path $driveRoot 'publish') -Recurse -Force
        $sourceName = 'win11.iso'
        if ($SourceKind -eq 'Swm' -or $existing) {
            if ((Get-DiskImage -ImagePath $WindowsIsoPath).Attached) { throw 'Windows ISO is already attached.' }
            $sourceName = 'install.swm'
            $iso = Mount-DiskImage -ImagePath $WindowsIsoPath -Access ReadOnly -PassThru
            try {
                $volumes = @($iso | Get-Volume | Where-Object DriveLetter)
                if ($volumes.Count -ne 1) { throw 'Expected one Windows ISO volume.' }
                $wim = $volumes[0].DriveLetter + ':\sources\install.wim'
                if (!(Test-Path -LiteralPath $wim -PathType Leaf)) { throw 'Windows ISO does not contain install.wim.' }
                if ($existing) {
                    $sourceName = 'install.wim'
                    $copy = Join-Path $driveRoot $sourceName
                    Copy-Item -LiteralPath $wim -Destination $copy
                    if ((Get-FileHash -LiteralPath $wim).Hash -ne (Get-FileHash -LiteralPath $copy).Hash) {
                        throw 'Install WIM copy differs from source.'
                    }
                } else {
                    $swm = Join-Path $driveRoot $sourceName
                    & dism.exe /English /Split-Image "/ImageFile:$wim" "/SWMFile:$swm" /FileSize:2000 | Out-Null
                    if ($LASTEXITCODE -ne 0 -or @(Get-ChildItem -LiteralPath $driveRoot -File -Filter '*.swm').Count -lt 2) {
                        throw 'DISM did not produce a split image.'
                    }
                }
            } finally { Dismount-DiskImage -ImagePath $WindowsIsoPath | Out-Null }
        } else {
            $isoCopy = Join-Path $driveRoot $sourceName
            Copy-Item -LiteralPath $WindowsIsoPath -Destination $isoCopy
            if ((Get-FileHash -LiteralPath $isoCopy).Hash -ne $sourceHash) { throw 'Windows ISO copy differs from source.' }
        }
        if ($ProbeFindSource -or $ProbeExistingReview -or $InstallExistingFromUi -or $ProbeBiosReview -or $InstallExistingBiosFromUi) {
            Copy-Item -LiteralPath $uiPublish -Destination (Join-Path $driveRoot 'ui-publish') -Recurse
        }
        if ($ProbeFindSource) {
            Add-FindSourceInputs -WindowsIsoPath $WindowsIsoPath -DriveRoot $driveRoot
            $cmd = @(
                '@echo off',
                'set "DRV=%~d0"',
                'mkdir "%DRV%\out" 2>nul',
                '"%DRV%\ui-publish\Felix.WinDeploy.UiTests.exe" --felixpe-find-source "%DRV%\." > "%DRV%\out\find-source.log" 2>&1',
                'echo %ERRORLEVEL% > "%DRV%\out\find-source-exitcode.txt"',
                'if errorlevel 1 (wpeutil shutdown & exit /b 1)',
                'call "%DRV%\run-install.cmd"'
            ) -join "`r`n"
            if ($InstallCleanGptFromUi) {
                $cmd = @(
                    '@echo off',
                    'set "DRV=%~d0"',
                    'mkdir "%DRV%\out" 2>nul',
                    '"%DRV%\ui-publish\Felix.WinDeploy.UiTests.exe" --felixpe-clean-gpt "%DRV%\." > "%DRV%\out\stdout.log" 2>&1',
                    'echo %ERRORLEVEL% > "%DRV%\out\exitcode.txt"',
                    'echo %ERRORLEVEL% > "%DRV%\out\find-source-exitcode.txt"',
                    'wpeutil shutdown'
                ) -join ("`r`n")
            }
            [IO.File]::WriteAllText((Join-Path $driveRoot 'run-find-source.cmd'), $cmd, [Text.Encoding]::ASCII)
        }
        $sourceFiles = @(Get-ChildItem -LiteralPath $driveRoot -File | Where-Object { $_.Name -eq $sourceName -or $_.Extension -eq '.swm' -or ($ProbeFindSource -and $_.Extension -eq '.wim') } |
            ForEach-Object { [ordered]@{ Name = $_.Name; Length = $_.Length; Sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash } })
        [IO.File]::WriteAllText((Join-Path $driveRoot 'fixture.id'), $VmName)
        if ($existing) {
            Copy-Item -LiteralPath $ExistingFixtureManifest -Destination (Join-Path $driveRoot 'existing-fixture.json')
            $scenarioArgs = '--existing-fixture "%DRV%\existing-fixture.json"'
            if ($ProbeExistingReview) {
                $reviewCmd = @(
                    '@echo off',
                    'set "DRV=%~d0"',
                    'mkdir "%DRV%\out" 2>nul',
                    '"%DRV%\ui-publish\Felix.WinDeploy.UiTests.exe" --felixpe-existing-review "%DRV%\existing-fixture.json" "%DRV%\install.wim" > "%DRV%\out\existing-review.log" 2>&1',
                    'echo %ERRORLEVEL% > "%DRV%\out\existing-review-exitcode.txt"',
                    'wpeutil shutdown'
                ) -join "`r`n"
                [IO.File]::WriteAllText((Join-Path $driveRoot 'run-existing-review.cmd'), $reviewCmd, [Text.Encoding]::ASCII)
            }
            if ($InstallExistingFromUi) {
                $installUiCmd = @(
                    '@echo off',
                    'set "DRV=%~d0"',
                    'mkdir "%DRV%\out" 2>nul',
                    '"%DRV%\publish\Felix.WinDeploy.IntegrationTests.exe" --pe-prepare-existing "%DRV%\existing-fixture.json" "%DRV%\out\preservation-before.json" > "%DRV%\out\stdout.log" 2>&1',
                    'if errorlevel 1 goto finish',
                    '"%DRV%\ui-publish\Felix.WinDeploy.UiTests.exe" --felixpe-existing-install "%DRV%\existing-fixture.json" "%DRV%\install.wim" >> "%DRV%\out\stdout.log" 2>&1',
                    'if errorlevel 1 goto finish',
                    '"%DRV%\publish\Felix.WinDeploy.IntegrationTests.exe" --pe-verify-existing "%DRV%\existing-fixture.json" "%DRV%\out\preservation-before.json" "%DRV%\out\preservation-after.json" >> "%DRV%\out\stdout.log" 2>&1',
                    ':finish',
                    'echo %ERRORLEVEL% > "%DRV%\out\exitcode.txt"',
                    'wpeutil shutdown'
                ) -join "`r`n"
                [IO.File]::WriteAllText((Join-Path $driveRoot 'run-ui-install.cmd'), $installUiCmd, [Text.Encoding]::ASCII)
            }
            $verifyCmd = @(
                '@echo off',
                'set "DRV=%~d0"',
                'mkdir "%DRV%\out" 2>nul',
                '"%DRV%\publish\Felix.WinDeploy.IntegrationTests.exe" --pe-verify-existing "%DRV%\existing-fixture.json" "%DRV%\out\preservation-before.json" "%DRV%\out\preservation-after-boot.json" > "%DRV%\out\postboot-stdout.log" 2>&1',
                'echo %ERRORLEVEL% > "%DRV%\out\postboot-exitcode.txt"',
                'wpeutil shutdown'
            ) -join "`r`n"
            [IO.File]::WriteAllText((Join-Path $driveRoot 'run-verify.cmd'), $verifyCmd, [Text.Encoding]::ASCII)
        } else {
            Copy-Item -LiteralPath $unattendPath -Destination (Join-Path $driveRoot 'unattend.xml')
            $scenarioArgs = '--unattend "%DRV%\unattend.xml"'
            if ($BiosExistingPartition) {
                [IO.File]::WriteAllText((Join-Path $driveRoot 'bios-fixture.json'), $biosFixture)
                $scenarioArgs += ' --bios-fixture "%DRV%\bios-fixture.json"'
            }
        }

        $cmdContent = @(
            '@echo off',
            'set "DRV=%~d0"',
            'mkdir "%DRV%\out" 2>nul',
            ('"%DRV%\publish\Felix.WinDeploy.IntegrationTests.exe" --pe-install --iso "%DRV%\{1}"  {2} --log-dir "%DRV%\out" --firmware {0} > "%DRV%\out\stdout.log" 2>&1' -f $firmware,$sourceName,$scenarioArgs),
            'echo %ERRORLEVEL% > "%DRV%\out\exitcode.txt"',
            'wpeutil shutdown'
        ) -join "`r`n"
        if ($ProbeBiosReview -or $InstallExistingBiosFromUi) {
            $biosMode = if ($InstallExistingBiosFromUi) { '--felixpe-bios-install' } else { '--felixpe-bios-review' }
            $cmdContent = @(
                '@echo off',
                'set "DRV=%~d0"',
                'mkdir "%DRV%\out" 2>nul',
                ('"%DRV%\ui-publish\Felix.WinDeploy.UiTests.exe" {0} "%DRV%\bios-fixture.json" "%DRV%\win11.iso" "%DRV%\out" > "%DRV%\out\stdout.log" 2>&1' -f $biosMode),
                'echo %ERRORLEVEL% > "%DRV%\out\exitcode.txt"',
                'wpeutil shutdown'
            ) -join ("`r`n")
        }
        [System.IO.File]::WriteAllText((Join-Path $driveRoot 'run-install.cmd'), $cmdContent, [System.Text.Encoding]::ASCII)
    }
    finally {
        Dismount-VHD -Path $payloadVhd
    }

    Write-Host "4. Creating Hyper-V Gen$Generation VM and booting FelixPE..."
    $vm = New-VM -Name $VmName -Generation $Generation -MemoryStartupBytes 6GB -Path $vmPath -NoVHD
    $vmId = $vm.Id
    Get-VMNetworkAdapter -VM $vm | Remove-VMNetworkAdapter
    [ordered]@{ VmName = $VmName; VmId = $vmId; Generation = $Generation; SourceKind = if ($existing) { 'Wim' } else { $SourceKind }; ExistingPartition = ($existing -or $BiosExistingPartition); SourceFiles = $sourceFiles; PeSha256 = (Get-FileHash -LiteralPath $PeIsoPath).Hash; WindowsSha256 = $sourceHash } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $reportDir 'fixture.json')
    Set-VM -VM $vm -ProcessorCount 4 -StaticMemory -AutomaticCheckpointsEnabled $false | Out-Null
    if ($Generation -eq 1) {
        Add-VMHardDiskDrive -VM $vm -Path $targetVhd -ControllerType IDE -ControllerNumber 0 -ControllerLocation 0
        $hddPayload = Add-VMHardDiskDrive -VM $vm -Path $payloadVhd -ControllerType IDE -ControllerNumber 0 -ControllerLocation 1 -Passthru
        $dvd = Get-VMDvdDrive -VM $vm
        Set-VMDvdDrive -VMDvdDrive $dvd -Path $PeIsoPath
        Set-VMBios -VM $vm -StartupOrder CD,IDE,LegacyNetworkAdapter,Floppy
    } else {
        $hddPayload = Add-VMHardDiskDrive -VM $vm -Path $payloadVhd -Passthru
        Add-VMHardDiskDrive -VM $vm -Path $targetVhd
        $dvd = Add-VMDvdDrive -VM $vm -Path $PeIsoPath -Passthru
        Set-VMFirmware -VM $vm -EnableSecureBoot Off -FirstBootDevice $dvd | Out-Null
    }

    Start-VM -VM $vm | Out-Null
    if ($Generation -eq 1) { Confirm-HyperVFixtureDvdBoot (Get-VM -Id $vmId) }
    Write-Host '   Waiting 45s for FelixPE desktop...'
    Start-Sleep -Seconds 45
    $vm = Get-VM -Id $vmId
    Save-HyperVFixtureScreen $vm (Join-Path $reportDir '01-pe-desktop.png')

    $entry = if ($ProbeExistingReview) { 'run-existing-review.cmd' }
    elseif ($InstallExistingFromUi) { 'run-ui-install.cmd' }
    elseif ($ProbeFindSource) { 'run-find-source.cmd' }
    else { 'run-install.cmd' }
    Write-Host "5. Triggering $entry inside FelixPE..."
    Send-HyperVFixtureCommand $vm ('cmd /c for %d in (C D E F G H) do @if exist %d:\{0} start "" %d:\{0}' -f $entry)
    Start-Sleep -Seconds 5
    $vm = Get-VM -Id $vmId
    if ($vm.State -eq 'Running') { Save-HyperVFixtureScreen $vm (Join-Path $reportDir '01b-pe-after-cmd.png') }

    $peDeadline = (Get-Date).AddMinutes(12)
    $step = 0
    while ((Get-VM -Id $vmId).State -ne 'Off') {
        if ((Get-Date) -gt $peDeadline) {
            Save-HyperVFixtureScreen (Get-VM -Id $vmId) (Join-Path $reportDir '02-pe-timeout.png')
            throw 'Timed out waiting for FelixPE installation to finish and shut down.'
        }
        Start-Sleep -Seconds 30
        $step++
        $cur = Get-VM -Id $vmId
        if ($cur.State -eq 'Running' -and ($step % 2 -eq 0)) {
            try { Save-HyperVFixtureScreen $cur (Join-Path $reportDir "02-pe-progress-$step.png") } catch {}
        }
    }

    Write-Host '6. FelixPE shut down; collecting logs from payload.vhdx...'
    $peOutReport = Join-Path $reportDir 'pe-out'
    New-Item -ItemType Directory -Force -Path $peOutReport | Out-Null
    Copy-FixtureOutput

    if ($ProbeExistingReview) {
        Get-Content -LiteralPath (Join-Path $peOutReport 'existing-review.log') | Write-Host
        $reviewExit = Join-Path $peOutReport 'existing-review-exitcode.txt'
        if (!(Test-Path -LiteralPath $reviewExit -PathType Leaf) -or (Get-Content -LiteralPath $reviewExit -Raw).Trim() -ne '0') {
            throw "The GPT review probe failed. Inspect $peOutReport"
        }
        Write-Host "GPT review run finished. Evidence saved to $reportDir"
        return
    }

    if (Test-Path -LiteralPath (Join-Path $peOutReport 'stdout.log')) {
        Write-Host '=== PE stdout.log ==='
        Get-Content -LiteralPath (Join-Path $peOutReport 'stdout.log') | ForEach-Object { Write-Host "  $_" }
    }

    if ($ProbeFindSource) {
        $findExit = Join-Path $peOutReport 'find-source-exitcode.txt'
        if (!(Test-Path -LiteralPath $findExit -PathType Leaf) -or (Get-Content -LiteralPath $findExit -Raw).Trim() -ne '0') {
            throw "Find Source verification failed. Inspect $peOutReport"
        }
    }
    $exitCodeFile = Join-Path $peOutReport 'exitcode.txt'
    if (-not (Test-Path -LiteralPath $exitCodeFile)) {
        throw "PE did not produce exitcode.txt in $peOutReport"
    }
    $peExit = (Get-Content -LiteralPath $exitCodeFile -Raw).Trim()
    Write-Host "   PE install exitcode = $peExit"
    if ($peExit -ne '0') {
        throw "PE installation failed with exit code $peExit. Inspect $peOutReport"
    }

    if ($existing) {
        foreach ($name in @('preservation-before.json','preservation-after.json')) {
            if (!(Test-Path -LiteralPath (Join-Path $peOutReport $name) -PathType Leaf)) {
                throw "Missing partition preservation evidence: $name"
            }
        }
    }
    if ($ProbeBiosReview) {
        if (!(Test-Path -LiteralPath (Join-Path $peOutReport 'bios-review.png') -PathType Leaf)) {
            throw 'BIOS review screenshot is missing.'
        }
        Write-Host "BIOS review finished. Evidence saved to $reportDir"
        return
    }

    Write-Host '7. Removing DVD & payload disk; booting installed Windows 11 from target.vhdx...'
    Remove-VMDvdDrive -VMName $VmName -ControllerNumber $dvd.ControllerNumber -ControllerLocation $dvd.ControllerLocation
    Remove-VMHardDiskDrive -VMName $VmName -ControllerType $hddPayload.ControllerType -ControllerNumber $hddPayload.ControllerNumber -ControllerLocation $hddPayload.ControllerLocation
    $bootDrive = Get-VMHardDiskDrive -VMName $VmName
    if (@($bootDrive).Count -ne 1 -or $bootDrive.Path -ne $targetVhd) { throw 'Unexpected Windows boot disk.' }
    if ($Generation -eq 1) {
        Set-VMBios -VM (Get-VM -Id $vmId) -StartupOrder IDE,CD,LegacyNetworkAdapter,Floppy
    } else {
        Set-VMFirmware -VMName $VmName -FirstBootDevice $bootDrive | Out-Null
    }

    if ($Generation -eq 1) {
        $bios = Get-VMBios -VMName $VmName
        [ordered]@{
            StartupOrder = @($bios.StartupOrder | ForEach-Object ToString)
            Target = $bootDrive | Select-Object Path,ControllerType,ControllerNumber,ControllerLocation
        } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $reportDir 'bios-boot-device.json')
        $mountedTarget = Mount-VHD -Path $targetVhd -ReadOnly -NoDriveLetter -Passthru
        try {
            $disk = $mountedTarget | Get-Disk
            if ($mountedTarget.Path -ne $targetVhd -or $disk.Size -ne 64GB -or $disk.IsBoot -or $disk.IsSystem) {
                throw 'Unexpected BIOS diagnostic disk.'
            }
            [ordered]@{
                PartitionStyle = $disk.PartitionStyle.ToString()
                Partitions = @(Get-Partition -DiskNumber $disk.Number |
                    Select-Object PartitionNumber,Offset,Size,IsActive,MbrType)
            } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $reportDir 'bios-target-layout.json')
        } finally { Dismount-VHD -Path $targetVhd }
    }
    Start-VM -Name $VmName | Out-Null
    for ($i = 1; $i -le $BootScreens; $i++) {
        Start-Sleep -Seconds 45
        $cur = Get-VM -Id $vmId
        if ($cur.State -eq 'Running') {
            $shot = Join-Path $reportDir ("03-win-boot-{0:D2}.png" -f $i)
            try {
                Save-HyperVFixtureScreen $cur $shot
                Write-Host "   Saved $shot"
            }
            catch {}
        }
    }

    if ($existing) {
        Write-Host '8. Shutting down Windows and rebooting FelixPE to read the target BCD...'
        $cur = Get-VM -Id $vmId
        if ($cur.State -ne 'Running') { throw 'Windows fixture stopped before post-boot verification.' }
        Stop-VM -VM $cur -Confirm:$false
        if ((Get-VM -Id $vmId).State -ne 'Off') { throw 'Windows fixture did not shut down.' }
        Add-VMHardDiskDrive -VMName $VmName -Path $payloadVhd
        $verifyDvd = Add-VMDvdDrive -VMName $VmName -Path $PeIsoPath -Passthru
        Set-VMFirmware -VMName $VmName -FirstBootDevice $verifyDvd | Out-Null
        Start-VM -Name $VmName | Out-Null
        Start-Sleep -Seconds 45
        Send-HyperVFixtureCommand (Get-VM -Id $vmId) 'cmd /c for %d in (C D E F G H) do @if exist %d:\run-verify.cmd start "" %d:\run-verify.cmd'
        $deadline = (Get-Date).AddMinutes(3)
        while ((Get-VM -Id $vmId).State -ne 'Off') {
            if ((Get-Date) -gt $deadline) {
                Save-HyperVFixtureScreen (Get-VM -Id $vmId) (Join-Path $reportDir '04-pe-verification-timeout.png')
                throw 'Timed out waiting for the post-boot PE checker.'
            }
            Start-Sleep -Seconds 5
        }

        Copy-FixtureOutput
        $verifyLog = Join-Path $peOutReport 'postboot-stdout.log'
        if (Test-Path -LiteralPath $verifyLog) { Get-Content -LiteralPath $verifyLog | Write-Host }
        $verifyExitCode = Join-Path $peOutReport 'postboot-exitcode.txt'
        if (!(Test-Path -LiteralPath $verifyExitCode) -or
            (Get-Content -LiteralPath $verifyExitCode -Raw).Trim() -ne '0' -or
            !(Test-Path -LiteralPath (Join-Path $peOutReport 'preservation-after-boot.json') -PathType Leaf)) {
            throw "Post-boot BCD verification failed. Inspect $peOutReport"
        }
    }

    if ($CheckWindowsDesktop) {
        $cur = Get-VM -Id $vmId
        if ($cur.State -ne 'Running') { throw 'Windows fixture stopped before desktop verification.' }
        Stop-VM -VM $cur -Confirm:$false
        if ((Get-VM -Id $vmId).State -ne 'Off') { throw 'Windows fixture did not shut down.' }
        Copy-WindowsDesktopProbe -TargetVhd $targetVhd -ReportDir $reportDir
    }

    Write-Host "E2E Hyper-V run finished. Evidence saved to $reportDir"
}
finally {
    if ($null -ne $vmId) {
        $owned = Get-VM -Id $vmId -ErrorAction SilentlyContinue
        if ($owned) {
            if ($owned.Name -ne $VmName) { throw 'Fixture VM identity changed.' }
            if ($owned.State -ne 'Off') { Stop-VM -VM $owned -TurnOff -Force }
            Remove-VM -VM $owned -Force
        }
    }
    $resolved = (Resolve-Path -LiteralPath $workDir).Path
    if ($resolved -ne (Join-Path $tmp $VmName) -or ((Get-Item -LiteralPath $resolved).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected fixture cleanup path.'
    }
    if (@(Get-VM | Get-VMHardDiskDrive | Where-Object { $_.Path -and $_.Path.StartsWith("$resolved\", [StringComparison]::OrdinalIgnoreCase) }).Count) {
        throw 'A VM still references the fixture.'
    }
    if ($RetainTarget -and (Test-Path -LiteralPath $targetVhd -PathType Leaf)) {
        $retained = Join-Path $reportDir 'target.vhdx'
        if (Test-Path -LiteralPath $retained) { throw 'A retained target already exists.' }
        Move-Item -LiteralPath $targetVhd -Destination $retained
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
