# Only run after explicitly selecting an AWS profile or a DynamoDB Local endpoint.
# Conditional writes preserve existing inventory, holds and sales.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_.-]{3,255}$')][string]$EventsTable,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_.-]{3,255}$')][string]$SeatsTable,
    [Parameter(Mandatory)][string]$AwsProfile,
    [string]$Region = 'ap-southeast-1',
    [string]$EndpointUrl
)
$ErrorActionPreference = 'Stop'
$sample = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../data/event.json') -Raw | ConvertFrom-Json
$tempFile = Join-Path ([IO.Path]::GetTempPath()) ('flashticket-seed-' + [Guid]::NewGuid().ToString('N') + '.json')
$connectionArgs = @('--profile', $AwsProfile, '--region', $Region, '--no-cli-pager')
if ($EndpointUrl) { $connectionArgs += @('--endpoint-url', $EndpointUrl) }

function Write-SeedItem([string]$table, [string]$partitionKey, [hashtable]$item) {
    [IO.File]::WriteAllText($tempFile, ($item | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
    $result = & aws dynamodb put-item --table-name $table --item "file://$tempFile" `
        --condition-expression "attribute_not_exists($partitionKey)" @connectionArgs 2>&1
    if ($LASTEXITCODE -ne 0) {
        if (($result | Out-String) -match 'ConditionalCheckFailedException') {
            Write-Output "Skipped existing item in $table."
        } else { throw "Seed failed for ${table}: $($result | Out-String)" }
    } else { Write-Output "Created item in $table." }
}

try {
    Write-SeedItem $EventsTable 'eventId' @{
        eventId = @{S = $sample.eventId}; name = @{S = $sample.name}
        startsAt = @{S = $sample.startsAt}; venue = @{S = $sample.venue}
    }
    for ($seatNumber = 1; $seatNumber -le $sample.seatCount; $seatNumber++) {
        Write-SeedItem $SeatsTable 'eventId' @{
            eventId = @{S = $sample.eventId}; seatId = @{S = ('A{0:00}' -f $seatNumber)}
            entityType = @{S = 'SEAT'}; price = @{N = [string]$sample.seatPrice}
            status = @{S = 'AVAILABLE'}; revision = @{N = '0'}
        }
    }
}
finally {
    if (Test-Path -LiteralPath $tempFile) { Remove-Item -LiteralPath $tempFile }
}
