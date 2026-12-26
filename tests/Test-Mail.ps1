#requires -Version 7.4
param([Parameter(Mandatory)][string]$Executable, [string]$Image)
$ErrorActionPreference='Stop'
$exe=(Resolve-Path -LiteralPath $Executable).Path
$run='lm-'+[guid]::NewGuid().ToString('N').Substring(0,10)
$root=(New-Item -ItemType Directory -Path (Join-Path $env:TEMP $run)).FullName
$oldToken=$env:LITEMAIL_TOKEN
$env:LITEMAIL_TOKEN=[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$listener=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
$listener.Start()
$port=$listener.LocalEndpoint.Port
$listener.Stop()
function Wait-MailServer {
    foreach($i in 1..80) {
        try {
            $health=Invoke-RestMethod "http://127.0.0.1:$port/health" -TimeoutSec 1
            if($health.test -and $health.mode -eq 'service'){
                $reader=Invoke-WebRequest "http://127.0.0.1:$port/message.html"
                $mailHome=Invoke-WebRequest "http://127.0.0.1:$port/"
                if ($reader.Headers['Content-Security-Policy'][0] -notmatch "frame-ancestors 'self'" -or
                    $mailHome.Headers['Content-Security-Policy'][0] -notmatch "frame-ancestors 'none'") {
                    throw 'Incorrect frame policy'
                }
                return
            }
        } catch { if ($_.Exception.Message -eq "Incorrect frame policy") { throw } }
        Start-Sleep -Milliseconds 250
    }
    throw 'Test service unavailable'
}
function Test-MailHost([string]$Label) {
    $data=(New-Item -ItemType Directory -Path (Join-Path $root $Label)).FullName
    $mail=[Net.Mail.MailMessage]::new("sender-$Label@example.test","$Label@example.test",'Orchid receipt','Orchid message')
    $mail.Headers.Add('Message-ID',"<$Label@example.test>")
    $mail.Attachments.Add([Net.Mail.Attachment]::new([IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes('fixture bytes')),'note.txt','text/plain'))
    $smtp=[Net.Mail.SmtpClient]::new('127.0.0.1',3025)
    try { $smtp.Send($mail) } finally { $smtp.Dispose(); $mail.Dispose() }
    foreach($pass in 'first','restart'){
        if($Label -eq 'windows'){
            $server=Start-Process $exe -WindowStyle Hidden -PassThru -Environment @{
                LITEMAIL_TOKEN=$null
                LITEMAIL_DATA_DIR=$data; LITEMAIL_PORT="$port"; LITEMAIL_TEST='1'; LITEMAIL_MODE='service'
            } -RedirectStandardError "$root/$pass.err"
        }else{
            docker run --name "$run-app" --network $run -d -p "127.0.0.1:${port}:8080" -v "${data}:/data" -e LITEMAIL_TOKEN -e LITEMAIL_TEST=1 -e LITEMAIL_MODE=service $Image
            if($LASTEXITCODE){throw 'Container startup failed'}
        }
        try {
            Wait-MailServer
            if($Label -eq 'windows'){
                $env:LITEMAIL_TOKEN=Get-Content -Raw (Join-Path $data 'config/access.key')
            }
            node (Join-Path $PSScriptRoot 'protocol.mjs') $port $Label $pass
            if($LASTEXITCODE){throw "Mailbox test failed in $root"}
        } finally {
            if($Label -eq 'windows'){
                if(!$server.HasExited){$server.Kill();$server.WaitForExit()}
                Get-Content "$root/$pass.err"
            }else{
                docker logs "$run-app"
                docker container rm -f "$run-app"
            }
        }
    }
}
try {
    docker network create $run
    if($LASTEXITCODE){throw 'Cannot create test network'}
    docker run -d --name "$run-mail" --network $run --network-alias greenmail -p 127.0.0.1:3025:3025 -p 127.0.0.1:3143:3143 greenmail/standalone:2.1.3
    if($LASTEXITCODE){throw 'GreenMail requires free local ports 3025 and 3143'}
    foreach($i in 1..50){
        if((docker logs "$run-mail" 2>&1 | Out-String) -match 'Starting GreenMail|GreenMail.*started'){break}
        Start-Sleep -Milliseconds 250
    }
    Start-Sleep -Seconds 1
    Test-MailHost windows
    if($Image){Test-MailHost linux}
} finally {
    $env:LITEMAIL_TOKEN=$oldToken
    docker container rm -f "$run-mail"
    docker network rm $run
}
