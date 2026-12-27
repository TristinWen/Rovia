#requires -Version 5.1
[CmdletBinding(DefaultParameterSetName='Signed')]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory,ParameterSetName='Signed')][ValidatePattern('^[A-Fa-f0-9]{40}$')][string]$CertificateThumbprint,
    [Parameter(ParameterSetName='Signed')][uri]$TimestampServer,
    [Parameter(Mandatory,ParameterSetName='Unsigned')][switch]$AllowUnsigned
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') { throw 'Build the Windows release on Windows.' }
if (!$AllowUnsigned -and !$CertificateThumbprint) { throw 'Provide a signing certificate or explicitly opt in to an unsigned build.' }
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Test-RoviaSignature([string]$Path) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $CertificateThumbprint) {
        throw 'Authenticode verification failed.'
    }
    if ($TimestampServer -and !$signature.TimeStamperCertificate) { throw 'Timestamp verification failed.' }
}

function Test-RoviaCli([string]$Cli) {
    $version = & $Cli runtime-info | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $version.ProtocolVersion -lt 1 -or !$version.ProductVersion) {
        throw 'Invalid CLI runtime version.'
    }
    foreach ($command in 'capabilities','workloads','receipts') {
        $response = & $Cli $command --json | ConvertFrom-Json
        if ($LASTEXITCODE -ne 0 -or $response.schemaVersion -ne 1 -or $response.operation -ne $command -or
            $response.state -ne 'ok' -or $response.error) { throw "Offline CLI check failed for $command." }
        if ($command -eq 'capabilities' -and $response.result.desktopProtocol -ne $version.ProtocolVersion) {
            throw 'CLI does not report a consistent desktop protocol.'
        }
    }
    return $version
}

$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$output = [IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)).FullName
$props = [xml](Get-Content -LiteralPath (Join-Path $repository 'Directory.Build.props') -Raw)
$version = [version]$props.Project.PropertyGroup.VersionPrefix
$release = if ($version.Build -eq 0) { "R$($version.ToString(2))" } else { "R$version" }
$name = "Rovia-win-x64-$release.zip"
$destination = Join-Path $output $name
if ((Test-Path -LiteralPath $destination) -or (Test-Path -LiteralPath "$destination.sha256")) {
    throw 'Release already exists. Choose a new output folder.'
}
if (!$AllowUnsigned) {
    $cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint"
    if (!$cert.HasPrivateKey) { throw 'The signing key is not available.' }
    $signing = @{Certificate=$cert; HashAlgorithm='SHA256'}
    if ($TimestampServer) {
        if ($TimestampServer.Scheme -notin 'http','https') { throw 'Invalid timestamp server.' }
        $signing.TimestampServer = $TimestampServer.AbsoluteUri
    }
}

