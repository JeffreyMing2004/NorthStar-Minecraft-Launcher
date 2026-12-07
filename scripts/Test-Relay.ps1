$ErrorActionPreference = 'Stop'
$taskRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$taskFixture = Join-Path $taskRoot ('target/relay-tests/' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $taskFixture -Force | Out-Null
$taskProxies = @(1..28 | ForEach-Object { @{ name = "fixture-$_"; remote_port = 50000 + $_; use_encryption = $true; use_compression = $false } })
$taskCatalog = @{ nodes = @(@{ info = @{ id = 'fixture'; name = 'Local fixture'; server_addr = '127.0.0.1'; server_port = 7000; public_host = '127.0.0.1' }; user = 'test-only'; login_fail_exit = $true; heartbeat_interval = 20; heartbeat_timeout = 90; proxies = $taskProxies }) }
$taskCatalogPath = Join-Path $taskFixture 'nodes.json'
$taskCatalog | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $taskCatalogPath -Encoding utf8
$taskAccessPath = Join-Path $taskFixture 'access.json'
'{"members":[],"host_keys":[]}' | Set-Content -LiteralPath $taskAccessPath -Encoding utf8
Push-Location (Join-Path $taskRoot 'ui')
try {
    dotnet build NorthStar.Relay -c Debug --nologo
    if ($LASTEXITCODE) { throw 'Relay build failed.' }
    $taskListener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $taskListener.Start()
    $taskPort = $taskListener.LocalEndpoint.Port
    $taskListener.Stop()
    $taskUrl = "http://127.0.0.1:$taskPort"
    $taskStart = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $taskStart.UseShellExecute = $false
    $taskStart.CreateNoWindow = $true
    $taskStart.WorkingDirectory = Join-Path $taskRoot 'ui'
    foreach ($taskArg in @('NorthStar.Relay/bin/Debug/net10.0/nscl-relay.dll', '--catalog', $taskCatalogPath, '--access', $taskAccessPath, '--urls', $taskUrl, '--Logging:LogLevel:Default', 'Warning')) { $taskStart.ArgumentList.Add($taskArg) }
    $taskProcess = [Diagnostics.Process]::Start($taskStart)
    try {
        $taskDeadline = (Get-Date).AddSeconds(20)
        do {
            try { $taskHealth = Invoke-RestMethod "$taskUrl/v1/frpc/health" -TimeoutSec 1; break } catch { Start-Sleep -Milliseconds 100 }
        } while ((Get-Date) -lt $taskDeadline -and !$taskProcess.HasExited)
        if (!$taskHealth -or $taskHealth.protocol -ne 1 -or $taskHealth.max_hosts -ne 28) { throw 'Relay health did not become ready.' }
        $taskBody = @{ candidates = @('fixture'); avoid = @() } | ConvertTo-Json
        $taskRooms = @()
        foreach ($taskIndex in 1..28) { $taskRooms += Invoke-RestMethod "$taskUrl/v1/frpc/rooms" -Method Post -Body $taskBody -ContentType application/json }
        if (@($taskRooms.route.proxy.remote_port | Sort-Object -Unique).Count -ne 28) { throw 'Relay allocated a tunnel twice.' }
        $taskOverflow = Invoke-WebRequest "$taskUrl/v1/frpc/rooms" -Method Post -Body $taskBody -ContentType application/json -SkipHttpErrorCheck
        if ($taskOverflow.StatusCode -ne 409) { throw 'Host quota was not enforced.' }
        $taskRoom = $taskRooms[0]
        $taskPublic = Invoke-RestMethod "$taskUrl/v1/frpc/rooms/$($taskRoom.room)"
        if ($taskPublic.PSObject.Properties.Name -contains 'owner_token' -or $taskPublic.PSObject.Properties.Name -contains 'route') { throw 'Public room response leaked credentials.' }
        $taskUnauthorized = Invoke-WebRequest "$taskUrl/v1/frpc/rooms/$($taskRoom.room)" -Method Delete -SkipHttpErrorCheck
        if ($taskUnauthorized.StatusCode -ne 401) { throw 'Room removal accepted an unauthorized request.' }
        $taskOwner = @{ Authorization = 'Bearer ' + $taskRoom.owner_token }
        $taskStatus = Invoke-RestMethod "$taskUrl/v1/frpc/rooms/$($taskRoom.room)/status" -Headers $taskOwner
        if (!$taskStatus.open) { throw 'Owner heartbeat failed.' }
        Invoke-RestMethod "$taskUrl/v1/frpc/rooms/$($taskRoom.room)" -Method Delete -Headers $taskOwner | Out-Null
        $taskReplacement = Invoke-RestMethod "$taskUrl/v1/frpc/rooms" -Method Post -Body $taskBody -ContentType application/json
        if (!$taskReplacement.room) { throw 'Released tunnel could not be allocated again.' }
        $taskTicket = Invoke-RestMethod "$taskUrl/v1/frpc/rooms/$($taskReplacement.room)/tickets" -Method Post -Body (@{ challenge = ('a' * 64) } | ConvertTo-Json) -ContentType application/json
        if ($taskTicket.signature.Count -ne 32 -or $taskTicket.challenge -ne ('a' * 64)) { throw 'Legacy ticket response format changed.' }
        $taskBadTicket = Invoke-WebRequest "$taskUrl/v1/frpc/rooms/$($taskReplacement.room)/tickets" -Method Post -Body '{"challenge":"invalid"}' -ContentType application/json -SkipHttpErrorCheck
        if ($taskBadTicket.StatusCode -ne 400) { throw 'Invalid ticket challenge was accepted.' }
        Write-Output 'Relay integration passed: health, 28 exclusive leases, quota, credential privacy, owner authorization, heartbeat and release.'
        dotnet run --project NorthStar.Core.Tests -- --relay-integration $taskUrl $taskAccessPath
        if ($LASTEXITCODE) { throw 'HTTP byte relay integration failed.' }
    } finally { if (!$taskProcess.HasExited) { $taskProcess.Kill($true) }; $taskProcess.Dispose() }
} finally { Pop-Location }
