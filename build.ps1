#requires -Version 5.1
<#
    ZnakScan Bridge — сборка self-contained single-file exe.
    Требуется .NET 8 SDK. Скрипт не требует прав администратора.
#>
param(
    [switch]$SkipTests,
    [switch]$SkipClean,
    # Сборка в отдельную папку: удобно, когда dist\ZnakScanBridge.exe уже запущен.
    [string]$DistDir
)

$ErrorActionPreference = 'Stop'
try {
    [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
    $OutputEncoding = [Console]::OutputEncoding
} catch { }
$bridge = $PSScriptRoot
$app = Join-Path $bridge 'src\ZnakScanBridge.App\ZnakScanBridge.csproj'
$tests = Join-Path $bridge 'tests\ZnakScanBridge.Core.Tests\ZnakScanBridge.Core.Tests.csproj'
$appTests = Join-Path $bridge 'tests\ZnakScanBridge.App.Tests\ZnakScanBridge.App.Tests.csproj'
$dist = if ([string]::IsNullOrWhiteSpace($DistDir)) {
    Join-Path $bridge 'dist'
} else {
    [System.IO.Path]::GetFullPath($DistDir)
}
$exe = Join-Path $dist 'ZnakScanBridge.exe'

function Resolve-Dotnet8 {
    $candidates = @()
    if ($env:DOTNET8_ROOT) { $candidates += (Join-Path $env:DOTNET8_ROOT 'dotnet.exe') }
    if ($env:DOTNET_ROOT) { $candidates += (Join-Path $env:DOTNET_ROOT 'dotnet.exe') }
    $candidates += (Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe')
    $candidates += 'D:\dotnet8\dotnet.exe'
    $candidates += (Join-Path $bridge '..\.tools\dotnet8\dotnet.exe')
    $candidates += 'C:\Program Files\dotnet\dotnet.exe'

    $onPath = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if ($onPath) { $candidates += $onPath.Source }

    foreach ($candidate in $candidates) {
        if (-not (Test-Path -LiteralPath $candidate)) { continue }
        try {
            $sdks = & $candidate --list-sdks 2>$null
            if ($sdks -match '^8\.') { return $candidate }
        } catch { }
    }

    throw "Не найден .NET 8 SDK. Установите его с https://dot.net или задайте DOTNET8_ROOT."
}

$dotnet = Resolve-Dotnet8
$version = & $dotnet --version
Write-Host "ZnakScan Bridge build" -ForegroundColor Cyan
Write-Host "  dotnet: $dotnet ($version)"

Push-Location $bridge
try {
    if (-not $SkipClean -and (Test-Path $dist)) {
        Get-ChildItem -LiteralPath $dist -Force | Remove-Item -Recurse -Force
    }
    New-Item -ItemType Directory -Force $dist | Out-Null

    if (-not $SkipTests) {
        Write-Host "`n== Тесты Core ==" -ForegroundColor Cyan
        & $dotnet test $tests -c Release --nologo -v:m
        if ($LASTEXITCODE -ne 0) { throw "Тесты Core не прошли (exit $LASTEXITCODE)." }

        Write-Host "`n== Тесты UI (STA, буфер обмена) ==" -ForegroundColor Cyan
        & $dotnet test $appTests -c Release --nologo -v:m
        if ($LASTEXITCODE -ne 0) { throw "Тесты UI не прошли (exit $LASTEXITCODE)." }
    }

    Write-Host "`n== Публикация ==" -ForegroundColor Cyan
    & $dotnet publish $app -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -p:PublishTrimmed=false `
        -o $dist --nologo -v:m
    if ($LASTEXITCODE -ne 0) { throw "Публикация не удалась (exit $LASTEXITCODE)." }

    if (-not (Test-Path -LiteralPath $exe)) { throw "Не найден $exe" }

    # Lite build: framework-dependent, ~0.6 MB. Needs .NET 8 Desktop Runtime on the
    # target machine, so it ships next to the self-contained exe, never instead of it.
    Write-Host "`n== Публикация lite (framework-dependent) ==" -ForegroundColor Cyan
    $liteDir = Join-Path $dist '.lite'
    & $dotnet publish $app -c Release -r win-x64 --self-contained false `
        -p:PublishSingleFile=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -p:PublishTrimmed=false `
        -o $liteDir --nologo -v:m
    if ($LASTEXITCODE -ne 0) { throw "Публикация lite не удалась (exit $LASTEXITCODE)." }
    $liteBuilt = Join-Path $liteDir 'ZnakScanBridge.exe'
    if (-not (Test-Path -LiteralPath $liteBuilt)) { throw "Не найден $liteBuilt" }
    $lite = Join-Path $dist 'ZnakScanBridge-lite.exe'
    Move-Item -LiteralPath $liteBuilt -Destination $lite -Force
    Remove-Item -LiteralPath $liteDir -Recurse -Force

    $file = Get-Item -LiteralPath $exe
    $hash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    $sizeMb = [math]::Round($file.Length / 1MB, 1)
    $liteFile = Get-Item -LiteralPath $lite
    $liteHash = (Get-FileHash -LiteralPath $lite -Algorithm SHA256).Hash.ToLowerInvariant()
    $liteKb = [math]::Round($liteFile.Length / 1KB)
    $sumFile = Join-Path $dist 'SHA256SUMS.txt'
    @(
        "$hash  ZnakScanBridge.exe"
        "$liteHash  ZnakScanBridge-lite.exe"
    ) | Set-Content -LiteralPath $sumFile -Encoding ASCII

    Write-Host "`nГотово." -ForegroundColor Green
    Write-Host ("  {0}" -f $exe)
    Write-Host ("  размер: {0} МБ ({1:N0} байт)" -f $sizeMb, $file.Length)
    Write-Host ("  SHA-256: {0}" -f $hash)
    Write-Host ("  {0}" -f $lite)
    Write-Host ("  размер: {0} КБ ({1:N0} байт)" -f $liteKb, $liteFile.Length)
    Write-Host ("  SHA-256: {0}" -f $liteHash)
    Write-Host ("  контрольные суммы: {0}" -f $sumFile)
}
finally {
    Pop-Location
}
