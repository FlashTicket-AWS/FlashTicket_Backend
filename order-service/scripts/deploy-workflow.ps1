[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]{12}$')][string]$ExpectedAccountId,
    [string]$AwsProfile = 'flashticket-seat',
    [ValidateSet('dev','test')][string]$Stage = 'dev',
    # Optional SES sender. Creating the identity sends a verification email that the owner must click.
    [string]$SenderEmail = ''
)
$ErrorActionPreference = 'Stop'
# Payment workflow, tickets, email, OrderPaid/OrderFailed and HoldExpired consumer.
# Needs flashticket-order-data-<stage> and flashticket-seat-integration-<stage>.
& (Join-Path $PSScriptRoot '../../infra/deploy-stack.ps1') -ExpectedAccountId $ExpectedAccountId -AwsProfile $AwsProfile `
    -TemplateFile (Join-Path $PSScriptRoot '../infra/workflow.yaml') -StackName "flashticket-order-workflow-$Stage" `
    -ParameterOverrides @("Stage=$Stage", "DataStackName=flashticket-order-data-$Stage",
        "SeatIntegrationStackName=flashticket-seat-integration-$Stage", "SenderEmail=$SenderEmail")
