param([switch]$Prebuilt)
$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $powershell = Join-Path $PSHOME 'powershell.exe'
    $arguments = '-NoProfile -ExecutionPolicy Bypass -File "' + $PSCommandPath + '"'
    if ($Prebuilt) { $arguments += ' -Prebuilt' }
    try {
        $elevated = Start-Process -FilePath $powershell -Verb RunAs -ArgumentList $arguments -Wait -PassThru
        exit $elevated.ExitCode
    } catch {
        Write-Host $_.Exception.Message
        exit 1
    }
}

$serviceName = 'TiBackUp'
$programFiles = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
$target = Join-Path $programFiles $serviceName
$dataDir = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::CommonApplicationData)) 'TiBackUp'
$created = $false
$registered = $false
$shortcut = $null
$moved = @()
$staging = $null
$replaced = @()
$resumeService = $false
$keepStaging = $false

function Assert-PlainDirectory([string]$path) {
    $item = Get-Item -LiteralPath $path -Force
    if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Небезопасный каталог: $path" }
}
function New-DataAcl {
    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $admins = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')
    $acl.SetOwner($admins)
    foreach ($sid in @($admins, (New-Object System.Security.Principal.SecurityIdentifier('S-1-5-18')), (New-Object System.Security.Principal.SecurityIdentifier('S-1-3-4')), $identity.User)) {
        $rights = if ($sid.Value -in @('S-1-5-32-544','S-1-5-18')) { 'FullControl' } else { 'ReadAndExecute' }
        $rule = New-Object System.Security.AccessControl.FileSystemAccessRule($sid,$rights,'ContainerInherit,ObjectInherit','None','Allow')
        $acl.AddAccessRule($rule)
    }
    return $acl
}
function Assert-DataAcl([string]$path) {
    Assert-PlainDirectory $path
    $acl = Get-Acl -LiteralPath $path
    $owner = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    if ($owner -notin @('S-1-5-32-544','S-1-5-18') -or -not $acl.AreAccessRulesProtected) { throw "Недоверенный владелец или наследование ACL: $path" }
    $mask = [int][Security.AccessControl.FileSystemRights]::ReadAndExecute -bor [int][Security.AccessControl.FileSystemRights]::Synchronize
    foreach ($rule in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin @('S-1-5-32-544','S-1-5-18') -and (([int]$rule.FileSystemRights -band (-bnot $mask)) -ne 0)) { throw "Недоверенные права записи: $path" }
    }
}
function Copy-DataTree([string]$source,[string]$destination) {
    Assert-PlainDirectory $source
    foreach ($item in Get-ChildItem -LiteralPath $source -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Недопустимая ссылка в старых данных: $($item.FullName)" }
        $dest = Join-Path $destination $item.Name
        if ($item.PSIsContainer) {
            [void][IO.Directory]::CreateDirectory($dest)
            Copy-DataTree $item.FullName $dest
        } else { [IO.File]::Copy($item.FullName,$dest,$false) }
    }
}
function Initialize-Secrets {
    $path = Join-Path $dataDir 'Secrets'
    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $admins = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')
    $acl.SetOwner($admins)
    foreach ($sid in @($admins, (New-Object System.Security.Principal.SecurityIdentifier('S-1-5-18')))) {
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow')))
    }
    if (Test-Path -LiteralPath $path) {
        Assert-PlainDirectory $path
        Set-Acl -LiteralPath $path -AclObject $acl
    } else { [void][IO.Directory]::CreateDirectory($path,$acl) }
    Assert-DataAcl $path
    foreach ($rule in (Get-Acl -LiteralPath $path).GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin @('S-1-5-32-544','S-1-5-18')) {
            throw 'Недопустимые права доступа к сетевым учётным данным.'
        }
    }
}
function Initialize-Data {
    $legacy = Join-Path $target 'Data'
    if (Test-Path -LiteralPath $dataDir) {
        Assert-DataAcl $dataDir
        if ($installed -and (Test-Path -LiteralPath $legacy) -and ([Diagnostics.FileVersionInfo]::GetVersionInfo($uiExe).FileMajorPart -eq 1) -and ([Diagnostics.FileVersionInfo]::GetVersionInfo($uiExe).FileMinorPart -lt 4)) {
            throw 'Обнаружены два набора данных. Сохраните оба и устраните конфликт вручную перед обновлением.'
        }
    } else {
        $tempData = $dataDir + '-' + [Guid]::NewGuid().ToString('N')
        [void][IO.Directory]::CreateDirectory($tempData,(New-DataAcl))
        Assert-DataAcl $tempData
        try {
            if (Test-Path -LiteralPath $legacy) { Copy-DataTree $legacy $tempData }
            foreach ($name in 'Jobs','Queue','Runs','Archives') { [void][IO.Directory]::CreateDirectory((Join-Path $tempData $name)) }
            [IO.Directory]::Move($tempData,$dataDir)
        } finally {
            if (Test-Path -LiteralPath $tempData) { Remove-Item -LiteralPath $tempData -Recurse -Force }
        }
    }
    foreach ($name in 'Jobs','Queue','Runs','Archives') {
        $folder = Join-Path $dataDir $name
        [void][IO.Directory]::CreateDirectory($folder)
        Assert-PlainDirectory $folder
    }
    Initialize-Secrets
}

