$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path "$PSScriptRoot\..\dist\TiBackUp.exe").Path)
$type = $assembly.GetType('TiBackUp.Job', $true)
$unit = $assembly.GetType('TiBackUp.RepeatUnit', $true)
$job = [Activator]::CreateInstance($type)
$method = $type.GetMethod('IsScheduledDate', [Reflection.BindingFlags]'Instance,NonPublic')
$due = $type.GetMethod('Due', [Reflection.BindingFlags]'Instance,NonPublic')
function Check-Date([string]$date, [bool]$expected) {
    $actual = $method.Invoke($job, [object[]]@([datetime]::ParseExact($date,'yyyy-MM-dd',[Globalization.CultureInfo]::InvariantCulture)))
    if ($actual -ne $expected) { throw "Unexpected schedule result for $date (expected $expected, got $actual)" }
}
$job.StartDate = [datetime]'2026-01-31'
$job.Repeat = [Enum]::Parse($unit, 'Months')
$job.Every = 1
Check-Date '2026-01-30' $false
Check-Date '2026-01-31' $true
Check-Date '2026-02-28' $true
Check-Date '2026-03-28' $false
Check-Date '2026-03-31' $true
$job.Every = 3
Check-Date '2026-02-28' $false
Check-Date '2026-04-30' $true
$job.StartDate = [datetime]'2028-01-31'
$job.Every = 1
Check-Date '2028-02-29' $true
$job.Repeat = [Enum]::Parse($unit, 'Weeks')
$job.StartDate = [datetime]'2026-01-01'
$job.Every = 2
Check-Date '2026-01-08' $false
Check-Date '2026-01-15' $true
$job.Repeat = [Enum]::Parse($unit, 'Days')
$job.Every = 3
Check-Date '2026-01-03' $false
Check-Date '2026-01-04' $true
$job.Every = 0
Check-Date '2026-01-04' $false
$job.Repeat = [Enum]::Parse($unit, 'Legacy')
$job.Days = 1
Check-Date '2026-01-05' $true
Check-Date '2026-01-06' $false
$job.Repeat = [Enum]::Parse($unit, 'Days')
$job.Every = 1
$job.Enabled = $true
$job.At = '02:00'
$job.ScheduleSince = [datetime]::SpecifyKind([datetime]'2025-12-01', [DateTimeKind]::Utc)
$now = [datetime]::SpecifyKind([datetime]'2026-01-05T02:00:20', [DateTimeKind]::Local)
$slot = $due.Invoke($job, [object[]]@($now, [datetime]::MinValue))
if ($null -eq $slot) { throw 'Expected scheduled launch' }
if ($null -ne $due.Invoke($job, [object[]]@($now, $slot))) { throw 'Duplicate scheduled launch' }
$job.Enabled = $false
if ($null -ne $due.Invoke($job, [object[]]@($now, [datetime]::MinValue))) { throw 'Disabled schedule launched' }
Write-Host 'Schedule tests passed.'

# Verify default VSS setting and preservation of an explicitly disabled option.
$newJob = [Activator]::CreateInstance($type)
if (-not $newJob.CopyOpenFiles) { throw 'New jobs must enable copying open files' }
$serializer = New-Object System.Xml.Serialization.XmlSerializer -ArgumentList $type
$reader = New-Object System.IO.StringReader -ArgumentList '<Job><CopyOpenFiles>false</CopyOpenFiles></Job>'
try { $savedJob = $serializer.Deserialize($reader) } finally { $reader.Dispose() }
if ($savedJob.CopyOpenFiles) { throw 'Existing explicit VSS preference was lost' }
# Test status persistence, independently of the scheduler's run marker.
$storeType = $assembly.GetType('TiBackUp.Store', $true)
$stateType = $assembly.GetType('TiBackUp.JobRunState', $true)
$flags = [Reflection.BindingFlags]'Static,NonPublic'
$readState = $storeType.GetMethod('ReadJobState', $flags)
$writeState = $storeType.GetMethod('WriteJobState', $flags)
$statePath = Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N') + '.status')
try {
    if ($readState.Invoke($null, [object[]]@(([string]$statePath).PSObject.BaseObject)).ToString() -ne 'None') { throw 'Missing status must be None' }
    foreach ($name in @('Running','Success','Error')) {
        $state = [Enum]::Parse($stateType, $name)
        $writeState.Invoke($null, [object[]]@(([string]$statePath).PSObject.BaseObject, $state.PSObject.BaseObject))
        if ($readState.Invoke($null, [object[]]@(([string]$statePath).PSObject.BaseObject)).ToString() -ne $name) { throw "Status roundtrip failed: $name" }
    }
} finally { Remove-Item -LiteralPath $statePath -Force -ErrorAction SilentlyContinue }
Write-Host 'Job default and status tests passed.'