$stage = Join-Path $output ("rovia-build-" + [guid]::NewGuid().ToString('N'))
$previousData = $env:ROVIA_DATA_DIR
$previousCodex = $env:CODEX_HOME
$null = New-Item -Path $stage -ItemType Directory
try {
    $published = Join-Path $stage 'published'
    $package = Join-Path $stage 'package'
    $root = Join-Path $package 'Rovia'
    $archive = Join-Path $stage $name
    $expanded = Join-Path $stage 'expanded'
    $env:ROVIA_DATA_DIR = Join-Path $stage 'check-data'
    $env:CODEX_HOME = Join-Path $stage 'check-codex'
    $project = Join-Path $repository 'src\Rovia.Desktop\Rovia.Desktop.csproj'
    & dotnet publish $project -c Release -r win-x64 --self-contained true -o $published -m:1 -v:q
    if ($LASTEXITCODE -ne 0) { throw 'Desktop publish failed.' }
    $null = [IO.Directory]::CreateDirectory((Join-Path $root 'runtime'))
    $null = [IO.Directory]::CreateDirectory((Join-Path $root 'docs'))
    foreach ($file in Get-ChildItem -LiteralPath $published -Recurse -Force -File) {
        $path = $file.FullName.Substring($published.Length + 1)
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Publish contains a file link.' }
        if ($file.Extension -eq '.pdb') { continue }
        if ($path -notmatch '^(?:runtime\\)?(?:[^\\]+\.dll|(?:rovia|Rovia\.Desktop|createdump)\.exe|(?:rovia|Rovia\.Desktop)\.(?:deps|runtimeconfig)\.json)$') {
            throw 'Unexpected file in clean publish. Check the project output allowlist.'
        }
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $root $path)
    }
    # The primary installation verifies the whole ZIP before copying any login actions.
    $null = [IO.Directory]::CreateDirectory((Join-Path $root 'scripts'))
    foreach ($script in 'Start-RoviaHost.ps1','Start-RoviaTray.ps1','RoviaSignIn.ps1','Start-RoviaPrimary.ps1','Set-RoviaAutoConnect.ps1') {
        $source = Get-Item -LiteralPath (Join-Path $PSScriptRoot $script)
        if ($source.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected script link.' }
        Copy-Item -LiteralPath $source.FullName -Destination (Join-Path $root 'scripts')
    }
    $docs = & git -C $repository ls-files -- 'docs/*.md' 'README.md' 'ROADMAP.md' 'LICENSE'
    if ($LASTEXITCODE -ne 0 -or 'README.md' -notin $docs -or 'ROADMAP.md' -notin $docs) { throw 'Missing tracked documentation.' }
    foreach ($doc in $docs) {
        if ($doc -notmatch '^(?:README\.md|ROADMAP\.md|LICENSE|docs/[\w.-]+\.md)$') { throw 'Unexpected documentation path.' }
        $source = Get-Item -LiteralPath (Join-Path $repository $doc)
        if ($source.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Documentation contains a link.' }
        Copy-Item -LiteralPath $source.FullName -Destination (Join-Path $root $doc)
    }

    $notice = if ($AllowUnsigned) { '本包未进行代码签名。' } else { '已对 Rovia 应用程序进行代码签名。' }
    $guide = @"
Rovia $release · Windows x64
$notice 请从可信来源获取并验证文件。

完整解压 Rovia 文件夹，再运行 Rovia.Desktop.exe。
导入自己的节点或订阅。首次连接可能需要下载并校验 sing-box 或 Xray。
勾选最小化到托盘后，单击托盘图标可恢复窗口。退出界面可能保留独立连接。
分流规则支持导入 v2rayN JSON，请先检查直连例外、默认出口和兼容性。
网络体检只检查本地配置，无法证明所有流量都经过预期线路。

在解压的文件夹中打开 PowerShell，运行以下只读命令。
.\rovia.exe capabilities --json
.\rovia.exe doctor --explain --json
.\rovia.exe workloads --json

请勿把密码、密钥、订阅链接写进项目配置、诊断报告或公开检测目标。
详见 README.md 和 docs 目录。
"@
    [IO.File]::WriteAllText((Join-Path $root '快速开始.txt'), $guide, [Text.UTF8Encoding]::new($true))
    $apps = 'Rovia.Desktop.exe','rovia.exe','runtime\rovia.exe'
    foreach ($app in $apps) {
        $path = Join-Path $root $app
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing $app." }
        if (!$AllowUnsigned) {
            $null = Set-AuthenticodeSignature -LiteralPath $path @signing
            Test-RoviaSignature $path
        }
    }

    $manifest = @{}
    foreach ($file in Get-ChildItem -LiteralPath $root -Recurse -File) {
        $entryName = $file.FullName.Substring($package.Length + 1).Replace('\','/')
        $manifest.Add($entryName, (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash)
    }
    if ($manifest['Rovia/rovia.dll'] -ne $manifest['Rovia/runtime/rovia.dll'] -or !$manifest['Rovia/rovia.dll']) {
        throw 'The CLI assemblies do not match.'
    }
    [IO.Compression.ZipFile]::CreateFromDirectory($package, $archive)
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        if ($zip.Entries.Count -ne $manifest.Count) { throw 'Archive has an unexpected entry count.' }
        $null = [IO.Directory]::CreateDirectory((Join-Path $expanded 'Rovia\runtime'))
        $null = [IO.Directory]::CreateDirectory((Join-Path $expanded 'Rovia\docs'))
        $null = [IO.Directory]::CreateDirectory((Join-Path $expanded 'Rovia\scripts'))
        foreach ($entry in $zip.Entries) {
            $key = $entry.FullName.Replace('\','/')
            if (!$manifest.ContainsKey($key)) { throw 'Unexpected or duplicate ZIP entry.' }
            $path = Join-Path $expanded $key
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $path)
            if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $manifest[$key]) { throw 'ZIP integrity check failed.' }
            $manifest.Remove($key)
        }
    } finally { $zip.Dispose() }

    $checked = Join-Path $expanded 'Rovia'
    if (!$AllowUnsigned) { foreach ($app in $apps) { Test-RoviaSignature (Join-Path $checked $app) } }
    $primary = Test-RoviaCli (Join-Path $checked 'rovia.exe')
    $secondary = Test-RoviaCli (Join-Path $checked 'runtime\rovia.exe')
    if ($primary.ProductVersion -ne $secondary.ProductVersion -or $primary.ProtocolVersion -ne $secondary.ProtocolVersion) {
        throw 'Packaged CLI versions differ.'
    }
    $desktop = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $checked 'Rovia.Desktop.dll'))
    if ($desktop.Version.ToString(3) -ne $version.ToString() -or $primary.ProductVersion -ne $desktop.Version.ToString()) {
        throw 'The archive label and the desktop and CLI versions must agree.'
    }
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$archive.sha256", "$hash  $name" + [Environment]::NewLine, [Text.Encoding]::ASCII)
    [IO.File]::Move($archive, $destination)
    [IO.File]::Move("$archive.sha256", "$destination.sha256")
    [pscustomobject]@{Archive=$destination; SHA256=$hash; Signed=(!$AllowUnsigned); Product=$primary.ProductVersion; Protocol=$primary.ProtocolVersion}
} finally {
    $env:ROVIA_DATA_DIR = $previousData
    $env:CODEX_HOME = $previousCodex
    $folder = Get-Item -LiteralPath $stage
    if ($folder.FullName -eq $stage -and $folder.Parent.FullName -eq $output -and
        $folder.Name -match '^rovia-build-[0-9a-f]{32}$' -and !($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $folder.FullName -Recurse -Force
    }
}
