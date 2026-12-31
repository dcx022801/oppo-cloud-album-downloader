param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$Version = "0.0.9",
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
    # 发行包只放能单独运行的主程序和 aria2。不带 docs、说明、校验文件和其他运行时大文件。
    $publishedExe = Join-Path $publish "OppoCloudAlbumDownloader.exe"
    if (-not (Test-Path $publishedExe)) { throw "未生成单文件主程序。" }
    Copy-Item $publishedExe (Join-Path $stage "OppoCloudAlbumDownloader.exe") -Force
    New-Item -ItemType Directory -Force -Path (Join-Path $stage "aria2") | Out-Null
    foreach ($name in @("aria2c.exe", "COPYING", "LICENSE.OpenSSL")) {
        $srcFile = Join-Path $root "third_party\aria2\$name"
        if (Test-Path $srcFile) { Copy-Item $srcFile (Join-Path $stage "aria2\$name") -Force }
    }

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
