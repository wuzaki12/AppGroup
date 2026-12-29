param(
    [string]$SourceDir = "",
    [string]$InstallDir = "$env:LOCALAPPDATA\Programs\AppGroupFusion",
    [string]$ZipPath = "",
    [switch]$Silent,
    [switch]$DesktopShortcut,
    [switch]$ElevatedTrayHost,
    [switch]$Uninstall
)

$ErrorActionPreference = "Stop"
$AppName = "AppGroup Fusion"
$Version = "2.1.7"
$ExeName = "AppGroup.exe"
$UninstallKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\AppGroupFusion"

$InstallDir = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
$manifest = Join-Path $InstallDir "fusion-installed-files.txt"

function Assert-FusionClosed {
    $targets = @("AppGroup.exe", "native\AppGroupTrayHost64.exe", "native\AppGroupTrayHost32.exe",
                 "native\rightstrip\RightGravityStrip.exe") | ForEach-Object { Join-Path $InstallDir $_ }
    foreach ($proc in Get-Process -Name AppGroup,AppGroupTrayHost64,AppGroupTrayHost32,RightGravityStrip -ErrorAction SilentlyContinue) {
        if (-not $proc.Path -or $targets -contains $proc.Path) {
            throw "Restore hidden windows and exit AppGroup Fusion and its helpers before continuing."
        }
    }
}

