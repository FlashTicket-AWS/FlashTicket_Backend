[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]{12}$')][string]$ExpectedAccountId,
    [string]$AwsProfile = 'flashticket-seat',
    [ValidateSet('ap-south-1')][string]$Region = 'ap-south-1',
    [ValidateSet('dev','test')][string]$Stage = 'dev',
    [string]$DataStackName,
    [switch]$RemoveFailedStack
)
$ErrorActionPreference = 'Stop'
if (!$DataStackName) { $DataStackName = "flashticket-seat-data-$Stage" }
$stackName = "flashticket-seat-expiry-$Stage"
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$connection = @('--profile', $AwsProfile, '--region', $Region, '--no-cli-pager')
$identity = & aws sts get-caller-identity @connection --output json | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or $identity.Account -ne $ExpectedAccountId) { throw 'Wrong AWS account or expired session. Nothing deployed.' }
# SEAT-12 now runs in flashticket-seat-integration-<stage> (Step Functions + Pipes). Both stacks
# use the same schedule group and Holds Stream, so never deploy this Lambda variant next to it.
$ErrorActionPreference = 'Continue'
$null = & aws cloudformation describe-stacks --stack-name "flashticket-seat-integration-$Stage" @connection 2>&1
$integrationExists = $LASTEXITCODE -eq 0
$ErrorActionPreference = 'Stop'
if ($integrationExists) { throw 'flashticket-seat-integration stack already provides SEAT-12. Remove it first if you really want the Lambda variant.' }
# Check the currently blocked service before creating/uploading deployment resources again.
$null = & aws lambda get-account-settings @connection --output json
if ($LASTEXITCODE -ne 0) { throw 'AWS Lambda access is still denied. Contact AWS Support; no new deployment was attempted.' }
$data = & aws cloudformation describe-stacks --stack-name $DataStackName @connection --output json | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or !@($data.Stacks[0].Outputs | Where-Object OutputKey -eq 'HoldsStreamArn').Count) {
    throw 'Data stack must export HoldsStreamArn before deploying expiry workers.'
}
$stackRaw = & aws cloudformation describe-stacks --stack-name $stackName @connection --output json 2>&1
if ($LASTEXITCODE -eq 0) {
    $existing = ($stackRaw | ConvertFrom-Json).Stacks[0]
    if ($existing.StackStatus -eq 'ROLLBACK_COMPLETE') {
        if (!$RemoveFailedStack) { throw 'Failed stack metadata remains. Review it, then rerun with -RemoveFailedStack if only deleted resources remain.' }
        $resources = & aws cloudformation list-stack-resources --stack-name $stackName @connection --output json | ConvertFrom-Json
        if ($LASTEXITCODE -ne 0 -or @($resources.StackResourceSummaries | Where-Object ResourceStatus -ne 'DELETE_COMPLETE').Count) {
            throw 'Failed stack still lists resources that are not deleted. Inspect manually; not removed.'
        }
        & aws cloudformation delete-stack --stack-name $stackName @connection
        if ($LASTEXITCODE -ne 0) { throw 'Could not remove failed stack metadata.' }
        & aws cloudformation wait stack-delete-complete --stack-name $stackName @connection
        if ($LASTEXITCODE -ne 0) { throw 'Failed stack cleanup did not finish.' }
    }
} elseif (($stackRaw | Out-String) -notmatch 'does not exist') { throw 'Could not inspect current expiry stack.' }
$env:SAM_CLI_TELEMETRY = '0'
Push-Location $repoRoot
try {
    & sam validate --lint --template-file seat-service/infra/expiry.yaml --region $Region
    if ($LASTEXITCODE -ne 0) { throw 'SAM validation failed.' }
    & sam build --template-file seat-service/infra/expiry.yaml --build-dir .aws-sam/expiry-build
    if ($LASTEXITCODE -ne 0) { throw 'SAM build failed.' }
    & sam deploy --template-file .aws-sam/expiry-build/template.yaml --stack-name $stackName --resolve-s3 `
        --s3-prefix $stackName --capabilities CAPABILITY_IAM --parameter-overrides "DataStackName=$DataStackName" "Stage=$Stage" Owner=thai `
        --profile $AwsProfile --region $Region --no-confirm-changeset --no-fail-on-empty-changeset
    if ($LASTEXITCODE -ne 0) { throw 'Expiry deployment failed. Inspect CloudFormation events before retrying.' }
}
finally { Pop-Location }
