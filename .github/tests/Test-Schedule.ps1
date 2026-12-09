$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path 'dist/TiBackUpService.exe').Path)
$jobType = $assembly.GetType('TiBackUp.Job', $true)
$unitType = $assembly.GetType('TiBackUp.ScheduleUnit', $true)
$due = $jobType.GetMethod('Due', [Reflection.BindingFlags]'Instance, NonPublic')

function Local-Time([string]$value) {
    [datetime]::SpecifyKind([datetime]::Parse($value, [Globalization.CultureInfo]::InvariantCulture), 'Local')
}

function Assert-Due([string]$label, [string]$now, [bool]$expected, [datetime]$last = [datetime]::MinValue) {
    $slot = $due.Invoke($job, [object[]]@((Local-Time $now), $last))
    if (($null -ne $slot) -ne $expected) {
        throw "${label} at $now expected due=$expected"
    }
}

$job = [Activator]::CreateInstance($jobType)
$job.Enabled = $true
$job.At = '12:00'
$job.ScheduleSince = (Local-Time '2024-01-30T14:00:00').ToUniversalTime()
$job.Interval = 2
Assert-Due 'Before activation' '2024-01-30T12:00:00' $false
Assert-Due 'First run' '2024-01-31T12:00:00' $true
Assert-Due 'Every two days' '2024-02-01T12:00:00' $false
Assert-Due 'Every two days' '2024-02-02T12:00:45' $true
Assert-Due 'Outside the scheduled minute' '2024-02-02T12:01:00' $false
Assert-Due 'Duplicate slot' '2024-02-02T12:00:45' $false ((Local-Time '2024-02-02T12:00:00').ToUniversalTime())

$job.Unit = [Enum]::Parse($unitType, 'Weeks')
Assert-Due 'Every two weeks' '2024-02-07T12:00:00' $false
Assert-Due 'Every two weeks' '2024-02-14T12:00:00' $true

$job.Unit = [Enum]::Parse($unitType, 'Months')
$job.Interval = 1
Assert-Due 'Short month' '2024-02-29T12:00:00' $true
Assert-Due 'Original day restored' '2024-03-30T12:00:00' $false
Assert-Due 'Original day restored' '2024-03-31T12:00:00' $true
$job.Interval = 2
Assert-Due 'Every two months' '2024-02-29T12:00:00' $false
Assert-Due 'Every two months' '2024-03-31T12:00:00' $true
$job.Enabled = $false
Assert-Due 'Disabled schedule' '2024-03-31T12:00:00' $false

$serializer = New-Object System.Xml.Serialization.XmlSerializer -ArgumentList $jobType
$job.Enabled = $true
$writer = New-Object System.IO.StringWriter
try {
    $serializer.Serialize($writer, $job)
    $serialized = $writer.ToString()
}
finally { $writer.Dispose() }
if ($serialized -match '<Days>') { throw 'New schedules must omit the legacy weekday mask' }
$reader = New-Object System.IO.StringReader -ArgumentList $serialized
try { $job = $serializer.Deserialize($reader) }
finally { $reader.Dispose() }
Assert-Due 'Monthly interval after reload' '2024-03-31T12:00:00' $true

$job.ScheduleSince = (Local-Time '2024-01-01T00:00:00').ToUniversalTime()
$since = $job.ScheduleSince.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
$reader = New-Object System.IO.StringReader -ArgumentList "<Job><Enabled>true</Enabled><Days>1</Days><At>12:00</At><ScheduleSince>$since</ScheduleSince></Job>"
try { $job = $serializer.Deserialize($reader) }
finally { $reader.Dispose() }
Assert-Due 'Legacy Monday mask' '2024-01-08T12:00:00' $true
Assert-Due 'Legacy Monday mask' '2024-01-09T12:00:00' $false
