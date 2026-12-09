$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    try {
        $arguments = '-NoProfile -ExecutionPolicy Bypass -File "' + $PSCommandPath + '"'
        $child = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -Verb RunAs -ArgumentList $arguments -Wait -PassThru
        exit $child.ExitCode
    } catch { Write-Host $_.Exception.Message; exit 1 }
}
Add-Type -AssemblyName System.Windows.Forms
$serviceName = 'TiBackUp'
$target = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)) $serviceName
$uiExe = Join-Path $target 'TiBackUp.exe'
$serviceExe = Join-Path $target 'TiBackUpService.exe'
$key = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\TiBackUp'
try {
    if (Test-Path -LiteralPath $target) {
        if ((Get-Item -LiteralPath $target -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Папка установки является точкой повторной обработки. Удаление отменено.'
        }
    }
    $serviceKey = "HKLM:\SYSTEM\CurrentControlSet\Services\$serviceName"
    if (Test-Path -LiteralPath $serviceKey) {
        $expected = '"' + $serviceExe + '" --service'
        if ((Get-ItemProperty -LiteralPath $serviceKey -Name ImagePath).ImagePath -ne $expected) {
            throw 'Не удалось подтвердить принадлежность службы TiBackUp. Удаление отменено.'
        }
    }
    if (Test-Path -LiteralPath $key) {
        if ((Get-ItemProperty -LiteralPath $key -Name InstallLocation).InstallLocation -ne $target) {
            throw 'Не совпадает зарегистрированный путь установки.'
        }
    }
    if ([System.Windows.Forms.MessageBox]::Show('Удалить TiBackUp и службу Windows? Задания, журнал и резервные копии будут сохранены. Выполняющееся копирование будет остановлено.', 'TiBackUp', 'YesNo', 'Question') -ne 'Yes') { exit 0 }
    if (Get-Process -Name 'TiBackUp' -ErrorAction SilentlyContinue) {
        throw 'Закройте окно TiBackUp и повторите удаление.'
    }
    $service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
    if ($service) {
        try {
            if ($service.Status -ne 'Stopped') {
                Stop-Service -Name $serviceName
                $service.WaitForStatus('Stopped', [TimeSpan]::FromMinutes(2))
            }
        } finally { $service.Dispose(); $service = $null }
        & (Join-Path $env:SystemRoot 'System32\sc.exe') delete $serviceName
        if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 1072 -and $LASTEXITCODE -ne 1060) {
            throw "Ошибка удаления службы: $LASTEXITCODE"
        }
    }
    for ($i = 0; $i -lt 30 -and (Test-Path -LiteralPath $serviceKey); $i++) { Start-Sleep -Seconds 1 }
    if (Test-Path -LiteralPath $serviceKey) {
        throw 'Служба ожидает удаления. Закройте оснастку служб Windows или перезагрузите компьютер, затем повторите удаление.'
    }
    $programs = [Environment]::GetFolderPath([Environment+SpecialFolder]::CommonPrograms)
    $shell = New-Object -ComObject WScript.Shell
    foreach ($name in 'TiBackUp.lnk') {
        $link = Join-Path $programs $name
        if ((Test-Path -LiteralPath $link) -and ($shell.CreateShortcut($link).TargetPath -eq $uiExe)) {
            Remove-Item -LiteralPath $link -Force
        }
    }
    # Never recursively delete the installation directory or any backup destination.
    foreach ($path in $uiExe,$serviceExe) {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
    }
    $installedScript = Join-Path $target 'Uninstall.ps1'
    if (Test-Path -LiteralPath $installedScript) { Remove-Item -LiteralPath $installedScript -Force }
    if (Test-Path -LiteralPath $key) { Remove-Item -LiteralPath $key -Force }
    [void][System.Windows.Forms.MessageBox]::Show("TiBackUp и служба удалены. Данные сохранены в $env:ProgramData\TiBackUp. Старый Data также не удаляется. Резервные копии не удалялись.", 'TiBackUp', 'OK', 'Information')
    exit 0
} catch {
    [void][System.Windows.Forms.MessageBox]::Show($_.Exception.Message, 'TiBackUp — удаление не завершено', 'OK', 'Error')
    exit 1
}
