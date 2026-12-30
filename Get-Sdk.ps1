$ErrorActionPreference = 'Stop'
$version = '9.0.305'
$work = Join-Path $PSScriptRoot ('.sdk-download-' + [guid]::NewGuid())
$archive = Join-Path $work 'sdk.zip'
$sdk = Join-Path $work 'sdk'

# Windows PowerShell 5.1 需要显式启用 TLS 1.2 才能访问微软下载站。
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$metadata = Invoke-RestMethod 'https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/9.0/releases.json'
$file = $metadata.releases.sdks | Where-Object version -eq $version |
    ForEach-Object { $_.files } | Where-Object name -eq 'dotnet-sdk-win-x64.zip'
if (!$file.hash -or !$file.url) { throw "SDK $version (win-x64) not found." }

New-Item -ItemType Directory -Path $work | Out-Null
try {
    Write-Host "Downloading .NET SDK $version (win-x64)..."
    $ProgressPreference = 'SilentlyContinue'
    Invoke-WebRequest -UseBasicParsing -Uri $file.url -OutFile $archive
    if ((Get-FileHash $archive -Algorithm SHA512).Hash -ne $file.hash) {
        throw 'SDK checksum mismatch.'
    }
    # 解压完成后再移动到正式目录，避免中断后误用残缺的 SDK。
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $sdk)
    [IO.Directory]::Move($sdk, (Join-Path $PSScriptRoot '.dotnet'))
} finally {
    [IO.File]::Delete($archive)
    if (!(Test-Path $sdk)) { [IO.Directory]::Delete($work) }
}
