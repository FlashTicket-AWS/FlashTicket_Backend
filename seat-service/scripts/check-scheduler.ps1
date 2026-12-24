[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]{12}$')][string]$ExpectedAccountId,
    [switch]$AllowAwsWrites,
    [string]$AwsProfile = 'flashticket-seat',
    [ValidateSet('ap-south-1')][string]$Region = 'ap-south-1',
    [string]$DataStackName = 'flashticket-seat-data-dev',
    [string]$ExpiryStackName = 'flashticket-seat-expiry-dev',
    [string]$EvidencePath
)
$ErrorActionPreference = 'Stop'
if (!$AllowAwsWrites) { throw 'Explicit -AllowAwsWrites required: this test creates, invokes and cleans isolated AWS fixtures.' }
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$connection = @('--profile', $AwsProfile, '--region', $Region, '--no-cli-pager')
if (!$EvidencePath) { $EvidencePath = Join-Path $repoRoot 'docs/evidence/scheduler-expiry-checks.json' }
$runDirectory = Join-Path $repoRoot ('.aws-sam/scheduler-test-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $runDirectory -Force | Out-Null
New-Item -ItemType Directory -Path (Split-Path -Parent ([IO.Path]::GetFullPath($EvidencePath))) -Force | Out-Null
$statePath = Join-Path $runDirectory 'fixture.json'
$fixtureProject = Join-Path $repoRoot 'seat-service/tests/SeatService.SchedulerFixture'
$checks = [Collections.Generic.List[object]]::new()
$cleanupSucceeded = $false
$failure = $null
$state = $null
function Write-JsonFile([string]$path, $value) { [IO.File]::WriteAllText($path, ($value | ConvertTo-Json -Depth 20), [Text.UTF8Encoding]::new($false)) }
function Aws-Json([string[]]$AwsArguments) {
    $raw = & aws @AwsArguments @connection --output json
    if ($LASTEXITCODE -ne 0) { throw ('AWS command failed: ' + ($AwsArguments[0..1] -join ' ')) }
    $raw | ConvertFrom-Json
}
function Assert($condition, [string]$message) { if (!$condition) { throw $message } }
function Fixture([string]$mode) {
    $fixtureArgs = @('--allow-test-writes', '--mode', $mode, '--state', $statePath, '--profile', $AwsProfile, '--account', $ExpectedAccountId)
    if ($mode -eq 'create') { $fixtureArgs += @('--events', $data['EventsTableName'], '--seats', $data['SeatsTableName'], '--holds', $data['HoldsTableName']) }
    $raw = & dotnet run --no-build --project $fixtureProject -- @fixtureArgs
    if ($LASTEXITCODE -ne 0) { throw "Fixture $mode failed." }
    $raw | ConvertFrom-Json
}
function Row([string]$table, [hashtable]$key) {
    $keyPath = Join-Path $runDirectory 'key.json'; Write-JsonFile $keyPath $key
    (Aws-Json @('dynamodb', 'get-item', '--table-name', $table, '--key', "file://$keyPath", '--consistent-read')).Item
}
function Hold-Row($hold) { Row $data['HoldsTableName'] @{ holdId = @{ S = $hold.holdId } } }
function Seat-Row([string]$seatId) { Row $data['SeatsTableName'] @{ eventId = @{S = $state.eventId}; seatId = @{S = $seatId} } }
function Schedule($hold) {
    $raw = & aws scheduler get-schedule --name ('expire-' + $hold.holdId) --group-name $expiry['ScheduleGroupName'] @connection --output json 2>&1
    if ($LASTEXITCODE -eq 0) { return ($raw | ConvertFrom-Json) }
    if (($raw | Out-String) -match 'ResourceNotFoundException') { return $null }
    throw 'Could not inspect fixture schedule.'
}
function Wait-For([string]$label, [scriptblock]$condition, [int]$maxSeconds = 150, [int]$interval = 5) {
    $timer = [Diagnostics.Stopwatch]::StartNew(); $lastMessage = -30
    while ($timer.Elapsed.TotalSeconds -lt $maxSeconds) {
        if (& $condition) { return }
        if ($timer.Elapsed.TotalSeconds -ge $lastMessage + 30) { Write-Output ("WAIT {0}: {1}s" -f $label, [int]$timer.Elapsed.TotalSeconds); $lastMessage = $timer.Elapsed.TotalSeconds }
        Start-Sleep -Seconds $interval
    }
    throw "Timed out: $label"
}
function Invoke-Json([string]$functionName, $payload) {
    $payloadPath = Join-Path $runDirectory 'payload.json'; $responsePath = Join-Path $runDirectory 'response.json'
    Write-JsonFile $payloadPath $payload
    $meta = Aws-Json @('lambda', 'invoke', '--function-name', $functionName, '--invocation-type', 'RequestResponse', '--payload', "fileb://$payloadPath", '--cli-binary-format', 'raw-in-base64-out', $responsePath)
    @{ Meta = $meta; Body = (Get-Content -LiteralPath $responsePath -Raw | ConvertFrom-Json) }
}
function Expiry-Payload($hold) { @{ holdId=$hold.holdId; eventId=$hold.eventId; expiresAt=([DateTimeOffset]$hold.expiresAt).ToUnixTimeSeconds() } }
function Pass([string]$name, $detail) { $checks.Add(@{name=$name; passed=$true; detail=$detail}); Write-Output "PASS $name" }
try {
    $identity = Aws-Json @('sts', 'get-caller-identity')
    Assert ($identity.Account -eq $ExpectedAccountId) 'Wrong AWS account.'
    $data = @{}; $expiry = @{}
    $dataStack = (Aws-Json @('cloudformation', 'describe-stacks', '--stack-name', $DataStackName)).Stacks[0]
    $expiryStack = (Aws-Json @('cloudformation', 'describe-stacks', '--stack-name', $ExpiryStackName)).Stacks[0]
    foreach ($output in $dataStack.Outputs) { $data[$output.OutputKey]=$output.OutputValue }
    foreach ($output in $expiryStack.Outputs) { $expiry[$output.OutputKey]=$output.OutputValue }
    Assert ($expiryStack.StackStatus -in @('CREATE_COMPLETE','UPDATE_COMPLETE')) 'Expiry stack is not ready.'
    & dotnet build $fixtureProject --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Fixture build failed.' }
    $state = Fixture 'create'
    $normal = ($state.holds | Where-Object name -eq 'normal').hold
    $fast = ($state.holds | Where-Object name -eq 'fast').hold
    $bound = ($state.holds | Where-Object name -eq 'bound').hold
    $released = ($state.holds | Where-Object name -eq 'released').hold
    Write-Output ('Created isolated fixtures. Normal hold deadline: ' + $normal.expiresAt)
    foreach ($entry in $state.holds) {
        $candidate = $entry.hold
        Wait-For ('schedule for ' + $entry.name) { $null -ne (Schedule $candidate) }
        $job = Schedule $candidate
        Assert ($job.ActionAfterCompletion -eq 'DELETE' -and $job.FlexibleTimeWindow.Mode -eq 'OFF') 'Schedule lifecycle configuration is incorrect.'
    }
    Pass 'Holds Stream automatically registered all four schedules' @{ count=4; autoDelete=$true }
    $early = Invoke-Json $expiry['ExpiryFunctionName'] (Expiry-Payload $normal)
    Assert ($early.Meta.FunctionError -and (Hold-Row $normal).status.S -eq 'HELD') 'Early invocation released a live hold.'
    Pass 'Live Lambda rejects invocation before expiresAt' @{ earlyInvocationRejected=$true }
    $before = Schedule $normal
    $record = @{Records=@(@{eventName='INSERT'; eventID='fixture-retry'; dynamodb=@{SequenceNumber='100'; NewImage=@{
        status=@{S='HELD'}; holdId=@{S=$normal.holdId}; eventId=@{S=$state.eventId}; expiresAt=@{N=([string](Expiry-Payload $normal).expiresAt)}
    }}})}
    $duplicate = Invoke-Json $expiry['RegistrationFunctionName'] $record
    Assert (!$duplicate.Meta.FunctionError -and @($duplicate.Body.batchItemFailures).Count -eq 0) 'Duplicate registration failed.'
    $after = Schedule $normal
    Assert ($before.CreationDate -eq $after.CreationDate) 'Retry replaced the schedule.'
    Pass 'Duplicate stream callback reuses the existing schedule' @{ sameCreationDate=$true }
    $updatePath = Join-Path $runDirectory 'bind.json'
    Write-JsonFile $updatePath @{TableName=$data['HoldsTableName']; Key=@{holdId=@{S=$bound.holdId}}; UpdateExpression='SET boundOrderId = :order'; ConditionExpression='eventId = :event AND #state = :held'; ExpressionAttributeNames=@{'#state'='status'}; ExpressionAttributeValues=@{':order'=@{S='ord_scheduler_test'}; ':event'=@{S=$state.eventId}; ':held'=@{S='HELD'}}}
    $null = Aws-Json @('dynamodb', 'update-item', '--cli-input-json', "file://$updatePath")
    $null = Fixture 'release'
    Wait-For 'accelerated fixture expires automatically (raw DynamoDB reads only)' { (Hold-Row $fast).status.S -eq 'EXPIRED' } 300 8
    Assert ((Seat-Row 'A03').status.S -eq 'AVAILABLE') 'Fast seat was not released.'
    Assert ((Seat-Row ('COUNTER#' + $fast.userId)).reservedCount.N -eq '0') 'Fast counter was not decremented.'
    Pass 'Scheduler invokes worker and expires the accelerated fixture without read-triggered expiry' @{ acceleratedFixture=$true }
    $state = Fixture 'rehold'
    $reheld = ($state.holds | Where-Object name -eq 'reheld').hold
    Wait-For 'reheld fixture schedule' { $null -ne (Schedule $reheld) }
    $wrongDeadline = Expiry-Payload $reheld; $wrongDeadline.expiresAt = (Expiry-Payload $fast).expiresAt
    $mismatch = Invoke-Json $expiry['ExpiryFunctionName'] $wrongDeadline
    Assert (!$mismatch.Meta.FunctionError -and !$mismatch.Body.expired) 'Mismatched deadline was accepted.'
    foreach ($attempt in 1..3) {
        $replay = Invoke-Json $expiry['ExpiryFunctionName'] (Expiry-Payload $fast)
        Assert (!$replay.Meta.FunctionError -and !$replay.Body.expired) 'Duplicate old callback failed.'
    }
    Assert ((Seat-Row 'A03').holdId.S -eq $reheld.holdId -and (Seat-Row ('COUNTER#' + $reheld.userId)).reservedCount.N -eq '1') 'Old job affected reheld seat/counter.'
    Pass 'Stale and duplicate callbacks do not affect a new hold or decrement twice' @{ duplicateInvocations=3; mismatchedDeadlineRejected=$true }
    Wait-For 'released and bound schedules complete' { $null -eq (Schedule $released) -and $null -eq (Schedule $bound) } 150
    Assert ((Hold-Row $released).status.S -eq 'RELEASED' -and (Seat-Row 'A05').revision.N -eq '2') 'Scheduled retry changed an already released hold.'
    $boundResult = Invoke-Json $expiry['ExpiryFunctionName'] (Expiry-Payload $bound)
    Assert (!$boundResult.Meta.FunctionError -and !$boundResult.Body.expired -and (Hold-Row $bound).status.S -eq 'HELD') 'Order-bound hold was released.'
    Pass 'Released and order-bound holds remain safe' @{ boundPreserved=$true; releasedRevision=2 }
    $deadline = [DateTimeOffset]$normal.expiresAt
    $remaining = [Math]::Max(30, [int]($deadline.AddMinutes(3) - [DateTimeOffset]::UtcNow).TotalSeconds)
    Wait-For 'full 10-minute hold expires automatically (no Get/Release calls)' { (Hold-Row $normal).status.S -eq 'EXPIRED' } $remaining 15
    $normalRow = Hold-Row $normal
    $expiresAt = [long]$normalRow.expiresAt.N; $finishedAt = [long]$normalRow.finishedAt.N
    $storedDuration = $expiresAt - [long]$normalRow.createdAt.N
    Assert ($storedDuration -ge 599 -and $storedDuration -le 600 -and $finishedAt -ge $expiresAt) 'Hold deadline or duration is incorrect.'
    Assert ((Seat-Row 'A01').status.S -eq 'AVAILABLE' -and (Seat-Row 'A02').status.S -eq 'AVAILABLE') 'Normal seats were not released.'
    Assert ((Seat-Row ('COUNTER#' + $normal.userId)).reservedCount.N -eq '0') 'Normal user counter was not decremented.'
    Wait-For 'completed normal schedule auto-deletes' { $null -eq (Schedule $normal) } 90
    Pass 'TC05 full 10-minute wall-clock expiry and automatic schedule deletion' @{nominalHoldSeconds=600; storedDurationSeconds=$storedDuration; delayAfterDeadlineSeconds=($finishedAt-$expiresAt); autoDelete=$true}
    foreach ($queueUrl in @($expiry['RegistrationFailureQueueUrl'], $expiry['ExpiryFailureQueueUrl'])) {
        $attributes = (Aws-Json @('sqs', 'get-queue-attributes', '--queue-url', $queueUrl, '--attribute-names', 'ApproximateNumberOfMessages', 'ApproximateNumberOfMessagesNotVisible')).Attributes
        Assert ($attributes.ApproximateNumberOfMessages -eq '0' -and $attributes.ApproximateNumberOfMessagesNotVisible -eq '0') 'Failure queue is not empty; investigate before completion.'
    }
    Pass 'Registration/delivery/async failure queues are empty' @{ queues=2 }
}
catch { $failure = $_.Exception.Message; Write-Output ('FAIL Scheduler checks: ' + $failure) }
finally {
    if (Test-Path -LiteralPath $statePath) {
        try {
            $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
            $null = Fixture 'cleanup'
            foreach ($entry in $state.holds) {
                $raw = & aws scheduler delete-schedule --name ('expire-' + $entry.hold.holdId) --group-name $expiry['ScheduleGroupName'] @connection 2>&1
                if ($LASTEXITCODE -ne 0 -and ($raw | Out-String) -notmatch 'ResourceNotFoundException') { throw 'Could not clean a fixture schedule.' }
            }
            $cleanupSucceeded = $true
        }
        catch { $failure = (($failure, ('Cleanup failed: ' + $_.Exception.Message)) | Where-Object { $_ }) -join '; ' }
    }
    $report = [ordered]@{accountId=$ExpectedAccountId; region=$Region; expiryStack=$ExpiryStackName; eventId=$state.eventId; testRunId=$state.runId; apiDeployed=$false; passed=$checks.Count; failure=$failure; cleanupSucceeded=$cleanupSucceeded; checks=@($checks.ToArray())}
    Write-JsonFile $EvidencePath $report
}
if ($failure -or !$cleanupSucceeded) { throw "Scheduler checks did not complete: $failure. See $EvidencePath" }
Write-Output ('Scheduler checks passed: ' + $checks.Count + '; cleanup=' + $cleanupSucceeded)
