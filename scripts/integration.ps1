#requires -Version 5.1
<#
    Реальный интеграционный прогон ZnakScanBridge.exe (headless):
    health → pair → tasks → claim → result → ack → long-poll → лимит 20 МБ,
    плюс проверки 401 без токена и отсутствия содержимого кодов в журнале.

    Пример:  pwsh -File .\scripts\integration.ps1 -Keep
#>
param(
    [string]$Exe = (Join-Path $PSScriptRoot '..\dist\ZnakScanBridge.exe'),
    [int]$Port = 0,
    [switch]$Keep
)

$ErrorActionPreference = 'Stop'
try {
    [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
    $OutputEncoding = [Console]::OutputEncoding
} catch { }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$Exe = (Resolve-Path $Exe).Path
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
$root = Join-Path $repo ".tmp\integration-$stamp"
$proc = $null
$checks = New-Object System.Collections.Generic.List[object]
$failed = $false
$auth = ''
$base = ''

function Add-Check([string]$name, [bool]$ok, [string]$detail = '') {
    $checks.Add([pscustomobject]@{ Check = $name; Ok = $ok; Detail = $detail })
    $color = if ($ok) { 'Green' } else { 'Red' }
    $mark = if ($ok) { 'PASS' } else { 'FAIL' }
    Write-Host ("  [{0}] {1} {2}" -f $mark, $name, $detail) -ForegroundColor $color
    if (-not $ok) { throw "Проверка не пройдена: $name $detail" }
}

function Free-Port {
    $listener = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $p = ([System.Net.IPEndPoint]$listener.LocalEndpoint).Port
    $listener.Stop()
    return $p
}

function Invoke-Curl {
    param(
        [string]$Method = 'GET',
        [string]$Path,
        [string]$OutFile,
        [string]$Token = '',
        [string[]]$Extra = @(),
        [int]$TimeoutSec = 30
    )
    $arguments = @('-s','-S','-X',$Method,'-o',$OutFile,'-w','%{http_code}','--max-time',"$TimeoutSec")
    if ($Token) { $arguments += @('-H',"Authorization: Bearer $Token") }
    if ($Extra.Count -gt 0) { $arguments += $Extra }
    $arguments += $Path
    $code = & curl.exe @arguments 2>$null
    if ($LASTEXITCODE -ne 0 -and -not $code) { throw "curl.exe завершился с кодом $LASTEXITCODE ($Path)" }
    return [int]$code
}

function Read-Json([string]$path) {
    return (Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json)
}

try {
    New-Item -ItemType Directory -Force $root | Out-Null
    $inDir = Join-Path $root 'In'
    $outDir = Join-Path $root 'Out'
    $procDir = Join-Path $root 'Processed'
    New-Item -ItemType Directory -Force $inDir, $outDir, $procDir | Out-Null

    if (-not $Port) { $Port = Free-Port }
    $base = "http://127.0.0.1:$Port"
    $configPath = Join-Path $root 'config.json'
    $health = Join-Path $root 'health.json'
    $tasksFile = Join-Path $root 'tasks.json'
    $statusFile = Join-Path $root 'status.json'

    Write-Host "`nZnakScan Bridge integration — $Exe" -ForegroundColor Cyan
    Write-Host "  root: $root"
    Write-Host "  port: $Port"

    $proc = Start-Process -FilePath $Exe -PassThru -WindowStyle Hidden -ArgumentList @(
        '--headless',
        '--config', $configPath,
        '--in', $inDir,
        '--out', $outDir,
        '--processed', $procDir,
        '--port', $Port,
        '--run-seconds', '180'
    )

    $ready = $false
    $deadline = (Get-Date).AddSeconds(40)
    while ((Get-Date) -lt $deadline) {
        if ($proc.HasExited) { break }
        try {
            $code = & curl.exe -s -o $health -w '%{http_code}' --max-time 2 "$base/health" 2>$null
            if ($code -eq '200') { $ready = $true; break }
        } catch { }
        Start-Sleep -Milliseconds 300
    }

    if (-not $ready) {
        $log = Get-ChildItem (Join-Path $root 'logs') -Filter '*.log' -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($log) { Get-Content -LiteralPath $log.FullName -Tail 40 | Write-Host }
        $err = Join-Path $env:TEMP 'ZnakScanBridge-headless-error.txt'
        if (Test-Path $err) { Get-Content $err -Raw | Write-Host }
        throw 'Bridge не поднял /health за 40 секунд.'
    }
    Add-Check 'GET /health без токена' $true "HTTP 200, version=$((Read-Json $health).version)"

    $cfg = Read-Json $configPath
    $token = $cfg.token
    $auth = "Authorization: Bearer $token"
    Add-Check 'Токен сгенерирован' ($token.Length -ge 40) "длина $($token.Length), config.json на месте"

    $code = Invoke-Curl -Path "$base/status" -OutFile (Join-Path $root 'noauth.json')
    Add-Check 'GET /status без токена → 401' ($code -eq 401) "HTTP $code"

    $code = Invoke-Curl -Path "$base/status" -OutFile (Join-Path $root 'badauth.json') -Token 'wrong-token-12345678901234567890'
    Add-Check 'GET /status с неверным токеном → 401' ($code -eq 401) "HTTP $code"

    $pairBody = Join-Path $root 'pair.json'
    $pairJson = @{ token = $token; device = 'IntegrationPhone'; platform = 'android' } | ConvertTo-Json -Compress
    [System.IO.File]::WriteAllText($pairBody, $pairJson, (New-Object System.Text.UTF8Encoding($false)))
    $code = Invoke-Curl -Method 'POST' -Path "$base/pair" -OutFile (Join-Path $root 'pair-response.json') `
        -Extra @('-H','Content-Type: application/json','--data-binary',"@$pairBody")
    $pair = Read-Json (Join-Path $root 'pair-response.json')
    Add-Check 'POST /pair с токеном' ($code -eq 200 -and $pair.ok -and $pair.device.name -eq 'IntegrationPhone') "HTTP $code"

    $uploadPath = Join-Path $root 'passport.png'
    $uploadBytes = [System.Text.Encoding]::UTF8.GetBytes("PNG-DEMO-SECRET-42`r`n")
    [System.IO.File]::WriteAllBytes($uploadPath, $uploadBytes)
    $code = Invoke-Curl -Method 'POST' -Path "$base/upload?name=..%2Fpassport.png" `
        -OutFile (Join-Path $root 'upload.json') -Token $token `
        -Extra @('-H','Content-Type: image/png','--data-binary',"@$uploadPath")
    $upload = Read-Json (Join-Path $root 'upload.json')
    $uploadOk = $code -eq 200 -and $upload.ok -and ($upload.saved -like 'upload_*_passport.png') -and
                ((Split-Path -Parent $upload.path) -eq $outDir) -and (Test-Path -LiteralPath $upload.path)
    Add-Check 'POST /upload raw с именем ../' $uploadOk "HTTP $code, saved=$($upload.saved)"
    if ($uploadOk) {
        $savedBytes = [System.IO.File]::ReadAllBytes($upload.path)
        $same = [System.Convert]::ToBase64String($savedBytes) -eq [System.Convert]::ToBase64String($uploadBytes)
        Add-Check 'Содержимое upload сохранено без изменений' $same "$($savedBytes.Length) bytes"
    }

    $code = Invoke-Curl -Method 'POST' -Path "$base/upload?name=" `
        -OutFile (Join-Path $root 'upload-noname.json') -Token $token `
        -Extra @('-H','Content-Type: application/octet-stream','--data-binary',"@$uploadPath")
    Add-Check 'POST /upload с пустым именем → 400' ($code -eq 400) "HTTP $code"

    $code = Invoke-Curl -Method 'POST' -Path "$base/upload?name=x.bin" `
        -OutFile (Join-Path $root 'upload-noauth.json') -Token '' `
        -Extra @('-H','Content-Type: application/octet-stream','--data-binary',"@$uploadPath")
    Add-Check 'POST /upload без токена → 401' ($code -eq 401) "HTTP $code"

    $code = Invoke-Curl -Path "$base/tasks" -OutFile $tasksFile -Token $token
    $tasks = Read-Json $tasksFile
    Add-Check 'GET /tasks (пустая очередь)' ($code -eq 200 -and $tasks.count -eq 0) "HTTP $code, count=$($tasks.count)"

    $taskContent = "code,value`r`nSECRET-CODE-42,ok`r`n"
    $taskPath = Join-Path $inDir 'task001.csv'
    [System.IO.File]::WriteAllText($taskPath, $taskContent, (New-Object System.Text.UTF8Encoding($false)))

    $deadline = (Get-Date).AddSeconds(20)
    $taskId = $null
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 400
        $null = Invoke-Curl -Path "$base/tasks" -OutFile $tasksFile -Token $token
        $tasks = Read-Json $tasksFile
        $found = @($tasks.tasks | Where-Object { $_.file -eq 'task001.csv' })
        if ($found.Count -eq 1) { $taskId = $found[0].id; break }
    }
    Add-Check 'Задание из In появилось в /tasks' ($null -ne $taskId) "id=$taskId"

    $expectedSha = (Get-FileHash -LiteralPath $taskPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $task = @($tasks.tasks | Where-Object { $_.id -eq $taskId })[0]
    Add-Check 'sha256 задания совпадает' ($task.sha256 -eq $expectedSha) $task.sha256

    $code = Invoke-Curl -Path "$base/task" -OutFile (Join-Path $root 'legacy-task.json') -Token $token
    $legacy = Read-Json (Join-Path $root 'legacy-task.json')
    Add-Check 'GET /task (legacy) отдаёт задание' ($code -eq 200 -and $legacy.name -eq 'task001.csv' -and $legacy.sha256 -eq $expectedSha) "HTTP $code, $($legacy.name)"

    $code = Invoke-Curl -Path "$base/task/file?name=task001.csv" -OutFile (Join-Path $root 'download.csv') -Token $token
    $downloaded = [System.IO.File]::ReadAllText((Join-Path $root 'download.csv'), [System.Text.Encoding]::UTF8)
    Add-Check 'GET /task/file' ($code -eq 200 -and $downloaded -eq $taskContent) "HTTP $code, $(($downloaded).Length) символов"

    $encodedName = '%D0%9F%D1%80%D0%B8%D1%91%D0%BC%D0%BA%D0%B0+%D0%98%D0%B2%D0%B0%D0%BD'
    $code = Invoke-Curl -Method 'POST' -Path "$base/tasks/$taskId/claim" -OutFile (Join-Path $root 'claim-a.json') `
        -Token $token -Extra @('-H','X-Device-Id: phone-A',"-H","X-Device-Name: $encodedName",'-H','Content-Length: 0')
    $claimA = Read-Json (Join-Path $root 'claim-a.json')
    Add-Check 'Claim телефона A' ($code -eq 200 -and $claimA.status -eq 'claimed') "HTTP $code, TTL=$($claimA.ttl_seconds)s"
    Add-Check 'X-Device-Name сохранён (URL-decoded UTF-8)' ($claimA.claimed_by_name -eq 'Приёмка Иван' -and $claimA.claimed_by -eq 'phone-A') $claimA.claimed_by_name
    Add-Check 'Claim отдаёт claimed_at/claim_expires_at' ($null -ne $claimA.claimed_at -and $null -ne $claimA.claim_expires_at) ''

    $code = Invoke-Curl -Method 'POST' -Path "$base/tasks/$taskId/claim" -OutFile (Join-Path $root 'claim-b.json') `
        -Token $token -Extra @('-H','X-Device-Id: phone-B','-H','Content-Length: 0')
    $claimB = Read-Json (Join-Path $root 'claim-b.json')
    Add-Check 'Второй телефон не может взять задание' ($code -eq 409 -and $claimB.error -eq 'already_claimed') "HTTP $code"
    Add-Check '409 содержит имя владельца' ($claimB.claim.device_name -eq 'Приёмка Иван') $claimB.claim.device_name

    $code = Invoke-Curl -Method 'POST' -Path "$base/tasks/$taskId/release" -OutFile (Join-Path $root 'release.json') -Token $token -Extra @('-H','Content-Length: 0')
    $release = Read-Json (Join-Path $root 'release.json')
    Add-Check 'POST /tasks/{id}/release снимает захват' ($code -eq 200 -and -not $release.already -and $release.status -eq 'pending') "HTTP $code, released_from=$($release.released_from)"
    Add-Check 'release возвращает пакет в pending' ($release.task.status -eq 'pending' -and $null -eq $release.task.claimed_by_name) ''

    $null = Invoke-Curl -Path "$base/tasks" -OutFile $tasksFile -Token $token
    $tasksAfterRelease = Read-Json $tasksFile
    Add-Check 'Пакет снова виден в /tasks как pending' (@($tasksAfterRelease.tasks | Where-Object { $_.id -eq $taskId -and $_.status -eq 'pending' }).Count -eq 1) "count=$($tasksAfterRelease.count)"

    $code = Invoke-Curl -Method 'POST' -Path "$base/tasks/$taskId/release" -OutFile (Join-Path $root 'release2.json') -Token $token -Extra @('-H','Content-Length: 0')
    $release2 = Read-Json (Join-Path $root 'release2.json')
    Add-Check 'Повторный release идемпотентен' ($code -eq 200 -and $release2.already -and $release2.status -eq 'pending') "HTTP $code"

    $code = Invoke-Curl -Method 'POST' -Path "$base/tasks/$taskId/claim" -OutFile (Join-Path $root 'claim-b2.json') `
        -Token $token -Extra @('-H','X-Device-Id: phone-B','-H','Content-Length: 0')
    $claimB2 = Read-Json (Join-Path $root 'claim-b2.json')
    Add-Check 'После release пакет берёт другой телефон' ($code -eq 200 -and $claimB2.status -eq 'claimed' -and $claimB2.claimed_by -eq 'phone-B') "HTTP $code"

    $resultPath = Join-Path $root 'result.csv'
    [System.IO.File]::WriteAllText($resultPath, "code,result`r`nSECRET-CODE-42,ok`r`n", (New-Object System.Text.UTF8Encoding($false)))
    $code = Invoke-Curl -Method 'POST' -Path "$base/result?task_id=$taskId" -OutFile (Join-Path $root 'result-response.json') `
        -Token $token -Extra @('-F',"task_id=$taskId",'-F',"file=@$resultPath;type=text/csv;filename=result.csv")
    $result = Read-Json (Join-Path $root 'result-response.json')
    $savedExists = $result.path -and (Test-Path -LiteralPath $result.path)
    Add-Check 'POST /result (multipart)' ($code -eq 200 -and $result.saved -and $savedExists) "HTTP $code, $($result.name)"
    Add-Check 'Результат сохранён в Out' ((Split-Path -Parent $result.path) -eq $outDir) $result.path

    $code = Invoke-Curl -Path "$base/tasks/$taskId/status" -OutFile (Join-Path $root 'task-status.json') -Token $token
    $taskStatus = Read-Json (Join-Path $root 'task-status.json')
    Add-Check 'GET /tasks/{id}/status: результат привязан' ($code -eq 200 -and $null -ne $taskStatus.result_received_at) "HTTP $code"

    $code = Invoke-Curl -Method 'POST' -Path "$base/tasks/$taskId/ack" -OutFile (Join-Path $root 'ack.json') -Token $token -Extra @('-H','Content-Length: 0')
    $ack = Read-Json (Join-Path $root 'ack.json')
    Add-Check 'POST /tasks/{id}/ack' ($code -eq 200 -and $ack.status -eq 'done') "HTTP $code"
    Add-Check 'Файл перемещён в Processed' ($ack.processed_path -and (Test-Path -LiteralPath $ack.processed_path) -and -not (Test-Path -LiteralPath $taskPath)) $ack.processed_path

    $code = Invoke-Curl -Path "$base/tasks" -OutFile $tasksFile -Token $token
    $tasks = Read-Json $tasksFile
    Add-Check 'Обработанное задание больше не отдаётся' ($tasks.count -eq 0) "count=$($tasks.count)"

    $code = Invoke-Curl -Method 'POST' -Path "$base/tasks/$taskId/ack" -OutFile (Join-Path $root 'ack2.json') -Token $token -Extra @('-H','Content-Length: 0')
    $ack2 = Read-Json (Join-Path $root 'ack2.json')
    Add-Check 'Повторный ack идемпотентен' ($code -eq 200 -and $ack2.already_done) "HTTP $code"

    # Long-poll: запрос висит, пока в In не появится новый пакет.
    $task2Path = Join-Path $inDir 'task002.json'
    $lpOut = Join-Path $root 'longpoll.json'
    $job = Start-Job -ScriptBlock {
        param($url, $bearer, $out)
        try {
            $r = Invoke-RestMethod -Uri $url -Headers @{ Authorization = "Bearer $bearer" } -TimeoutSec 25
            $r | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $out -Encoding UTF8
        } catch { $_.Exception.Message | Set-Content -LiteralPath $out -Encoding UTF8 }
    } -ArgumentList "$base/tasks?wait=10", $token, $lpOut
    Start-Sleep -Seconds 2
    [System.IO.File]::WriteAllText($task2Path, '{"codes":["SECRET-CODE-42"]}', (New-Object System.Text.UTF8Encoding($false)))
    $null = Wait-Job -Job $job -Timeout 25
    $lp = Read-Json $lpOut
    $lpFiles = @($lp.tasks | ForEach-Object { $_.file })
    Add-Check 'Long-poll /tasks?wait=10 вернул новый пакет' ($lpFiles -contains 'task002.json') ($lpFiles -join ', ')
    Remove-Job -Job $job -Force

    # Лимит размера: 21 МБ > 20 МБ.
    $big = Join-Path $root 'big.csv'
    $fs = [System.IO.File]::Create($big)
    $fs.SetLength(21MB)
    $fs.Dispose()
    $code = Invoke-Curl -Method 'POST' -Path "$base/result?task_id=$taskId" -OutFile (Join-Path $root 'big-response.json') `
        -Token $token -Extra @('-F',"task_id=$taskId",'-F',"file=@$big;type=text/csv;filename=big.csv") -TimeoutSec 60
    Add-Check 'Результат > 20 МБ отклонён (413)' ($code -eq 413) "HTTP $code"
    Remove-Item -LiteralPath $big -Force

    $null = Invoke-Curl -Path "$base/status" -OutFile $statusFile -Token $token
    $statusRaw = Get-Content -LiteralPath $statusFile -Raw -Encoding UTF8
    $status = $statusRaw | ConvertFrom-Json
    Add-Check 'GET /status: счётчики и последние операции' ($status.ok -and $status.counts.done_today -ge 1 -and @($status.recent).Count -ge 3) "done=$($status.counts.done_today), recent=$(@($status.recent).Count)"
    Add-Check 'Токен не возвращается в /status' (-not $statusRaw.Contains($token)) ''

    $logFile = Get-ChildItem (Join-Path $root 'logs') -Filter '*.log' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    $logText = if ($logFile) { Get-Content -LiteralPath $logFile.FullName -Raw -Encoding UTF8 } else { '' }
    Add-Check 'Журнал не содержит содержимого кодов' ($logText.Length -gt 0 -and -not $logText.Contains('SECRET-CODE-42')) "$($logFile.Name)"
    Add-Check 'Журнал не содержит токен' (-not $logText.Contains($token)) ''

    $local = @($status.recent | Where-Object { $_.ip -eq '127.0.0.1' })
    Add-Check 'Запросы с localhost приняты (LAN-фильтр не блокирует локальные)' ($local.Count -ge 1) "записей: $($local.Count)"

    Write-Host "`nИТОГ: все проверки пройдены ($($checks.Count))." -ForegroundColor Green
}
catch {
    $failed = $true
    Write-Host "`nИТОГ: FAIL — $($_.Exception.Message)" -ForegroundColor Red
    $log = Get-ChildItem (Join-Path $root 'logs') -Filter '*.log' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($log) {
        Write-Host "`n--- журнал ($($log.Name)) ---" -ForegroundColor Yellow
        Get-Content -LiteralPath $log.FullName -Tail 60 | Write-Host
    }
}
finally {
    if ($proc -and -not $proc.HasExited) {
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 300
    }
    if (-not $Keep) {
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
    } else {
        Write-Host "`nДанные прогона сохранены: $root" -ForegroundColor DarkGray
    }
    if ($failed) { exit 1 } else { exit 0 }
}
