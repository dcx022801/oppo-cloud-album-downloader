param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$Version = "1.0.0",
    [string]$LocalSource = ""
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    $aria = Join-Path $root "third_party\aria2\aria2c.exe"
    if (-not (Test-Path $aria)) { throw "缺少 third_party\aria2\aria2c.exe（请使用 aria2 官方 1.37.0 Windows 64 位发布包）" }
    $ver = (& $aria --version | Select-Object -First 1)
    if ($ver -notmatch "1\.37\.0") { throw "third_party\aria2\aria2c.exe 版本不是 1.37.0：$ver" }

    $publish = Join-Path $root "artifacts\publish"
    if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
    $proj = Join-Path $root "src\OppoCloudAlbumDownloader\OppoCloudAlbumDownloader.csproj"
    if ($LocalSource) {
        dotnet restore $proj -r $Runtime -p:SelfContained=true --source $LocalSource --nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet restore 失败" }
    }
    $publishArgs = @($proj, "-c", $Configuration, "-r", $Runtime, "--self-contained", "true",
        "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true",
        "-p:DebugType=None", "-p:DebugSymbols=false", "-o", $publish, "--nologo")
    if ($LocalSource) { $publishArgs += "--no-restore" }
    dotnet publish @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败" }

    $stage = Join-Path $root "artifacts\stage\OppoCloudAlbumDownloader"
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    Get-ChildItem $publish -File | Where-Object { $_.Extension -ne ".pdb" -and $_.Extension -ne ".xml" } | ForEach-Object { Copy-Item $_.FullName $stage -Force }
    # aria2：显式从 third_party 复制，避免单文件发布把外置 aria2c.exe 打入/遗漏
    New-Item -ItemType Directory -Force -Path (Join-Path $stage "aria2") | Out-Null
    foreach ($name in @("aria2c.exe", "COPYING", "LICENSE.OpenSSL")) {
        $srcFile = Join-Path $root "third_party\aria2\$name"
        if (Test-Path $srcFile) { Copy-Item $srcFile (Join-Path $stage "aria2\$name") -Force }
    }
    Copy-Item (Join-Path $root "LICENSE") $stage
    Copy-Item (Join-Path $root "THIRD-PARTY-NOTICES.md") $stage
    Copy-Item (Join-Path $root "README.md") $stage
    New-Item -ItemType Directory -Force -Path (Join-Path $stage "docs") | Out-Null
    Copy-Item (Join-Path $root "docs\research-actual.md") (Join-Path $stage "docs\research-actual.md") -Force
    New-Item -ItemType Directory -Force -Path (Join-Path $stage "licenses") | Out-Null
    Copy-Item (Join-Path $root "third_party\webview2\LICENSE.txt") (Join-Path $stage "licenses\WebView2-LICENSE.txt") -Force
    Copy-Item (Join-Path $root "third_party\webview2\NOTICE.txt") (Join-Path $stage "licenses\WebView2-NOTICE.txt") -Force

    $zipName = "OppoCloudAlbumDownloader-$Version-win-x64.zip"
    $zipPath = Join-Path $root "artifacts\$zipName"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Compress-Archive -Path $stage -DestinationPath $zipPath -CompressionLevel Optimal
    $hash = (Get-FileHash $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $zipName" | Set-Content -Encoding ascii (Join-Path $root "artifacts\SHA256SUMS.txt")

    # 另外输出发布目录中文件的哈希（可选核对）
    Write-Host "Release ZIP: $zipPath"
    Write-Host "SHA256: $hash"
} finally {
    Pop-Location
}
