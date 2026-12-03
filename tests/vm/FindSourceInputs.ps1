function Add-FindSourceInputs([string]$WindowsIsoPath, [string]$DriveRoot) {
    if ((Get-DiskImage -ImagePath $WindowsIsoPath).Attached) { throw 'Windows ISO is already attached.' }
    $iso = Mount-DiskImage -ImagePath $WindowsIsoPath -Access ReadOnly -PassThru
    try {
        $volumes = @($iso | Get-Volume | Where-Object DriveLetter)
        if ($volumes.Count -ne 1) { throw 'Expected one Windows ISO volume.' }
        $sources = $volumes[0].DriveLetter + ':\sources'
        Copy-Item -LiteralPath (Join-Path $sources 'boot.wim'), (Join-Path $sources 'install.wim') -Destination $DriveRoot
        $wim = Join-Path $DriveRoot 'install.wim'
        if ((Get-FileHash -LiteralPath $wim).Hash -ne (Get-FileHash -LiteralPath (Join-Path $sources 'install.wim')).Hash) {
            throw 'Install WIM copy differs from source.'
        }
        $swm = Join-Path $DriveRoot 'install.swm'
        & dism.exe /English /Split-Image "/ImageFile:$wim" "/SWMFile:$swm" /FileSize:2000 | Out-Null
        if ($LASTEXITCODE -ne 0 -or @(Get-ChildItem -LiteralPath $DriveRoot -File -Filter '*.swm').Count -lt 2) {
            throw 'DISM did not produce a split image.'
        }
    } finally {
        Dismount-DiskImage -ImagePath $WindowsIsoPath | Out-Null
    }
}