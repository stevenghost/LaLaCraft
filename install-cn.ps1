[CmdletBinding()]
param(
    [string] $Configuration = "Release",

    # 自定义开发插件目录；留空则自动找 E:\Game\... 或 %APPDATA%\XIVLauncherCN\devPlugins
    [string] $Destination = ""
)

$ErrorActionPreference = "Stop"

$projectDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$distDll = Join-Path $projectDir "dist\LaLaCraft.dll"

if (Test-Path -LiteralPath $distDll) {
    $dll = Get-Item -LiteralPath $distDll
}
else {
    $binDir = Join-Path $projectDir "bin\$Configuration"
    $dll = Get-ChildItem -LiteralPath $binDir -Filter "LaLaCraft.dll" -Recurse -File |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
}

if (-not $dll) {
    throw "找不到 LaLaCraft.dll。请先运行: .\build-cn.ps1"
}

$json = Join-Path $dll.Directory.FullName "LaLaCraft.json"

if (-not (Test-Path -LiteralPath $json)) {
    throw "找不到 LaLaCraft.json。确认 DalamudPackager 已正常生成清单。"
}

$json = Get-Item -LiteralPath $json

if ($Destination) {
    $dest = $Destination
}
else {
    $customDevPlugins = "E:\Game\FF14 Tools\Dalamud\XIVLauncher\devPlugins"
    $cnRoot = Join-Path $env:APPDATA "XIVLauncherCN"
    $cnDevPlugins = Join-Path $cnRoot "devPlugins"

    if (Test-Path -LiteralPath $customDevPlugins) {
        $cnDevPlugins = $customDevPlugins
    }
    elseif (-not (Test-Path -LiteralPath $cnDevPlugins) -and (Test-Path -LiteralPath (Join-Path $env:APPDATA "devPlugins"))) {
        $cnDevPlugins = Join-Path $env:APPDATA "devPlugins"
    }

    $dest = Join-Path $cnDevPlugins "LaLaCraft"
}

New-Item -ItemType Directory -Force -Path $dest | Out-Null

Copy-Item -LiteralPath $dll.FullName -Destination (Join-Path $dest "LaLaCraft.dll") -Force
Copy-Item -LiteralPath $json.FullName -Destination (Join-Path $dest "LaLaCraft.json") -Force

Write-Host "已安装到: $dest"
Write-Host "重启游戏，然后在 /xlplugins 的开发插件里启用。"