if ($newJob.DeleteSources) { throw 'Source deletion must be opt-in' }
if ($newJob.Compression.ToString() -ne 'Optimal') { throw 'Default compression must remain Optimal' }
$reader = New-Object System.IO.StringReader -ArgumentList '<Job><Compression>Fastest</Compression><DeleteSources>true</DeleteSources></Job>'
try { $savedJob = $serializer.Deserialize($reader) } finally { $reader.Dispose() }
if (-not $savedJob.DeleteSources -or $savedJob.Compression.ToString() -ne 'Fastest') { throw 'Archive settings were not deserialized' }
# Exercise the exact-handle deletion guard only on temporary test files.
$native = $assembly.GetType('TiBackUp.NativePath', $true)
$deleteFile = $native.GetMethod('DeleteVerifiedFile', $flags)
$testPath = [IO.Path]::Combine([IO.Path]::GetTempPath(), [Guid]::NewGuid().ToString('N') + '.txt')
$cancel = [Threading.CancellationToken]::None
try {
    [IO.File]::WriteAllText($testPath, 'backup test')
    $modified = [IO.File]::GetLastWriteTimeUtc($testPath)
    $reject = [Func[IO.Stream,bool]] { param($stream) return $false }
    $accept = [Func[IO.Stream,bool]] { param($stream) return $true }
    $failed = $false
    try { $deleteFile.Invoke($null, [object[]]@($testPath.PSObject.BaseObject, $modified.PSObject.BaseObject, $reject.PSObject.BaseObject, $cancel.PSObject.BaseObject)) }
    catch {
        # PowerShell can unwrap TargetInvocationException into MethodInvocationException.
        # Accept only the expected IOException from the content guard.
        $cause = $_.Exception
        while ($null -ne $cause -and -not ($cause -is [IO.IOException])) {
            $cause = $cause.InnerException
        }
        $expected = -join ([char[]]@(1057,1086,1076,1077,1088,1078,1080,1084,1086,1077,32,1080,1089,1093,1086,1076,1085,1080,1082,1072,32,1080,1079,1084,1077,1085,1080,1083,1086,1089,1100,32,1087,1086,1089,1083,1077,32,1082,1086,1087,1080,1088,1086,1074,1072,1085,1080,1103,46))
        if ($null -eq $cause -or $cause.Message -ne $expected) { throw }
        $failed = $true
    }
    if (-not $failed -or -not [IO.File]::Exists($testPath)) { throw 'Unverified source was deleted' }
    if ([IO.File]::ReadAllText($testPath) -ne 'backup test') { throw 'Rejected source was modified' }
    $deleteFile.Invoke($null, [object[]]@($testPath.PSObject.BaseObject, $modified.PSObject.BaseObject, $accept.PSObject.BaseObject, $cancel.PSObject.BaseObject))
    if ([IO.File]::Exists($testPath)) { throw 'Verified source was not deleted' }
} finally { Remove-Item -LiteralPath $testPath -Force -ErrorAction SilentlyContinue }
Write-Host 'Archive options and source deletion guard tests passed.'

