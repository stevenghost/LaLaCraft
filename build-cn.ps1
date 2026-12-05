param(
    [string] $Configuration = "Release"
)

$ErrorActionPreference = "Stop"

$projectDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$distDir = Join-Path $projectDir "dist"
$outputDll = Join-Path $distDir "LaLaCraft.dll"

# 国服 Dalamud 路径
$candidates = @(
    (Join-Path $env:APPDATA "XIVLauncherCN\addon\Hooks\dev"),
    (Join-Path $env:APPDATA "XIVLauncherCN\Hooks\dev")
)

$devPath = $candidates |
    Where-Object { Test-Path -LiteralPath (Join-Path $_ "Dalamud.dll") } |
    Select-Object -First 1

if (-not $devPath) {
    throw "没有找到国服卫月的 Dalamud.dll。已查找: $($candidates -join ', ')。如果路径不同，请手动设置 `$env:DALAMUD_HOME。"
}

# 这个项目不需要 NuGet 还原：直接调用 Roslyn csc 编译。
# 这样在国服网络无法访问 nuget.org 时也能构建。
$sdkDir = Get-ChildItem "C:\Program Files\dotnet\sdk" -Directory |
    Where-Object { $_.Name -like "10.*" } |
    Sort-Object { [version]$_.Name } -Descending |
    Select-Object -First 1

if (-not $sdkDir) {
    throw "没有找到 .NET 10 SDK。"
}

$csc = Join-Path $sdkDir.FullName "Roslyn\bincore\csc.dll"
if (-not (Test-Path -LiteralPath $csc)) {
    throw "没有找到 csc.dll: $csc"
}

$refPackDir = Get-ChildItem "C:\Program Files\dotnet\packs\Microsoft.NETCore.App.Ref" -Directory |
    Where-Object { $_.Name -like "10.*" } |
    Sort-Object { [version]$_.Name } -Descending |
    Select-Object -First 1

if (-not $refPackDir) {
    throw "没有找到 Microsoft.NETCore.App.Ref 10.x。"
}

$refPack = Join-Path $refPackDir.FullName "ref\net10.0"
if (-not (Test-Path -LiteralPath $refPack)) {
    throw "没有找到 .NET 10 引用程序集目录: $refPack"
}

