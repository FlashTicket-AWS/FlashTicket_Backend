[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]{12}$')][string]$ExpectedAccountId,
    [switch]$AllowAwsWrites,
    [string]$AwsProfile = 'flashticket-seat',
    [ValidateSet('ap-south-1')][string]$Region = 'ap-south-1',
    [string]$StackName = 'flashticket-seat-data-dev',
    [string]$EvidencePath
)
$ErrorActionPreference = 'Stop'
if (!$AllowAwsWrites) { throw 'Pass -AllowAwsWrites to create/delete isolated test fixtures in AWS. This test uses AWS capacity.' }
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$EvidencePath) { $EvidencePath = Join-Path $repoRoot 'docs/evidence/dynamodb-holds-checks.json' }
$evidenceDirectory = Split-Path -Parent ([IO.Path]::GetFullPath($EvidencePath))
New-Item -ItemType Directory -Path $evidenceDirectory -Force | Out-Null
$stackJson = & aws cloudformation describe-stacks --stack-name $StackName --profile $AwsProfile --region $Region --no-cli-pager --output json
if ($LASTEXITCODE -ne 0) { throw 'Could not read data stack outputs.' }
$stack = ($stackJson | ConvertFrom-Json).Stacks[0]
$outputs = @{}
foreach ($stackOutput in $stack.Outputs) { $outputs[$stackOutput.OutputKey] = $stackOutput.OutputValue }
$testProject = Join-Path $repoRoot 'seat-service/tests/SeatService.DynamoChecks'
& dotnet run --project $testProject -- --allow-test-writes --profile $AwsProfile --account $ExpectedAccountId `
    --events $outputs['EventsTableName'] --seats $outputs['SeatsTableName'] --holds $outputs['HoldsTableName'] --evidence $EvidencePath
if ($LASTEXITCODE -ne 0) { throw "Transaction checks failed. Read $EvidencePath and confirm fixture cleanup before retrying." }