function Get-InstallPath([string]$relative) {
    if (-not $relative -or [IO.Path]::IsPathRooted($relative) -or
        $relative -match '(^|[\\/])\.\.?([\\/]|$)|^config([\\/]|$)|:') { throw "Invalid distribution path." }
    $dest = [IO.Path]::GetFullPath((Join-Path $InstallDir $relative))
    if (-not $dest.StartsWith($InstallDir + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "Unexpected path." }
    $cursor = $dest
    while ($cursor -and $cursor -ne $InstallDir) {
        if ((Test-Path -LiteralPath $cursor) -and
            ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing to overwrite a linked path."
        }
        $cursor = Split-Path -Parent $cursor
    }
    return $dest
}

function Remove-OwnedTrayTask {
    $name = "AppGroup_TrayHost_Elevated"
    $task = Get-ScheduledTask -TaskName $name -TaskPath "\" -ErrorAction SilentlyContinue
    $target = Join-Path $InstallDir "native\AppGroupTrayHost64.exe"
    if ($task -and $task.Actions.Count -eq 1 -and $task.Actions[0].Execute.Trim('"') -eq $target) {
        Unregister-ScheduledTask -TaskName $name -TaskPath "\" -Confirm:$false
    }
}

function New-Shortcut([string]$LinkPath, [string]$Target, [string]$WorkDir) {
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($LinkPath)
    $shortcut.TargetPath = $Target
    $shortcut.WorkingDirectory = $WorkDir
    $shortcut.IconLocation = "$Target,0"
    $shortcut.Save()
}

if ($Uninstall) {
    Assert-FusionClosed
    if (-not (Test-Path -LiteralPath $manifest -PathType Leaf)) { throw "Missing install manifest. No files removed." }
    $owned = @(Get-Content -LiteralPath $manifest -Encoding UTF8 | ForEach-Object { Get-InstallPath $_ })
    Remove-OwnedTrayTask
    $shell = New-Object -ComObject WScript.Shell
    foreach ($link in @(
        (Join-Path ([Environment]::GetFolderPath('Programs')) "$AppName.lnk"),
        (Join-Path ([Environment]::GetFolderPath('Desktop')) "$AppName.lnk")
    )) {
        if ((Test-Path -LiteralPath $link) -and ($shell.CreateShortcut($link).TargetPath -eq (Join-Path $InstallDir $ExeName))) {
            Remove-Item -LiteralPath $link -Force
        }
    }
    foreach ($file in $owned) {
        if (Test-Path -LiteralPath $file -PathType Leaf) { Remove-Item -LiteralPath $file -Force }
    }
    Remove-Item -LiteralPath $manifest -Force
    if ((Get-ItemProperty -Path $UninstallKey -ErrorAction SilentlyContinue).InstallLocation -eq $InstallDir) {
        Remove-Item -LiteralPath $UninstallKey -Recurse -Force
    }
    exit 0
}

$tempRoot = $null
try {
    if (-not $SourceDir) {
        if ($ZipPath -and (Test-Path $ZipPath)) {
            $tempRoot = Join-Path $env:TEMP ("AppGroupFusionInstall_" + [Guid]::NewGuid().ToString("N"))
            New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
            Expand-Archive -Path $ZipPath -DestinationPath $tempRoot -Force
            $SourceDir = Join-Path $tempRoot "AppGroup-Fusion-$Version-win-x64"
        }
        elseif (Test-Path -LiteralPath (Join-Path $PSScriptRoot $ExeName) -PathType Leaf) {
            $SourceDir = $PSScriptRoot
        }
        elseif (Test-Path (Join-Path $PSScriptRoot "AppGroup-Fusion-$Version-win-x64\$ExeName")) {
            $SourceDir = Join-Path $PSScriptRoot "AppGroup-Fusion-$Version-win-x64"
        }
        else {
            throw "Release folder or ZIP not found: AppGroup-Fusion-$Version-win-x64"
        }
    }
    if (-not (Test-Path (Join-Path $SourceDir $ExeName))) { throw "Incomplete release folder: $SourceDir" }

    $SourceDir = (Resolve-Path -LiteralPath $SourceDir).ProviderPath.TrimEnd('\')
    if ($SourceDir -eq $InstallDir -or $InstallDir.StartsWith($SourceDir + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Extract a fresh release outside the target folder."
    }
    Assert-FusionClosed
    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
    $installed = @()
    if (Test-Path -LiteralPath $manifest) {
        $installed = @(Get-Content -LiteralPath $manifest -Encoding UTF8)
    }
    foreach ($file in Get-ChildItem -LiteralPath $SourceDir -Recurse -File -Force) {
        $rel = $file.FullName.Substring($SourceDir.Length + 1)
        if ($rel -match '^config[\\/]' -or $rel -in @("fusion-installed-files.txt","Install-AppGroupFusion.ps1")) { continue }
        $dest = Get-InstallPath $rel
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest)) | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $dest -Force
        $installed += $rel
    }
    $installedScript = Get-InstallPath "Install-AppGroupFusion.ps1"
    if ($PSCommandPath -ne $installedScript) { Copy-Item -LiteralPath $PSCommandPath -Destination $installedScript -Force }
    $installed += "Install-AppGroupFusion.ps1"
    $installed | Sort-Object -Unique | Set-Content -LiteralPath $manifest -Encoding UTF8

    $exe = Join-Path $InstallDir $ExeName
    $programs = [Environment]::GetFolderPath('Programs')
    New-Item -ItemType Directory -Path $programs -Force | Out-Null
    New-Shortcut (Join-Path $programs "$AppName.lnk") $exe $InstallDir
    if ($DesktopShortcut) {
        New-Shortcut (Join-Path ([Environment]::GetFolderPath('Desktop')) "$AppName.lnk") $exe $InstallDir
    }

    $uninstallCmd = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$installedScript`" -InstallDir `"$InstallDir`" -Uninstall"
    New-Item -Path $UninstallKey -Force | Out-Null
    Set-ItemProperty -Path $UninstallKey -Name DisplayName -Value $AppName
    Set-ItemProperty -Path $UninstallKey -Name DisplayVersion -Value $Version
    Set-ItemProperty -Path $UninstallKey -Name Publisher -Value "wuzaki12"
    Set-ItemProperty -Path $UninstallKey -Name InstallLocation -Value $InstallDir
    Set-ItemProperty -Path $UninstallKey -Name DisplayIcon -Value "$exe,0"
    Set-ItemProperty -Path $UninstallKey -Name UninstallString -Value $uninstallCmd
    Set-ItemProperty -Path $UninstallKey -Name NoModify -Value 1 -Type DWord
    Set-ItemProperty -Path $UninstallKey -Name NoRepair -Value 1 -Type DWord

    if ($ElevatedTrayHost) {
        $hostExe = Join-Path $InstallDir "native\AppGroupTrayHost64.exe"
        $name = "AppGroup_TrayHost_Elevated"
        $existing = Get-ScheduledTask -TaskName $name -TaskPath "\" -ErrorAction SilentlyContinue
        if ($existing) {
            if ($existing.Actions.Count -ne 1 -or $existing.Actions[0].Execute.Trim('"') -ne $hostExe) {
                throw "The elevated tray task points elsewhere. It has been left unchanged."
            }
        } else {
            & schtasks.exe /Create /TN $name /TR "`"$hostExe`"" /SC ONLOGON /RL HIGHEST | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "Could not register the optional elevated tray task." }
        }
    }

    Write-Host "Installed $AppName $Version to $InstallDir"
    if (-not $Silent) { Start-Process -FilePath $exe -WorkingDirectory $InstallDir }
}
finally {
    if ($tempRoot -and (Test-Path $tempRoot)) { Remove-Item $tempRoot -Recurse -Force -ErrorAction SilentlyContinue }
}
