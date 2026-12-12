$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path "$PSScriptRoot\..\dist\TiBackUpService.exe").Path)
$flags = [Reflection.BindingFlags]'Static, NonPublic'
$network = $assembly.GetType('TiBackUp.NetworkAccess', $true)
$recordType = $assembly.GetType('TiBackUp.NetworkCredentialRecord', $true)
$roleType = $assembly.GetType('TiBackUp.NetworkRole', $true)
$listType = [Collections.Generic.List[object]].GetGenericTypeDefinition().MakeGenericType($recordType)
$records = [Activator]::CreateInstance($listType)
$job = [Activator]::CreateInstance($assembly.GetType('TiBackUp.Job', $true))
$backup = $assembly.GetType('TiBackUp.Backup', $true).GetMethod('Run', $flags)
$id = [Guid]::NewGuid().ToString('N').Substring(0, 10)
$readUser = "tbR$id"
$writeUser = "tbW$id"
$reader = "$env:COMPUTERNAME\$readUser"
$writer = "$env:COMPUTERNAME\$writeUser"
$runner = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$share = "tb-$id"
$unc = "\\$env:COMPUTERNAME\$share"
$folder = Join-Path ([IO.Path]::GetTempPath()) "tibackup-$id"
$secrets = Join-Path $env:ProgramData 'TiBackUp\Secrets'

try {
    foreach ($role in @('Source', 'Destination')) {
        $localUser = if ($role -eq 'Source') { $readUser } else { $writeUser }
        $password = [Guid]::NewGuid().ToString('N') + '!A1'
        $secure = ConvertTo-SecureString $password -AsPlainText -Force
        New-LocalUser -Name $localUser -Password $secure | Out-Null
        $record = [Activator]::CreateInstance($recordType)
        $record.Share = $unc
        $record.Role = [Enum]::Parse($roleType, $role)
        $record.User = "$env:COMPUTERNAME\$localUser"
        $record.Password = $password
        $records.Add($record)
    }

    $null = [IO.Directory]::CreateDirectory((Join-Path $folder 'source'))
    $null = [IO.Directory]::CreateDirectory((Join-Path $folder 'destination'))
    [IO.File]::WriteAllText((Join-Path $folder 'source\payload.txt'), 'network backup')
    & icacls.exe $folder /grant "${reader}:(OI)(CI)RX" "${writer}:(OI)(CI)M" /T | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not grant permissions for the local SMB fixture' }
    New-SmbShare -Name $share -Path $folder -ReadAccess $reader -ChangeAccess $writer -FullAccess $runner | Out-Null

    $saveArgs = New-Object 'object[]' 1
    $saveArgs[0] = $records.PSObject.BaseObject
    $null = [IO.Directory]::CreateDirectory($secrets)
    $job.NetworkKey = $network.GetMethod('Save', $flags).Invoke($null, $saveArgs)
    $job.Name = 'SMB credential test'
    $job.Sources = "$unc\source"
    $job.Destination = "$unc\destination"
    $job.Keep = 0

    foreach ($zip in @($false, $true)) {
        $job.Zip = $zip
        $copy = $backup.Invoke($null, [object[]]@($job, [Threading.CancellationToken]::None))
        $localCopy = Join-Path (Join-Path $folder 'destination') ([IO.Path]::GetFileName($copy))
        if ($zip) {
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $archive = [IO.Compression.ZipFile]::OpenRead($localCopy)
            try {
                if ($null -eq $archive.GetEntry('01-source/payload.txt')) { throw 'ZIP has no source file' }
            } finally { $archive.Dispose() }
        } elseif ([IO.File]::ReadAllText((Join-Path $localCopy '01-source\payload.txt')) -ne 'network backup') {
            throw 'Folder backup lost the source file contents'
        }
    }
    Write-Host 'Folder and ZIP backup passed with different accounts on the same SMB share.'
} finally {
    Remove-SmbShare -Name $share -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction SilentlyContinue
    Remove-LocalUser -Name $readUser -ErrorAction SilentlyContinue
    Remove-LocalUser -Name $writeUser -ErrorAction SilentlyContinue
    if ($job.NetworkKey -ne [Guid]::Empty) {
        Remove-Item -LiteralPath (Join-Path $secrets ($job.NetworkKey.ToString('N') + '.dat')) -ErrorAction SilentlyContinue
    }
}
