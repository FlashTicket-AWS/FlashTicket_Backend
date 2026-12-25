[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]{12}$')][string]$ExpectedAccountId,
    [string]$AwsProfile = 'flashticket-seat',
    [ValidateSet('dev','test')][string]$Stage = 'dev'
)
$ErrorActionPreference = 'Stop'
# Event bus, Seat internal workflows for Order, SEAT-12 scheduler and Pipes. Needs the data stack.
& (Join-Path $PSScriptRoot '../../infra/deploy-stack.ps1') -ExpectedAccountId $ExpectedAccountId -AwsProfile $AwsProfile `
    -TemplateFile (Join-Path $PSScriptRoot '../infra/integration.yaml') -StackName "flashticket-seat-integration-$Stage" `
    -ParameterOverrides @("Stage=$Stage", "DataStackName=flashticket-seat-data-$Stage")
