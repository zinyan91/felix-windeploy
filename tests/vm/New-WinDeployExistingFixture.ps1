[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SeedVhdx,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{8}$')][string]$RunId
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$temp = (Resolve-Path -LiteralPath (Join-Path $repo '.tmp')).Path
$seed = (Resolve-Path -LiteralPath $SeedVhdx).Path
$seedRoot = Split-Path $seed
if (((Get-Item -LiteralPath $temp).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    (Split-Path $seedRoot) -ne $temp -or (Split-Path $seedRoot -Leaf) -notmatch '^WinDeploy-E2E-[0-9a-f]{8}-report$' -or
    (Split-Path $seed -Leaf) -ne 'target.vhdx' -or
    ((Get-Item -LiteralPath $seedRoot).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    ((Get-Item -LiteralPath $seed).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Use an owned WinDeploy Gen2 target retained under .tmp.'
}
$fixture = Get-Content -LiteralPath (Join-Path $seedRoot 'fixture.json') -Raw | ConvertFrom-Json
if ($fixture.Generation -ne 2 -or (Get-VM -Id ([guid]$fixture.VmId) -ErrorAction SilentlyContinue)) {
    throw 'The seed VM must be a removed Gen2 fixture.'
}
$source = Get-VHD -Path $seed
if ($source.Attached -or $source.ParentPath -or $source.Size -ne 64GB) { throw 'Unexpected seed VHDX.' }
$root = Join-Path $temp "WinDeploy-existing-$RunId"
New-Item -ItemType Directory -Path $root | Out-Null
$target = Join-Path $root 'target.vhdx'
Copy-Item -LiteralPath $seed -Destination $target
if ((Get-FileHash -LiteralPath $seed).Hash -ne (Get-FileHash -LiteralPath $target).Hash) {
    throw 'Seed copy differs from source.'
}

function Invoke-FixtureBcd([string[]]$Arguments) {
    $result = & "$env:SystemRoot\System32\bcdedit.exe" @Arguments
    if ($LASTEXITCODE -ne 0) { throw ($result -join [Environment]::NewLine) }
    $result
}

$mount = Mount-VHD -Path $target -Passthru
try {
    $disk = $mount | Get-Disk
    if ($mount.Path -ne $target -or $disk.IsBoot -or $disk.IsSystem -or $disk.Size -ne 64GB -or
        $disk.BusType -ne 'File Backed Virtual' -or $disk.PartitionStyle -ne 'GPT' -or [guid]$disk.Guid -eq [guid]::Empty) {
        throw 'Unexpected GPT fixture disk.'
    }
    $parts = @(Get-Partition -DiskNumber $disk.Number)
    $efi = @($parts | Where-Object { $_.GptType -eq '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}' })
    $windows = @($parts | Where-Object { $volume = $_ | Get-Volume -ErrorAction SilentlyContinue; $volume -and $volume.FileSystemLabel -eq 'Windows' })
    if ($efi.Count -ne 1 -or $windows.Count -ne 1 -or $parts.Count -ne 4) {
        throw 'The seed must have one ESP and one Windows partition in the original four-partition layout.'
    }
    $efi = $efi[0]
    $windows = $windows[0]
    if (!$efi.DriveLetter) {
        $efi | Add-PartitionAccessPath -AssignDriveLetter
        $efi = Get-Partition -DiskNumber $disk.Number -PartitionNumber $efi.PartitionNumber
    }
    if ($efi.DriveLetter -notmatch '^[A-Z]$') { throw 'Unable to access fixture ESP.' }
    $store = "$($efi.DriveLetter):\EFI\Microsoft\Boot\BCD"
    Invoke-FixtureBcd @('/store',$store,'/enum','{default}','/v') | Out-Null
    $newSize = $windows.Size - 2GB
    $supported = Get-PartitionSupportedSize -DiskNumber $disk.Number -PartitionNumber $windows.PartitionNumber
    if ($newSize -lt 20GB -or $newSize -lt $supported.SizeMin) { throw 'Windows partition cannot release 2 GiB for Data.' }
    $windows | Resize-Partition -Size $newSize
    $data = New-Partition -DiskNumber $disk.Number -Offset ($windows.Offset + $newSize) -Size 1GB -AssignDriveLetter
    $volume = $data | Format-Volume -FileSystem NTFS -NewFileSystemLabel 'Data' -Confirm:$false
    if ($volume.DriveLetter -notmatch '^[A-Z]$') { throw 'Unable to access fixture Data.' }
    $sample = Join-Path ($volume.DriveLetter + ':\') 'sample-data\keep.bin'
    New-Item -ItemType Directory -Path (Split-Path $sample) | Out-Null
    [IO.File]::WriteAllText($sample, "WinDeploy existing partition fixture $RunId")
    $sha = (Get-FileHash -LiteralPath $sample).Hash
    $copy = Invoke-FixtureBcd @('/store',$store,'/copy','{default}','/d','Keep entry')
    $bootId = [regex]::Match(($copy -join ' '), '\{[0-9a-fA-F-]{36}\}').Value
    if (!$bootId) { throw 'No BCD entry identifier was returned.' }
    Invoke-FixtureBcd @('/store',$store,'/enum',$bootId,'/v') | Set-Content -LiteralPath (Join-Path $root 'bcd-seed.txt')
    [ordered]@{
        DiskGuid = [guid]$disk.Guid; WindowsGuid = [guid]$windows.Guid; SystemGuid = [guid]$efi.Guid
        DataGuid = [guid]$data.Guid; BootEntry = [guid]$bootId; DataSha256 = $sha
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'existing-fixture.json') -Encoding UTF8
} finally {
    Dismount-VHD -Path $target
}
Write-Output $root
