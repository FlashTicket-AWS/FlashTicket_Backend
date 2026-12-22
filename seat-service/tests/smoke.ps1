# Requires PowerShell 7. Build the API first. Starts and stops its own server.
$ErrorActionPreference = 'Stop'
$apiDll = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../src/SeatService.Api/bin/Debug/net8.0/SeatService.Api.dll'))
if (!(Test-Path -LiteralPath $apiDll)) { throw 'Build SeatService.Api first.' }
$baseUrl = 'http://127.0.0.1:15080'
$startInfo = [Diagnostics.ProcessStartInfo]::new('dotnet')
$startInfo.ArgumentList.Add($apiDll)
$startInfo.ArgumentList.Add('--urls')
$startInfo.ArgumentList.Add($baseUrl)
$startInfo.Environment['ASPNETCORE_ENVIRONMENT'] = 'Development'
$startInfo.UseShellExecute = $false
$startInfo.CreateNoWindow = $true
$startInfo.RedirectStandardOutput = $true
$startInfo.RedirectStandardError = $true
$apiProcess = [Diagnostics.Process]::Start($startInfo)
$outputTask = $apiProcess.StandardOutput.ReadToEndAsync()
$errorTask = $apiProcess.StandardError.ReadToEndAsync()

function Request([string]$path, [string]$method = 'Get', [string]$user = '', [string]$body = '') {
    $requestArgs = @{ Uri = "$baseUrl$path"; Method = $method; SkipHttpErrorCheck = $true; NoProxy = $true; TimeoutSec = 3 }
    if ($user) { $requestArgs.Headers = @{ 'X-User-Id' = $user } }
    if ($body) { $requestArgs.ContentType = 'application/json'; $requestArgs.Body = $body }
    Invoke-WebRequest @requestArgs
}
function Assert-Status($response, [int]$expected) {
    if ([int]$response.StatusCode -ne $expected) { throw "Expected $expected; received $($response.StatusCode): $($response.Content)" }
}
try {
    $ready = $false
    for ($attempt = 0; $attempt -lt 10; $attempt++) {
        try { Assert-Status (Request '/health') 200; $ready = $true; break }
        catch { if ($apiProcess.HasExited) { throw 'Local API exited during startup.' }; Start-Sleep -Milliseconds 200 }
    }
    if (!$ready) { throw 'Local API did not become ready.' }
    Assert-Status (Request '/events') 200
    Assert-Status (Request '/events/evt_01') 200
    Assert-Status (Request '/events/evt_01/seats') 200
    Assert-Status (Request '/events/missing') 404
    Assert-Status (Request '/events/evt_01/holds' Post '' '{"seatIds":["A01"]}') 401
    $holdResponse = Request '/events/evt_01/holds' Post 'thai' '{"seatIds":["A01","A02"]}'
    Assert-Status $holdResponse 201
    $holdId = ($holdResponse.Content | ConvertFrom-Json).holdId
    $conflict = Request '/events/evt_01/holds' Post 'khoi' '{"seatIds":["A01"]}'
    Assert-Status $conflict 409
    if (($conflict.Content | ConvertFrom-Json).error.code -ne 'SEAT_NOT_AVAILABLE') { throw 'Wrong conflict body.' }
    Assert-Status (Request "/holds/$holdId" Get 'khoi') 404
    Assert-Status (Request "/holds/$holdId" Get 'thai') 200
    Assert-Status (Request "/holds/$holdId" Delete 'thai') 204
    $snapshot = (Request '/events/evt_01/seats').Content | ConvertFrom-Json
    if (($snapshot.seats | Where-Object seatId -eq 'A01').status -ne 'AVAILABLE') { throw 'Seat was not released.' }
    Assert-Status (Request '/events/evt_01/holds' Post 'thai' '{broken') 400
    'PASS HTTP smoke: reads, auth, create, conflict, ownership, release, invalid JSON.'
}
finally {
    if (!$apiProcess.HasExited) { $apiProcess.Kill($true) }
    $apiProcess.WaitForExit()
    if (!$ready) { $outputTask.GetAwaiter().GetResult(); $errorTask.GetAwaiter().GetResult() }
    $apiProcess.Dispose()
}
