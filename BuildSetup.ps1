param([string]$InnoCompiler, [switch]$SkipCompile)
$ErrorActionPreference = 'Stop'
if (-not $SkipCompile) { & (Join-Path $PSScriptRoot 'Build.ps1') }
if (-not $InnoCompiler) {
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { $InnoCompiler = $cmd.Source }
    else { $InnoCompiler = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe' }
}
if (-not (Test-Path -LiteralPath $InnoCompiler)) { throw 'Install Inno Setup 6 or pass -InnoCompiler.' }
& $InnoCompiler (Join-Path $PSScriptRoot 'Setup.iss')
if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
