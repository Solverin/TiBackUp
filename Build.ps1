param([string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist'))
$ErrorActionPreference = 'Stop'
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    $framework = if ([Environment]::Is64BitProcess) { 'Framework64' } else { 'Framework' }
    $frameworkDir = Join-Path $env:SystemRoot "Microsoft.NET\$framework\v4.0.30319"
    $compiler = Join-Path $frameworkDir 'csc.exe'
    if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
        throw 'Требуется .NET Framework 4.8.'
    }
    $releaseKey = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -Name Release
    if ($releaseKey.Release -lt 528040) { throw 'Требуется .NET Framework 4.8.' }

    $sources = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Filter '*.cs' -File |
        ForEach-Object { $_.FullName })
    $references = @('System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll',
        'System.ServiceProcess.dll', 'System.IO.Compression.dll', 'System.IO.Compression.FileSystem.dll',
        'System.Xml.dll', 'System.Management.dll', 'System.Security.dll') | ForEach-Object { '/reference:' + (Join-Path $frameworkDir $_) }
    $icon = Join-Path $PSScriptRoot 'src\TiBackUp.ico'
    $manifest = Join-Path $PSScriptRoot 'src\App.manifest'
    $builtUi = Join-Path $OutputDirectory 'TiBackUp.exe'
    $builtService = Join-Path $OutputDirectory 'TiBackUpService.exe'
    $license = Join-Path $PSScriptRoot 'LICENSE'
    $options = @('/nologo', '/target:winexe', '/langversion:5', '/codepage:65001', '/optimize+', "/resource:$license,TiBackUp.LICENSE")
    & $compiler @options @references "/win32manifest:$manifest" "/win32icon:$icon" "/out:$builtUi" @sources
    if ($LASTEXITCODE -ne 0) { throw 'Сборка приложения завершилась ошибкой.' }
    & $compiler @options @references /define:SERVICE "/win32icon:$icon" "/out:$builtService" @sources
    if ($LASTEXITCODE -ne 0) { throw 'Сборка службы завершилась ошибкой.' }

Write-Host "TiBackUp 1.5.4: $OutputDirectory"
