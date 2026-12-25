# Creates/updates the CloudFormation service role used by every FlashTicket stack.
# Why: CloudFormation rejects the forwarded `aws login` session ("security token
# included in the request is invalid") for every resource type, while the same
# session works for direct API calls. A service role makes CloudFormation use its
# own credentials. Compatible with Windows PowerShell 5.1 and PowerShell 7.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]{12}$')][string]$ExpectedAccountId,
    [string]$AwsProfile = 'flashticket-seat'
)
$ErrorActionPreference = 'Stop'
$roleName = 'flashticket-cfn-deploy'
$common = @('--profile', $AwsProfile, '--no-cli-pager')
$account = & aws sts get-caller-identity @common --query Account --output text
if ($LASTEXITCODE -ne 0 -or ($account | Out-String).Trim() -ne $ExpectedAccountId) { throw 'Wrong AWS account or expired session.' }
$trustFile = Join-Path ([IO.Path]::GetTempPath()) ('ft-trust-' + [Guid]::NewGuid().ToString('N') + '.json')
$trust = '{"Version":"2012-10-17","Statement":[{"Effect":"Allow","Principal":{"Service":"cloudformation.amazonaws.com"},"Action":"sts:AssumeRole","Condition":{"StringEquals":{"aws:SourceAccount":"' + $ExpectedAccountId + '"}}}]}'
[IO.File]::WriteAllText($trustFile, $trust, [Text.UTF8Encoding]::new($false))
$policyFile = Join-Path $PSScriptRoot 'cfn-deploy-policy.json'
try {
    # Path /deploy/ keeps this role outside the role/flashticket-* scope it can manage.
    # Windows PowerShell 5.1 turns native stderr into a terminating error under Stop.
    $ErrorActionPreference = 'Continue'
    $null = & aws iam get-role --role-name $roleName @common 2>&1
    $exists = $LASTEXITCODE -eq 0
    $ErrorActionPreference = 'Stop'
    if (!$exists) {
        & aws iam create-role --role-name $roleName --path /deploy/ --assume-role-policy-document "file://$trustFile" `
            --description 'CloudFormation service role for FlashTicket stacks' --tags Key=Project,Value=flashticket @common | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Could not create deploy role.' }
    } else {
        & aws iam update-assume-role-policy --role-name $roleName --policy-document "file://$trustFile" @common
    }
    & aws iam put-role-policy --role-name $roleName --policy-name FlashTicketStacks --policy-document "file://$policyFile" @common
    if ($LASTEXITCODE -ne 0) { throw 'Could not update deploy role policy.' }
    Write-Output "arn:aws:iam::${ExpectedAccountId}:role/deploy/$roleName"
}
finally { Remove-Item -LiteralPath $trustFile -ErrorAction SilentlyContinue }
