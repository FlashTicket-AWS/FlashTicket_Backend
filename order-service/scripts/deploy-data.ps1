[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]{12}$')][string]$ExpectedAccountId,
    [string]$AwsProfile = 'flashticket-seat',
    [ValidateSet('dev','test')][string]$Stage = 'dev',
    [string]$Owner = 'thai'
)
$ErrorActionPreference = 'Stop'
# Intentionally no seed step: application orders must originate from validated Seat holds.
& (Join-Path $PSScriptRoot '../../infra/deploy-stack.ps1') -ExpectedAccountId $ExpectedAccountId -AwsProfile $AwsProfile `
    -TemplateFile (Join-Path $PSScriptRoot '../infra/data.yaml') -StackName "flashticket-order-data-$Stage" `
    -ParameterOverrides @("Stage=$Stage", "Owner=$Owner")
