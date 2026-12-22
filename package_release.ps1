#requires -Version 7.0
<#
.SYNOPSIS
  FD-035/FD-158: build and verify both FlyDisk release packages.
.DESCRIPTION
  Publishes the UI, decoupled EngineHost, and standalone Rescue tool, copies license/notice files,
  writes a SHA-256 manifest, zips each flavor, and verifies the zip contents. Any missing required
  file, UI dependency in EngineHost.deps.json, or missing license entry fails the packaging.
#>
[CmdletBinding()]
param(
    [string]$OutputDirectory = "",
    [ValidateSet("full", "lite")][string[]]$Flavor = @("full", "lite"),
    [string]$Dotnet = ""
)
$ErrorActionPreference = "Stop"
$repo = $PSScriptRoot
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path (Split-Path $repo -Parent) "_build\Gate6\release"
}
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null

if (-not $Dotnet) {
    $workspaceDotnet = Join-Path (Split-Path $repo -Parent) ".dotnet\dotnet.exe"
    if (Test-Path -LiteralPath $workspaceDotnet) { $Dotnet = $workspaceDotnet }
    else { $found = Get-Command dotnet -ErrorAction SilentlyContinue; if ($found) { $Dotnet = $found.Source } }
}
if (-not $Dotnet -or -not (Test-Path -LiteralPath $Dotnet)) { throw "dotnet.exe not found; pass -Dotnet." }

$projects = [ordered]@{
    main = Join-Path $repo "FlyDisk\FlyDisk.csproj"
    host = Join-Path $repo "FlyDisk.EngineHost\FlyDisk.EngineHost.csproj"
    rescue = Join-Path $repo "FlyDisk.Rescue\FlyDisk.Rescue.csproj"
}
$licenseFiles = @("LICENSE", "THIRD-PARTY-NOTICES.md", "README.md")
$licenseDir = Join-Path $repo "FlyDisk\Licenses"
$required = @(
    "FlyDisk.exe", "FlyDisk.EngineHost.exe", "FlyDisk.EngineCore.dll", "FlyDisk.Rescue.exe",
    "LICENSE", "THIRD-PARTY-NOTICES.md", "release-manifest.txt",
    "Licenses\GPL-3.0.txt", "Licenses\LGPL-3.0-or-later.txt", "Licenses\Handle2-LICENSE-MIT.txt",
    "Licenses\AntdUI-LICENSE-Apache-2.0.txt", "Licenses\dotnet-runtime-LICENSE-MIT.txt"
)

function Invoke-Publish([string]$Project, [string]$Stage, [bool]$SelfContained) {
    $self = if ($SelfContained) { "true" } else { "false" }
    & $Dotnet publish $Project -c Release -r win-x64 --self-contained $self `
        -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false -o $Stage --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE): $Project" }
}

function Get-EngineHostDeps([string]$Stage) {
    $depsPath = Join-Path $Stage "FlyDisk.EngineHost.deps.json"
    if (-not (Test-Path -LiteralPath $depsPath)) { throw "missing EngineHost deps.json: $depsPath" }
    $deps = Get-Content -LiteralPath $depsPath -Raw | ConvertFrom-Json
    $names = @($deps.libraries.PSObject.Properties.Name)
    if (-not ($names | Where-Object { $_ -like "FlyDisk.EngineCore/*" })) { throw "EngineHost.deps.json 缺少 FlyDisk.EngineCore（未解耦）" }
    if ($names | Where-Object { $_ -match "^FlyDisk/\d" }) { throw "EngineHost.deps.json 仍引用 WinForms 主程序 FlyDisk" }
    if ($names | Where-Object { $_ -like "AntdUI/*" }) { throw "EngineHost.deps.json 仍引用 AntdUI" }
    $runtimeconfig = Get-Content -LiteralPath (Join-Path $Stage "FlyDisk.EngineHost.runtimeconfig.json") -Raw | ConvertFrom-Json
    $fx = @($runtimeconfig.runtimeOptions.framework.name) + @($runtimeconfig.runtimeOptions.frameworks.name)
    if ($fx | Where-Object { $_ -like "Microsoft.WindowsDesktop.App*" }) { throw "EngineHost 仍依赖 WindowsDesktop 框架" }
    Write-Host "  EngineHost dependencies OK: $($names.Count) libraries, no FlyDisk UI / AntdUI / WindowsDesktop"
}

foreach ($f in $Flavor) {
    Write-Host "== packaging $f =="
    $isFull = ($f -eq "full")
    $stage = Join-Path $OutputDirectory ("stage-" + $f)
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    foreach ($kv in $projects.GetEnumerator()) {
        Write-Host "  publish $($kv.Key) selfContained=$isFull"
        Invoke-Publish $kv.Value $stage $isFull
    }
    foreach ($name in $licenseFiles) {
        Copy-Item -LiteralPath (Join-Path $repo $name) -Destination (Join-Path $stage $name) -Force
    }
    Copy-Item -LiteralPath $licenseDir -Destination (Join-Path $stage "Licenses") -Recurse -Force
    Get-EngineHostDeps $stage
    foreach ($rel in $required) {
        if ($rel -eq "release-manifest.txt") { continue }  # created just below
        $full = Join-Path $stage $rel
        if (-not (Test-Path -LiteralPath $full -PathType Leaf) -or (Get-Item -LiteralPath $full).Length -le 0) {
            throw "release artifact missing or empty: $rel"
        }
    }
    $manifest = Get-ChildItem -LiteralPath $stage -Recurse -File |
        Where-Object { $_.Name -ne "release-manifest.txt" } | Sort-Object FullName | ForEach-Object {
            $rel = [IO.Path]::GetRelativePath($stage, $_.FullName)
            $h = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            "{0}  {1,12}  {2}" -f $h, $_.Length, $rel
        }
    $manifestPath = Join-Path $stage "release-manifest.txt"
    [IO.File]::WriteAllLines($manifestPath, [string[]]$manifest, [Text.UTF8Encoding]::new($false))
    $zip = Join-Path $OutputDirectory ("FlyDisk-0.9.0-beta-win-x64{0}.zip" -f $(if ($isFull) { "" } else { "-lite" }))
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip -CompressionLevel Optimal
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        $entries = @($archive.Entries | ForEach-Object { $_.FullName -replace "/", "\" })
        foreach ($rel in $required) { if ($entries -notcontains $rel) { throw "zip entry missing: $rel" } }
        if ($entries | Where-Object { $_ -match "(^|\\)(FlyDisk\.pdb|.*\.tmp|.*\.log)$" }) { throw "zip contains debug/temp/log artifacts" }
    } finally { $archive.Dispose() }
    $sha = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    $size = (Get-Item -LiteralPath $zip).Length
    Write-Host ("  verified {0}: {1:N0} bytes, SHA-256 {2}" -f (Split-Path $zip -Leaf), $size, $sha)
    [IO.File]::WriteAllText($zip + ".sha256", "$sha  $(Split-Path $zip -Leaf)`n", [Text.UTF8Encoding]::new($false))
}

Write-Host "PACKAGE_OK"