# Test strict time parsing through the real scheduler, including boundary values.
$job.Enabled = $true
$job.Repeat = [Enum]::Parse($unit, 'Days')
$job.Every = 1
$job.StartDate = [datetime]'2026-01-01'
$job.ScheduleSince = [datetime]::SpecifyKind([datetime]'2025-12-01', [DateTimeKind]::Utc)
foreach ($valid in @('00:00','07:59','08:00','23:59')) {
    $job.At = $valid
    $clock = [datetime]::SpecifyKind([datetime]::ParseExact("2026-01-05 ${valid}:20", 'yyyy-MM-dd HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture), [DateTimeKind]::Local)
    if ($null -eq $due.Invoke($job, [object[]]@($clock, [datetime]::MinValue))) { throw "Valid time rejected: $valid" }
}
$tryTime = $type.GetMethod('TryTime', [Reflection.BindingFlags]'Instance,NonPublic')
foreach ($invalid in @('', '0702:00', '7:00', '07:0', '24:00', '23:60', '99:99', '07.00', '07:00:00', ' 07:00', '07:00 ')) {
    $job.At = $invalid
    $arguments = [object[]]@([TimeSpan]::Zero)
    if ($tryTime.Invoke($job, $arguments)) { throw "Invalid time accepted: $invalid" }
}
Write-Host 'Strict schedule time tests passed.'

# Verify ID-based log filtering without touching the actual system journal.
$filter = $storeType.GetMethod('FilterLog', $flags)
$id1 = [Guid]::NewGuid(); $id2 = [Guid]::NewGuid()
$sample = "stamp  [job:$($id1.ToString('N'))] one" + [Environment]::NewLine + "stamp  [job:$($id2.ToString('N'))] two" + [Environment]::NewLine + "stamp  legacy"
$nullable = [Nullable[Guid]]$id1
$selected = $filter.Invoke($null, [object[]]@($sample.PSObject.BaseObject, $id1.PSObject.BaseObject))
if ($selected -notmatch 'one' -or $selected -match 'two|legacy|\[job:') { throw 'Incorrect job log filter' }
$general = $filter.Invoke($null, [object[]]@($sample.PSObject.BaseObject, $null))
if ($general -notmatch 'one' -or $general -notmatch 'two' -or $general -notmatch 'legacy') { throw 'General journal lost records' }
# Restore ZIP directly, with collision protection.
$backup = $assembly.GetType('TiBackUp.Backup', $true)
$restore = $backup.GetMethod('Restore', $flags)
$openNetwork = $assembly.GetType('TiBackUp.NetworkAccess', $true).GetMethod('Open', $flags)
$access = $openNetwork.Invoke($null, [object[]]@($null))
$testRoot = [IO.Path]::Combine([IO.Path]::GetTempPath(), 'tb-restore-test-' + [Guid]::NewGuid().ToString('N'))
try {
    $source = [IO.Directory]::CreateDirectory([IO.Path]::Combine($testRoot,'source')).FullName
    $dest = [IO.Directory]::CreateDirectory([IO.Path]::Combine($testRoot,'dest')).FullName
    [IO.File]::WriteAllText([IO.Path]::Combine($source,'test.txt'), 'restore test')
    $result = $restore.Invoke($null,[object[]]@($source.PSObject.BaseObject,$dest.PSObject.BaseObject,$access))
    if ($result -ne $dest -or [IO.File]::ReadAllText([IO.Path]::Combine($dest,'test.txt')) -ne 'restore test') { throw 'Direct folder restore failed' }
    $collision = $false
    try { $null = $restore.Invoke($null,[object[]]@($source.PSObject.BaseObject,$dest.PSObject.BaseObject,$access)) }
    catch {
        $cause = $_.Exception
        while ($null -ne $cause -and -not ($cause -is [IO.IOException])) { $cause = $cause.InnerException }
        if ($null -eq $cause) { throw }
        $collision = $true
    }
    if (-not $collision -or [IO.File]::ReadAllText([IO.Path]::Combine($dest,'test.txt')) -ne 'restore test') { throw 'Restore collision protection failed' }
} finally {
    $access.Dispose()
    Remove-Item -LiteralPath $testRoot -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host 'Job journal and direct restore tests passed.'
