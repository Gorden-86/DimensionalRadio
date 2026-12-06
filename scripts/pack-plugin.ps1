#Requires -Version 7
<#
.SYNOPSIS
    把一个插件工程打包成能发布到插件仓库的 zip，顺带生成 plugins.json 条目片段。

.DESCRIPTION
    干四件事：
    1. Release 构建插件工程
    2. 收集插件本体和依赖 DLL（契约程序集由主程序自带，不进包）
    3. 压成 zip、算出 zip 和每个 DLL 的 MD5
    4. 打印可直接粘进 plugins.json 的条目片段

    产出落到插件仓库的 packages/ 目录，条目自己填好 downloadUrl 后推送。

.PARAMETER Project
    插件工程路径（csproj）。

.PARAMETER RepoDir
    插件仓库根目录（有 packages/ 的那个），默认取脚本旁边两级的 DimensionalRadio-Plugins。

.EXAMPLE
    ./pack-plugin.ps1 -Project ..\src\DimensionalRadio.Plugins.Lyrics\DimensionalRadio.Plugins.Lyrics.csproj
#>
param(
    [Parameter(Mandatory)][string]$Project,
    [string]$RepoDir = (Join-Path $PSScriptRoot "..\..\DimensionalRadio-Plugins")
)

$ErrorActionPreference = "Stop"

# 契约由主程序自带，包里带副本会出现一个类型两套定义，加载器也直接跳过它。
$contractName = "DimensionalRadio.Plugin.Abstractions"

$Project = (Resolve-Path $Project).Path
$RepoDir = (Resolve-Path $RepoDir).Path
$packagesDir = Join-Path $RepoDir "packages"
$projectId = [IO.Path]::GetFileNameWithoutExtension($Project)

Write-Host "== 构建 $projectId (Release) =="
dotnet build $Project -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "构建失败" }

$bin = Join-Path (Split-Path $Project) "bin\Release\net10.0-windows10.0.19041.0"
if (-not (Test-Path $bin)) { throw "找不到构建输出：$bin" }

# 插件本体 = 工程名的 DLL；依赖 = 目录里其余的 DLL（去契约、去 pdb/deps.json 这类非 DLL 文件）。
$body = Join-Path $bin "$projectId.dll"
if (-not (Test-Path $body)) { throw "插件本体不存在：$body" }

$dlls = Get-ChildItem $bin -Filter *.dll |
    Where-Object { $_.Name -ne "$projectId.dll" -and $_.Name -ne "$contractName.dll" } |
    Sort-Object Name

# 版本号读 csproj：运行时插件自己会报版本，清单上的 version 要跟它对齐。
$csproj = [xml](Get-Content $Project -Raw)
$version = $csproj.Project.PropertyGroup.Version | Select-Object -First 1
if (-not $version) { throw "csproj 里没有 <Version>，先补上" }

function Get-Md5([string]$path) {
    (Get-FileHash $path -Algorithm MD5).Hash.ToLowerInvariant()
}

New-Item $packagesDir -ItemType Directory -Force | Out-Null

# 包名沿用现有习惯：bilibili-plugin.zip 这种"短名-plugin.zip"，短名取工程名最后一段。
$shortId = ($projectId -split '\.')[-1].ToLowerInvariant()
$zipPath = Join-Path $packagesDir "$shortId-plugin.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

$allDlls = @($body) + @($dlls | Select-Object -ExpandProperty FullName)
Compress-Archive -Path $allDlls -DestinationPath $zipPath -Force

$zipMd5 = Get-Md5 $zipPath
$zipSize = (Get-Item $zipPath).Length

# 条目片段：deps 一个不落，MD5 全部现算 —— 装载端对得上才放行。
$deps = foreach ($dll in $dlls) {
    [ordered]@{ file = $dll.Name; md5 = Get-Md5 $dll.FullName }
}

$entry = [ordered]@{
    id          = $shortId
    name        = "<显示名称>"
    description = "<一句话说明>"
    author      = "<作者>"
    version     = $version
    kind        = "<wallpaper | lyrics | plugin | theme | runtime>"
    license     = "<MIT | Apache-2.0 | ...，必填>"
    homepage    = "<主页或发布页>"
    file        = "$projectId.dll"
    fileMd5     = Get-Md5 $body
    deps        = @($deps)
    downloadUrl = "https://raw.githubusercontent.com/Gorden-86/DimensionalRadio-Plugins/main/packages/$shortId-plugin.zip"
    md5         = $zipMd5
    size        = $zipSize
    notes       = "$version ：<这次改了什么>"
}

Write-Host ""
Write-Host "== 包已产出 ==" 
Write-Host "  $zipPath（$zipSize 字节，MD5 $zipMd5）"
Write-Host ""
Write-Host "== plugins.json 条目（补齐尖括号里的内容再粘） =="
$entry | ConvertTo-Json -Depth 5
