[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]{12}$')][string]$ExpectedAccountId,
    [string]$AwsProfile = 'flashticket-seat',
    [ValidateSet('ap-south-1')][string]$Region = 'ap-south-1',
    [ValidateSet('dev','test')][string]$Stage = 'dev',
    [string]$Owner = 'thai',
    [switch]$RemoveFailedStack
)
$ErrorActionPreference = 'Stop'
$connection = @('--profile', $AwsProfile, '--region', $Region, '--no-cli-pager')
$account = & aws sts get-caller-identity @connection --query Account --output text
if ($LASTEXITCODE -ne 0 -or ($account | Out-String).Trim() -ne $ExpectedAccountId) { throw 'Wrong AWS account or invalid session.' }
$template = Join-Path $PSScriptRoot '../infra/data.yaml'
$stackName = "flashticket-order-data-$Stage"
$raw = & aws cloudformation describe-stacks --stack-name $stackName @connection --output json 2>&1
if ($LASTEXITCODE -eq 0) {
    $stack = ($raw | ConvertFrom-Json).Stacks[0]
    if ($stack.StackStatus -eq 'ROLLBACK_COMPLETE') {
        if (!$RemoveFailedStack) { throw 'Previous deployment failed. Inspect evidence, renew login if needed; -RemoveFailedStack only removes metadata with no physical resources.' }
        $resources = & aws cloudformation list-stack-resources --stack-name $stackName @connection --output json | ConvertFrom-Json
        if ($LASTEXITCODE -ne 0 -or @($resources.StackResourceSummaries | Where-Object { $_.PhysicalResourceId }).Count) {
            throw 'Failed stack lists physical resources. Not deleted; inspect retained tables manually.'
        }
        & aws cloudformation delete-stack --stack-name $stackName @connection
        if ($LASTEXITCODE -ne 0) { throw 'Failed stack metadata was not removed.' }
        & aws cloudformation wait stack-delete-complete --stack-name $stackName @connection
        if ($LASTEXITCODE -ne 0) { throw 'Failed stack metadata cleanup incomplete.' }
    }
} elseif (($raw | Out-String) -notmatch 'does not exist') { throw 'Could not inspect existing Order stack.' }
& aws cloudformation deploy --template-file $template --stack-name "flashticket-order-data-$Stage" `
    --parameter-overrides "Stage=$Stage" "Owner=$Owner" --tags Project=flashticket Service=order "Owner=$Owner" `
    --no-fail-on-empty-changeset @connection
if ($LASTEXITCODE -ne 0) { throw 'Order data deployment failed. Inspect CloudFormation before retrying.' }
# Intentionally no seed step: application orders must originate from validated Seat holds.
& aws cloudformation describe-stacks --stack-name "flashticket-order-data-$Stage" @connection --query 'Stacks[0].{Status:StackStatus,Outputs:Outputs}' --output json
if ($LASTEXITCODE -ne 0) { throw 'Could not read back the deployed Order stack.' }
