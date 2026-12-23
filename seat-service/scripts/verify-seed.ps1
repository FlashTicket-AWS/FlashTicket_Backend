[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]{12}$')][string]$ExpectedAccountId,
    [string]$AwsProfile = 'flashticket-seat',
    [ValidateSet('ap-south-1')][string]$Region = 'ap-south-1',
    [string]$StackName = 'flashticket-seat-data-dev'
)
$ErrorActionPreference = 'Stop'
$connectionArgs = @('--profile', $AwsProfile, '--region', $Region, '--no-cli-pager')
function Read-AwsJson([string[]]$AwsArguments) {
    $json = & aws @AwsArguments @connectionArgs --output json
    if ($LASTEXITCODE -ne 0) { throw 'AWS readback failed.' }
    $json | ConvertFrom-Json
}
$identity = Read-AwsJson @('sts', 'get-caller-identity')
if ($identity.Account -ne $ExpectedAccountId) { throw 'Wrong AWS account; stopped.' }
$stackResponse = Read-AwsJson @('cloudformation', 'describe-stacks', '--stack-name', $StackName)
$stack = $stackResponse.Stacks[0]
if ($stack.StackStatus -notin @('CREATE_COMPLETE', 'UPDATE_COMPLETE')) { throw 'Data stack is not ready.' }
$names = @{}
foreach ($stackOutput in $stack.Outputs) { $names[$stackOutput.OutputKey] = $stackOutput.OutputValue }
$tables = @{}
foreach ($kind in @('Events', 'Seats', 'Holds')) {
    $tableName = $names[$kind + 'TableName']
    $table = (Read-AwsJson @('dynamodb', 'describe-table', '--table-name', $tableName)).Table
    if ($table.TableStatus -ne 'ACTIVE' -or $table.BillingModeSummary.BillingMode -ne 'PAY_PER_REQUEST') {
        throw "Unexpected table state/billing for $kind."
    }
    $actualKeys = @($table.KeySchema | ForEach-Object { $_.AttributeName + ':' + $_.KeyType } | Sort-Object)
    $expectedKeys = switch ($kind) {
        'Events' { @('eventId:HASH') }
        'Seats' { @('eventId:HASH', 'seatId:RANGE') }
        'Holds' { @('holdId:HASH') }
    }
    if (@(Compare-Object @($expectedKeys) $actualKeys).Count) { throw "Unexpected key schema for $kind." }
    $tables[$kind] = $table
}
# Read-only check for the initial small demo fixture, not a production scan/test.
$events = Read-AwsJson @('dynamodb', 'scan', '--table-name', $names['EventsTableName'], '--consistent-read')
$seats = Read-AwsJson @('dynamodb', 'scan', '--table-name', $names['SeatsTableName'], '--consistent-read')
$holds = Read-AwsJson @('dynamodb', 'scan', '--table-name', $names['HoldsTableName'], '--select', 'COUNT', '--consistent-read')
$demoEvent = @($events.Items | Where-Object { $_.eventId.S -eq 'evt_01' })
$demoSeats = @($seats.Items | Where-Object { $_.eventId.S -eq 'evt_01' -and $_.entityType.S -eq 'SEAT' })
if ($demoEvent.Count -ne 1 -or $demoSeats.Count -ne 20) { throw 'Demo fixture incomplete.' }
$expectedIds = @(1..20 | ForEach-Object { 'A{0:00}' -f $_ })
if (@(Compare-Object $expectedIds @($demoSeats | ForEach-Object { $_.seatId.S })).Count) {
    throw 'Demo seat IDs differ from A01-A20.'
}
if (@($demoSeats | Where-Object { $_.price.N -ne '250000' -or $_.status.S -ne 'AVAILABLE' -or $_.revision.N -ne '0' }).Count) {
    throw 'Demo inventory is not in its initial seed state. No data was modified.'
}
$ttl = (Read-AwsJson @('dynamodb', 'describe-time-to-live', '--table-name', $names['HoldsTableName'])).TimeToLiveDescription
if ($ttl.AttributeName -ne 'ttl' -or $ttl.TimeToLiveStatus -notin @('ENABLED', 'ENABLING')) { throw 'Holds TTL is not enabled.' }
if ($tables['Seats'].StreamSpecification.StreamViewType -ne 'NEW_AND_OLD_IMAGES') { throw 'Seats stream is not configured.' }
[ordered]@{
    AccountId = $identity.Account
    Region = $Region
    StackName = $StackName
    StackStatus = $stack.StackStatus
    StackCreationTime = $stack.CreationTime
    EventsTable = $names['EventsTableName']
    SeatsTable = $names['SeatsTableName']
    HoldsTable = $names['HoldsTableName']
    EventId = 'evt_01'
    DemoEventCount = $demoEvent.Count
    DemoSeatCount = $demoSeats.Count
    DemoSeatStatus = 'AVAILABLE'
    DemoSeatPriceVnd = 250000
    HoldCount = $holds.Count
    HoldsTtlStatus = $ttl.TimeToLiveStatus
    SeatsStreamViewType = $tables['Seats'].StreamSpecification.StreamViewType
    BillingMode = 'PAY_PER_REQUEST'
    Verification = 'PASS - initial demo fixture and infrastructure readback; not a transaction/load/auth test'
} | ConvertTo-Json -Depth 5