# 读取 csproj 里的版本号
[xml]$projectXml = Get-Content (Join-Path $projectDir "LaLaCraft.csproj") -Raw
$version = [string]($projectXml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if (-not $version) { $version = "0.1.0.0" }

$tmp = Join-Path $env:TEMP ("lalacraft-build-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $tmp | Out-Null
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

try {
    $refs = @()

    $refs += Get-ChildItem -LiteralPath $refPack -Filter "*.dll" -File |
        ForEach-Object { '-r:"' + $_.FullName + '"' }

    # Windows 通知使用 NotifyIcon，需要 WindowsDesktop 的引用程序集。
    $desktopRefPackDir = Get-ChildItem "C:\Program Files\dotnet\packs\Microsoft.WindowsDesktop.App.Ref" -Directory |
        Where-Object { $_.Name -like "10.*" } |
        Sort-Object { [version]$_.Name } -Descending |
        Select-Object -First 1

    if ($desktopRefPackDir) {
        $desktopRef = Join-Path $desktopRefPackDir.FullName "ref\net10.0"
        foreach ($name in @("System.Windows.Forms.dll", "System.Drawing.Common.dll")) {
            $path = Join-Path $desktopRef $name
            if (Test-Path -LiteralPath $path) {
                $refs += '-r:"' + $path + '"'
            }
        }
    }

    # 排除原生 DLL，只引用托管程序集
    $native = @(
        "cimgui.dll",
        "cimguizmo.dll",
        "cimplot.dll",
        "Dalamud.Boot.dll",
        "e_sqlite3.dll",
        "nethost.dll"
    )

    $refs += Get-ChildItem -LiteralPath $devPath -Filter "*.dll" -File |
        Where-Object { $native -notcontains $_.Name } |
        ForEach-Object { '-r:"' + $_.FullName + '"' }

    $expansionDll = Join-Path $env:APPDATA "XIVLauncherCN\installedPlugins\DailyRoutines\2.3.0.1\FFXIVClientStructs.Expansion.dll"
    if (-not (Test-Path -LiteralPath $expansionDll)) {
        throw "缺少 FFXIVClientStructs.Expansion.dll: $expansionDll"
    }
    $refs += '-r:"' + $expansionDll + '"'

    $rsp = Join-Path $tmp "refs.rsp"
    $refs | Set-Content -LiteralPath $rsp -Encoding UTF8

    $assemblyInfo = Join-Path $tmp "AssemblyInfo.cs"
    @"
using System.Reflection;
[assembly: AssemblyTitle("LaLaCraft")]
[assembly: AssemblyDescription("LaLaCraft")]
[assembly: AssemblyCompany("stera")]
[assembly: AssemblyProduct("LaLaCraft")]
[assembly: AssemblyVersion("$version")]
[assembly: AssemblyFileVersion("$version")]
[assembly: AssemblyInformationalVersion("$version")]
"@ | Set-Content -LiteralPath $assemblyInfo -Encoding UTF8

    $sources = Get-ChildItem -LiteralPath $projectDir -Filter "*.cs" -File -Recurse |
        Where-Object { $_.FullName -notmatch '\\dist\\|\\bin\\|\\obj\\' } |
        Select-Object -ExpandProperty FullName

    # 崩溃门禁：这些调用已在文档中确认会导致 CLR/原生崩溃或窗口锁死。
    $forbidden = @(
        'DispatchItemEvent',
        'GetItemLabel',
        'mouse_event',
        'SendInput',
        'SetCursorPos(',
        'ClientToScreen('
    )
    $forbiddenHits = $sources |
        Select-String -Pattern $forbidden -SimpleMatch
    if ($forbiddenHits) {
        $forbiddenHits | ForEach-Object { Write-Host "禁用调用: $($_.Path):$($_.LineNumber): $($_.Line.Trim())" }
        throw "构建失败：检测到文档禁止的崩溃/锁窗口调用"
    }

    Push-Location $projectDir
    try {
        & dotnet exec $csc `
            -nologo -noconfig -unsafe+ -optimize+ `
            -target:library -nullable:enable -langversion:14.0 `
            -out:$outputDll "@$rsp" $assemblyInfo $sources

        if ($LASTEXITCODE -ne 0) {
            throw "csc 编译失败，退出码: $LASTEXITCODE"
        }
    }
    finally {
        Pop-Location
    }

    Copy-Item -LiteralPath (Join-Path $projectDir "LaLaCraft.json") `
        -Destination (Join-Path $distDir "LaLaCraft.json") -Force

    $assetsDir = Join-Path $projectDir "Assets"
    Copy-Item -LiteralPath (Join-Path $assetsDir "craft_items.json") `
        -Destination (Join-Path $distDir "craft_items.json") -Force

    Copy-Item -LiteralPath (Join-Path $assetsDir "shop_items.json") `
        -Destination (Join-Path $distDir "shop_items.json") -Force

    Copy-Item -LiteralPath $expansionDll `
        -Destination (Join-Path $distDir "FFXIVClientStructs.Expansion.dll") -Force

    # 卫月本地插件图标固定从 DLL 同目录的 images\icon.png 读取。
    # 优先使用压缩后的 256 版本；fc_logo.png 可能被图片预览进程占用。
    $iconSource = Join-Path $assetsDir "fc_logo_256.png"
    if (-not (Test-Path -LiteralPath $iconSource)) {
        $iconSource = Join-Path $assetsDir "fc_logo.png"
    }

    $distImages = Join-Path $distDir "images"
    New-Item -ItemType Directory -Force -Path $distImages | Out-Null
    Copy-Item -LiteralPath $iconSource `
        -Destination (Join-Path $distImages "icon.png") -Force

    Write-Host "构建完成: $outputDll"
}
finally {
    Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
