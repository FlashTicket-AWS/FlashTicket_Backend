# Shared deploy for FlashTicket CloudFormation stacks (Windows PowerShell 5.1 / PowerShell 7).
# - verifies the account before any change;
# - removes a ROLLBACK_COMPLETE stack only when it owns no live physical resource;
# - packages local files (Step Functions definitions) into the existing SAM artifact bucket;
# - deploys with the flashticket-cfn-deploy service role (see cfn-deploy-role.ps1).
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]{12}$')][string]$ExpectedAccountId,
    [Parameter(Mandatory)][string]$TemplateFile,
    [Parameter(Mandatory)][ValidatePattern('^flashticket-[a-z0-9-]+$')][string]$StackName,
    [string[]]$ParameterOverrides = @(),
    [string]$AwsProfile = 'flashticket-seat',
    [ValidateSet('ap-south-1')][string]$Region = 'ap-south-1'
)
$ErrorActionPreference = 'Stop'
$connection = @('--profile', $AwsProfile, '--region', $Region, '--no-cli-pager')
function Invoke-Aws([string[]]$arguments) {
    # Native stderr must not become a terminating error in Windows PowerShell 5.1.
    $previous = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    $output = & aws @arguments @connection 2>&1
    $code = $LASTEXITCODE; $ErrorActionPreference = $previous
    # ToString avoids Out-String console-width wrapping that splits error messages.
    $text = (@($output) | ForEach-Object { $_.ToString() }) -join "`n"
    return [pscustomobject]@{ Code = $code; Text = $text }
}
$identity = Invoke-Aws @('sts', 'get-caller-identity', '--query', 'Account', '--output', 'text')
if ($identity.Code -ne 0 -or $identity.Text.Trim() -ne $ExpectedAccountId) { throw 'Wrong AWS account or expired session. Run aws login first.' }
$roleArn = "arn:aws:iam::${ExpectedAccountId}:role/deploy/flashticket-cfn-deploy"
$existing = Invoke-Aws @('cloudformation', 'describe-stacks', '--stack-name', $StackName, '--query', 'Stacks[0].StackStatus', '--output', 'text')
if ($existing.Code -eq 0 -and $existing.Text.Trim() -eq 'ROLLBACK_COMPLETE') {
    $resources = Invoke-Aws @('cloudformation', 'list-stack-resources', '--stack-name', $StackName, '--output', 'json')
    if ($resources.Code -ne 0) { throw 'Could not inspect failed stack.' }
    $live = @(($resources.Text | ConvertFrom-Json).StackResourceSummaries | Where-Object {
        $_.PhysicalResourceId -and $_.ResourceStatus -notin @('DELETE_COMPLETE', 'DELETE_SKIPPED') })
    if ($live.Count) { throw "Failed stack $StackName still owns resources; inspect manually." }
    Write-Output "Removing failed stack metadata $StackName (no live resources)."
    $null = Invoke-Aws @('cloudformation', 'delete-stack', '--stack-name', $StackName, '--role-arn', $roleArn)
    $wait = Invoke-Aws @('cloudformation', 'wait', 'stack-delete-complete', '--stack-name', $StackName)
    if ($wait.Code -ne 0) { throw 'Failed stack metadata cleanup did not complete.' }
} elseif ($existing.Code -ne 0 -and $existing.Text -notmatch 'does not exist') { throw "Could not inspect $StackName." }
$bucket = Invoke-Aws @('cloudformation', 'describe-stacks', '--stack-name', 'aws-sam-cli-managed-default',
    '--query', "Stacks[0].Outputs[?OutputKey=='SourceBucket'].OutputValue", '--output', 'text')
if ($bucket.Code -ne 0 -or !$bucket.Text.Trim()) { throw 'Artifact bucket stack aws-sam-cli-managed-default not found.' }
$packaged = Join-Path ([IO.Path]::GetTempPath()) ("$StackName-" + [Guid]::NewGuid().ToString('N') + '.yaml')
try {
    $package = Invoke-Aws @('cloudformation', 'package', '--template-file', $TemplateFile, '--s3-bucket', $bucket.Text.Trim(),
        '--s3-prefix', $StackName, '--output-template-file', $packaged)
    if ($package.Code -ne 0) { throw "Packaging failed: $($package.Text)" }
    $deploy = @('cloudformation', 'deploy', '--template-file', $packaged, '--stack-name', $StackName, '--role-arn', $roleArn,
        '--capabilities', 'CAPABILITY_IAM', 'CAPABILITY_NAMED_IAM', '--no-fail-on-empty-changeset',
        '--tags', 'Project=flashticket', 'Owner=thai')
    if ($ParameterOverrides.Count) { $deploy += @('--parameter-overrides') + $ParameterOverrides }
    $result = Invoke-Aws $deploy
    Write-Output $result.Text.Trim()
    if ($result.Code -ne 0) {
        $events = Invoke-Aws @('cloudformation', 'describe-stack-events', '--stack-name', $StackName, '--max-items', '40',
            '--query', "StackEvents[?contains(ResourceStatus,'FAILED')].[LogicalResourceId,ResourceStatusReason]", '--output', 'text')
        Write-Output $events.Text
        throw "Deployment of $StackName failed."
    }
    $outputs = Invoke-Aws @('cloudformation', 'describe-stacks', '--stack-name', $StackName, '--query', 'Stacks[0].Outputs', '--output', 'json')
    Write-Output $outputs.Text
}
finally { Remove-Item -LiteralPath $packaged -ErrorAction SilentlyContinue }