function Register-Product {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Uninstall.ps1') -Destination $target -Force
    $uninstallScript = Join-Path $target 'Uninstall.ps1'
    $key = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\TiBackUp'
    $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $uninstall = '"' + $powershell + '" -NoProfile -ExecutionPolicy Bypass -File "' + $uninstallScript + '"'
    New-Item -Path $key -Force | Out-Null
    foreach ($pair in @(@('DisplayName','TiBackUp'), @('DisplayVersion','1.5.3'), @('Publisher','TiBackUp Project'),
        @('InstallLocation',$target), @('DisplayIcon',$uiExe), @('UninstallString',$uninstall))) {
        New-ItemProperty -Path $key -Name $pair[0] -Value $pair[1] -PropertyType String -Force | Out-Null
    }
    New-ItemProperty -Path $key -Name NoModify -Value 1 -PropertyType DWord -Force | Out-Null
    New-ItemProperty -Path $key -Name NoRepair -Value 1 -PropertyType DWord -Force | Out-Null
    $programs = [Environment]::GetFolderPath([Environment+SpecialFolder]::CommonPrograms)
    $shell = New-Object -ComObject WScript.Shell
    $entry = $shell.CreateShortcut((Join-Path $programs 'TiBackUp.lnk'))
    $entry.TargetPath = $uiExe
    $entry.WorkingDirectory = $target
    $entry.Save()
    Set-Service -Name $serviceName -DisplayName 'TiBackUp'
}
try {
    $releaseKey = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -Name Release
    if ($releaseKey.Release -lt 528040) { throw 'Требуется .NET Framework 4.8.' }
    # Do not run both generations against the same backup destinations.
    if (Get-Service -Name 'TihiyBackup' -ErrorAction SilentlyContinue) {
        throw 'Обнаружена прежняя служба TihiyBackup. Удалите прежнюю установку и перенесите Data по инструкции README.md.'
    }
    if (Get-Process -Name 'TihiyBackup','TihiyBackupService' -ErrorAction SilentlyContinue) {
        throw 'Закройте процессы прежней версии TihiyBackup.'
    }
    $oldData = Join-Path $programFiles 'TihiyBackup\Data'
    if ((Test-Path -LiteralPath $oldData) -and -not (Test-Path -LiteralPath $dataDir) -and -not (Test-Path -LiteralPath (Join-Path $target 'Data'))) {
        throw 'Обнаружены прежние данные. Скопируйте Data в новый каталог по инструкции README.md, затем повторите установку.'
    }
    $productKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\TiBackUp'
    if (Test-Path -LiteralPath $productKey) {
        if ((Get-ItemProperty -LiteralPath $productKey -Name InstallLocation).InstallLocation -ne $target) {
            throw 'Удалите запись прежней установки штатным деинсталлятором перед установкой.'
        }
    }
    if (Test-Path -LiteralPath $target) { Assert-PlainDirectory $target }
    $installed = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
    $uiExe = Join-Path $target 'TiBackUp.exe'
    $serviceExe = Join-Path $target 'TiBackUpService.exe'
    $command = '"' + $serviceExe + '" --service'
    if ($installed) {
        $account = (Get-CimInstance Win32_Service -Filter "Name='TiBackUp'").StartName
        if ($account -ne 'LocalSystem') { throw 'Для обновления службы с отдельной учетной записью требуется ручная настройка прав ProgramData. Установка отменена.' }
        $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$serviceName"
        $current = (Get-ItemProperty -LiteralPath $key -Name ImagePath).ImagePath
        if ($current -ne $command -or -not (Test-Path -LiteralPath $uiExe -PathType Leaf) -or
            -not (Test-Path -LiteralPath $serviceExe -PathType Leaf)) {
            throw 'Не удалось подтвердить существующую установку TiBackUp.'
        }
        if (Get-Process -Name 'TiBackUp' -ErrorAction SilentlyContinue) {
            throw 'Закройте окно TiBackUp и повторите обновление.'
        }
    } elseif (Test-Path -LiteralPath $target) {
        $entries = @(Get-ChildItem -LiteralPath $target -Force)
        $folder = Get-Item -LiteralPath $target -Force
        if (($folder.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            ($entries.Count -ne 0 -and ($entries.Count -ne 1 -or $entries[0].Name -ne 'Data' -or
            -not $entries[0].PSIsContainer -or ($entries[0].Attributes -band [IO.FileAttributes]::ReparsePoint)))) {
            throw "Папка установки уже существует: $target"
        }
    }

    if (-not $installed) {
        if (-not (Test-Path -LiteralPath $target)) {
            New-Item -Path $target -ItemType Directory | Out-Null
            $created = $true
        }
    }
    $staging = Join-Path $target ('setup-' + [Guid]::NewGuid().ToString('N'))
    New-Item -Path $staging -ItemType Directory | Out-Null

    if ($Prebuilt) {
        foreach ($name in 'TiBackUp.exe','TiBackUpService.exe') {
            $source = Join-Path (Join-Path $PSScriptRoot 'dist') $name
            if ([Reflection.AssemblyName]::GetAssemblyName($source).Version.ToString() -ne '1.5.3.0') { throw 'Неверная версия EXE.' }
            Copy-Item -LiteralPath $source -Destination $staging
        }
    } else { & (Join-Path $PSScriptRoot 'Build.ps1') -OutputDirectory $staging }
    $builtUi = Join-Path $staging 'TiBackUp.exe'
    $builtService = Join-Path $staging 'TiBackUpService.exe'

    if ($installed) {
        $installed.Refresh()
        if ($installed.Status -ne 'Stopped') {
            $resumeService = $true
            Stop-Service -Name $serviceName
            $installed.WaitForStatus('Stopped', [TimeSpan]::FromMinutes(2))
        }
        Initialize-Data
        foreach ($item in $builtUi, $builtService) {
            $destination = Join-Path $target ([IO.Path]::GetFileName($item))
            $previous = $item + '.previous'
            [IO.File]::Replace($item, $destination, $previous)
            $replaced += @{ Destination = $destination; Previous = $previous }
        }
        if ($resumeService) { Start-Service -Name $serviceName }
        Register-Product
        Write-Host 'Обновление завершено.'
        exit 0
    }

    Initialize-Data
    [IO.File]::Move($builtUi, $uiExe)
    $moved += $uiExe
    [IO.File]::Move($builtService, $serviceExe)
    $moved += $serviceExe
    New-Service -Name $serviceName -BinaryPathName $command -DisplayName 'TiBackUp' -StartupType Automatic |
        Out-Null
    $registered = $true
    Start-Service -Name $serviceName

    Register-Product
    Write-Host 'Установка завершена. Служба запущена.'
} catch {
    Write-Host $_.Exception.Message
    if ($installed) {
        try {
            if ($replaced.Count -gt 0) {
                $installed.Refresh()
                if ($installed.Status -ne 'Stopped') {
                    Stop-Service -Name $serviceName
                    $installed.WaitForStatus('Stopped', [TimeSpan]::FromMinutes(2))
                }
                foreach ($file in $replaced) {
                    [IO.File]::Replace($file.Previous, $file.Destination, ($file.Previous + '.failed'))
                }
            }
            if ($resumeService) { Start-Service -Name $serviceName }
        } catch {
            $keepStaging = $true
            Write-Host ("Не удалось откатить обновление: " + $_.Exception.Message)
            Write-Host ("Проверьте каталог обновления: " + $staging)
        }
    } else {
        if ($shortcut) { Remove-Item -LiteralPath $shortcut -Force -ErrorAction SilentlyContinue }
        if ($registered) {
            Stop-Service -Name $serviceName -ErrorAction SilentlyContinue
            & (Join-Path $env:SystemRoot 'System32\sc.exe') delete $serviceName
        }
        if ($registered) {
            Remove-Item -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\TiBackUp' -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath (Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::CommonPrograms)) 'TiBackUp.lnk') -Force -ErrorAction SilentlyContinue
        }
        foreach ($path in $moved) { Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue }
        if ($registered) { Remove-Item -LiteralPath (Join-Path $target 'Uninstall.ps1') -Force -ErrorAction SilentlyContinue }
    }
    exit 1
} finally {
    if ($staging -and -not $keepStaging) {
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
    }
}
