[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]{12}$')][string]$ExpectedAccountId,
    [string]$AwsProfile = 'flashticket-seat',
    [ValidateSet('ap-south-1')][string]$Region = 'ap-south-1',
    [ValidateSet('dev', 'test')][string]$Stage = 'dev',
    [ValidatePattern('^[A-Za-z0-9_-]+$')][string]$Owner = 'thai'
)
$ErrorActionPreference = 'Stop'
$connectionArgs = @('--profile', $AwsProfile, '--region', $Region, '--no-cli-pager')
$actualAccount = & aws sts get-caller-identity --query Account --output text @connectionArgs
if ($LASTEXITCODE -ne 0) { throw 'Cannot validate the AWS session.' }
if (($actualAccount | Out-String).Trim() -ne $ExpectedAccountId) { throw 'Wrong AWS account. Nothing was deployed.' }
$templatePath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../infra/data.yaml'))
& aws cloudformation deploy --template-file $templatePath --stack-name "flashticket-seat-data-$Stage" `
    --parameter-overrides "Stage=$Stage" "Owner=$Owner" `
    --tags Project=flashticket "Owner=$Owner" "Stage=$Stage" `
    --no-fail-on-empty-changeset @connectionArgs
if ($LASTEXITCODE -ne 0) { throw 'Data deployment failed. Inspect CloudFormation before retrying.' }
& aws cloudformation describe-stacks --stack-name "flashticket-seat-data-$Stage" `
    --query 'Stacks[0].{Status:StackStatus,Outputs:Outputs}' @connectionArgs
if ($LASTEXITCODE -ne 0) { throw 'Deployment finished but readback failed. Inspect the stack before retrying.' }
