#requires -Version 7.4
# Exercise the real account API and key ring with a disconnected synthetic account.
$ErrorActionPreference = 'Stop'
$root = (New-Item -ItemType Directory -Path (Join-Path $env:TEMP ([guid]::NewGuid()))).FullName
$exe = (Resolve-Path "$PSScriptRoot/../server/bin/Release/net10.0/LiteMail.Server.exe").Path
$token = [guid]::NewGuid().ToString('N')
$headers = @{ Authorization = "Bearer $token" }
$fixture = @{
    email='user@example.test'; name='Synthetic'; provider='imap'; enabled=$false
    secret='synthetic in'; smtpPassword='synthetic out'; days=30; bodyDays=1
    servers=@{
        incoming=@{host='in.example.test'; port=993; security='tls'}
        outgoing=@{host='out.example.test'; port=587; security='starttls'}
        separate=$true
    }
}
foreach ($pass in 1..2) {
    $socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
    $socket.Start()
    $port = $socket.LocalEndpoint.Port
    $socket.Stop()
    $url = "http://127.0.0.1:$port/api/v1/accounts"
    $process = Start-Process -FilePath $exe -WindowStyle Hidden -PassThru -Environment @{
        LITEMAIL_DATA_DIR=$root; LITEMAIL_MODE='service'; LITEMAIL_TEST='0'
        LITEMAIL_PORT="$port"; LITEMAIL_TOKEN=$token; LITEMAIL_PARENT_PID="$PID"
    }
    try {
        foreach ($attempt in 1..50) {
            if ($process.HasExited) { throw 'Startup failed' }
            try { $null = Invoke-RestMethod $url -Headers $headers; break }
            catch { Start-Sleep -Milliseconds 100 }
        }
        $post = @{Uri=$url; Headers=$headers; Method='Post'; ContentType='application/json'}
        if ($pass -eq 1) {
            $ms = @{ provider='microsoft'; email='outlook@example.test'; name='Test'; enabled=$false; secret='injected' }
            $response = Invoke-WebRequest @post -Body ($ms | ConvertTo-Json) -SkipHttpErrorCheck
            if ($response.StatusCode -ne 400) { throw 'Microsoft password accepted' }
            $ms.secret = ''
            $response = Invoke-WebRequest "$url/microsoft" -Method Post -Headers $headers -ContentType 'application/json' -Body ($ms | ConvertTo-Json) -SkipHttpErrorCheck
            if ($response.StatusCode -ne 400 -or $response.Content -notmatch 'microsoft-client-id.txt') {
                throw 'Missing Microsoft client ID was not explained'
            }
            $fixture.id = (Invoke-RestMethod @post -Body ($fixture | ConvertTo-Json -Depth 6)).id
            $identities = @(
                @{ id='primary'; name='Synthetic'; email=$fixture.email; default=$false }
                @{ id=[guid]::NewGuid().ToString(); name='Alias'; email='alias@example.test'; replyTo='reply@example.test'; default=$true }
            )
            $identityUrl = "$url/$($fixture.id)/identities"
            $invalid = @($identities[1])
            $response = Invoke-WebRequest $identityUrl -Method Put -Headers $headers -ContentType 'application/json' -Body (ConvertTo-Json -InputObject $invalid) -SkipHttpErrorCheck
            if ($response.StatusCode -ne 400) { throw 'Invalid identity list accepted' }
            $null = Invoke-RestMethod $identityUrl -Method Put -Headers $headers -ContentType 'application/json' -Body (ConvertTo-Json -InputObject $identities)
        }
        $result = Invoke-WebRequest $url -Headers $headers
        $account = ($result.Content | ConvertFrom-Json)[0]
        if ($result.Content -match 'synthetic in|synthetic out|"secret"|"smtpPassword"' -or
            !$account.configured -or $account.enabled -or $account.servers.outgoing.port -ne 587) {
            throw 'Account projection failed'
        }
        if ($account.identities.Count -ne 2 -or ($account.identities | Where-Object default).email -ne 'alias@example.test') {
            throw 'Sender identity did not persist'
        }
        $fixture.secret = $fixture.smtpPassword = ''
        $null = Invoke-RestMethod @post -Body ($fixture | ConvertTo-Json -Depth 6)
        if ($pass -eq 2) {
            $fixture.servers.outgoing.host = 'changed.example.test'
            $response = Invoke-WebRequest @post -Body ($fixture | ConvertTo-Json -Depth 6) -SkipHttpErrorCheck
            if ($response.StatusCode -ne 400) { throw 'Stored password redirection accepted' }
        }
    } finally {
        if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
    }
}
Write-Output 'Disconnected account API, key persistence, redaction and edit guards passed'
