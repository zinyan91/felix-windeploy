function Add-WindowsDesktopProbe([string]$Path) {
    [xml]$answer = Get-Content -LiteralPath $Path -Raw
    $ns = $answer.DocumentElement.NamespaceURI
    $wcm = 'http://schemas.microsoft.com/WMIConfig/2002/State'
    $manager = [Xml.XmlNamespaceManager]::new($answer.NameTable)
    $manager.AddNamespace('u', $ns)
    $shell = $answer.SelectSingleNode("//u:settings[@pass='oobeSystem']/u:component[@name='Microsoft-Windows-Shell-Setup']", $manager)
    if (!$shell -or $shell.SelectSingleNode('u:FirstLogonCommands', $manager)) {
        throw 'Unexpected fixture answer file.'
    }
    $accountPassword = $shell.SelectSingleNode('u:UserAccounts/u:LocalAccounts/u:LocalAccount/u:Password/u:Value', $manager)
    $logonPassword = $shell.SelectSingleNode('u:AutoLogon/u:Password/u:Value', $manager)
    if (!$accountPassword -or !$logonPassword -or $accountPassword.InnerText -or $logonPassword.InnerText) {
        throw 'Expected the generated fixture with empty password fields.'
    }
    $password = 'Aa1!' + [Guid]::NewGuid().ToString('N')
    $accountPassword.InnerText = $password
    $logonPassword.InnerText = $password
    $commands = $answer.CreateElement('FirstLogonCommands', $ns)
    $command = $answer.CreateElement('SynchronousCommand', $ns)
    $action = $answer.CreateAttribute('wcm', 'action', $wcm)
    $action.Value = 'add'
    [void]$command.Attributes.Append($action)
    $probe = 'cmd.exe /q /d /c (hostname & whoami & whoami /groups & reg query "HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion" /v EditionID & "%SystemRoot%\System32\reagentc.exe" /info) > "%ProgramData%\WinDeploy-DesktopProbe.txt" 2>&1'
    foreach ($field in ([ordered]@{ Order = '1'; CommandLine = $probe; Description = 'Measure WinDeploy desktop fixture' }).GetEnumerator()) {
        $node = $answer.CreateElement($field.Key, $ns)
        $node.InnerText = $field.Value
        [void]$command.AppendChild($node)
    }
    [void]$commands.AppendChild($command)
    [void]$shell.AppendChild($commands)
    $answer.Save($Path)
}

function Copy-WindowsDesktopProbe([string]$TargetVhd, [string]$ReportDir) {
    $mounted = Mount-VHD -Path $TargetVhd -ReadOnly -Passthru
    try {
        $disk = $mounted | Get-Disk
        if ($mounted.Path -ne $TargetVhd -or $disk.IsBoot -or $disk.IsSystem -or $disk.Size -ne 64GB) {
            throw 'Unexpected Windows desktop probe disk.'
        }
        $windows = @($disk | Get-Partition | Get-Volume | Where-Object {
            $_.FileSystem -eq 'NTFS' -and $_.FileSystemLabel -eq 'Windows'
        })
        if ($windows.Count -ne 1 -or !$windows[0].Path) { throw 'Expected one Windows volume on the fixture.' }
        $source = $windows[0].Path + 'ProgramData\WinDeploy-DesktopProbe.txt'
        $dest = Join-Path $ReportDir 'windows-desktop-probe.txt'
        [IO.File]::Copy($source, $dest)
        $log = Get-Content -LiteralPath $dest -Raw
        if ($log -notmatch '(?im)^WS-E2E\s*$' -or $log -notmatch '(?im)^ws-e2e\\felixadmin\s*$' -or
            $log -notmatch '\bS-1-5-32-544\b' -or $log -notmatch '(?im)^\s*EditionID\s+REG_SZ\s+Professional\s*$' -or
            $log -notmatch '(?im)^\s*Windows RE status:\s+Enabled\s*$') {
            throw "The desktop probe did not confirm all expected results: $dest"
        }
    } finally {
        Dismount-VHD -Path $TargetVhd
    }
}
