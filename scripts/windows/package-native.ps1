[CmdletBinding()]
param(
    [ValidateSet('x64', 'arm64')]
    [string]$Arch = 'x64',
    [string]$AppImage = '',
    [string]$OutputDir = '',
    [switch]$SkipInstaller,
    [switch]$SkipPortable
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$toolsDir = Join-Path $repoRoot 'tools'
$artifactsDir = Join-Path $toolsDir 'artifacts\windows'
$isccPath = Join-Path $toolsDir 'inno-setup\ISCC.exe'
$issPath = Join-Path $repoRoot 'installer\windows\UnU-Player.Native.iss'
$iconPath = Join-Path $repoRoot 'desktopApp\icons\icon.ico'
$versionPath = Join-Path $repoRoot 'windows\version.json'

if (-not (Test-Path -LiteralPath $versionPath -PathType Leaf)) {
    throw "未找到 Windows 版本文档: $versionPath"
}
$versionData = Get-Content -LiteralPath $versionPath -Raw -Encoding UTF8 | ConvertFrom-Json
$versionProperty = $versionData.PSObject.Properties['version']
if ($null -eq $versionProperty -or [string]::IsNullOrWhiteSpace([string]$versionProperty.Value)) {
    throw "windows\version.json 缺少 version 字段"
}
$version = [string]$versionProperty.Value
if ($version -notmatch '^\d+\.\d+\.\d+([-.][0-9A-Za-z.-]+)?$') {
    throw 'Windows 版本号格式无效'
}

if ([string]::IsNullOrWhiteSpace($AppImage)) {
    if ($Arch -eq 'arm64') {
        $nativeCandidate = Join-Path $artifactsDir 'win-arm64'
        $coreCandidate = Join-Path $artifactsDir 'win-arm64-coreclr'
        if (Test-Path -LiteralPath (Join-Path $nativeCandidate 'UnU-Player.exe') -PathType Leaf) {
            $AppImage = $nativeCandidate
        }
        elseif (Test-Path -LiteralPath (Join-Path $coreCandidate 'UnU-Player.exe') -PathType Leaf) {
            $AppImage = $coreCandidate
        }
        else {
            throw "未找到 ARM64 发布目录(win-arm64 或 win-arm64-coreclr)"
        }
    }
    else {
        $AppImage = Join-Path $artifactsDir 'win-x64'
    }
}
if (-not (Test-Path -LiteralPath $AppImage -PathType Container)) {
    throw "未找到原生发布目录: $AppImage"
}
$AppImage = (Get-Item -LiteralPath $AppImage -Force).FullName
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $artifactsDir 'installers'
}
$output = New-Item -ItemType Directory -Force -Path $OutputDir
$OutputDir = $output.FullName
if (($output.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    ($OutputDir + '\').StartsWith($AppImage.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw '输出目录不能是重解析点，也不能位于待打包目录内'
}

# 先逐层检查，再进入子目录。禁止递归跟随目录联接或符号链接。
function Get-PackageFiles([IO.DirectoryInfo]$Directory) {
    if ($Directory.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "拒绝打包重解析目录: $Directory"
    }
    foreach ($item in $Directory.EnumerateFileSystemInfos()) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "拒绝打包重解析项: $item"
        }
        if ($item.Name -match '^(data|logs|cache|fonts|screenshots|temp|测试媒体|smoke-result\.json|(?:settings|playback-history|manual-match-cache)\.json.*|library\.db.*)$') {
            throw "发布目录混入用户数据，请使用干净的发布目录: $item"
        }
        if ($item -is [IO.DirectoryInfo]) {
            Get-PackageFiles $item
        }
        elseif ($item.Name -notmatch '\.(pdb|dbg|ilk|map)$|^portable\.flag$') {
            $item
        }
    }
}

function Build-Installer([string]$Image) {
    if (-not (Test-Path -LiteralPath $isccPath -PathType Leaf)) {
        throw "未找到 Inno Setup 编译器: $isccPath"
    }
    if (-not (Test-Path -LiteralPath $issPath -PathType Leaf)) {
        throw "未找到安装脚本: $issPath"
    }
    if (-not (Test-Path -LiteralPath $iconPath -PathType Leaf)) {
        throw "未找到安装器图标: $iconPath"
    }
    $archAllowed = if ($Arch -eq 'arm64') { 'arm64' } else { 'x64os' }
    $archInstallMode = $archAllowed
    $minVersion = if ($Arch -eq 'arm64') { '10.0.22000' } else { '10.0.17763' }
    & $isccPath `
        "/DAppVersion=$version" `
        "/DAppArch=$Arch" `
        "/DAppImage=$Image" `
        "/DOutputDir=$OutputDir" `
        "/DIconFile=$iconPath" `
        "/DArchAllowed=$archAllowed" `
        "/DArchInstallMode=$archInstallMode" `
        "/DMinVersion=$minVersion" `
        $issPath
    if ($LASTEXITCODE -ne 0) {
        throw "Inno Setup 编译失败，退出码: $LASTEXITCODE"
    }
    $setupPath = Join-Path $OutputDir "UnU-Player-Setup-$version-$Arch.exe"
    if (-not (Test-Path -LiteralPath $setupPath -PathType Leaf)) {
        throw "安装器未生成: $setupPath"
    }
    Write-Host "已生成安装器: $setupPath"
}

function Write-PortablePackage([string]$Image) {
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $level = if ([Enum]::IsDefined([IO.Compression.CompressionLevel], 'SmallestSize')) {
        [IO.Compression.CompressionLevel]::SmallestSize
    } else { [IO.Compression.CompressionLevel]::Optimal }
    New-Item -ItemType File -Path (Join-Path $Image 'portable.flag') | Out-Null
    $zipPath = Join-Path $OutputDir "UnU-Player-portable-$version-$Arch.zip"
    $zipTempPath = Join-Path $OutputDir ("." + [IO.Path]::GetFileName($zipPath) + "." + [Guid]::NewGuid().ToString('N') + ".tmp.zip")
    # 临时文件与目标同卷。压缩或替换失败时保留原便携包。
    $zip = [IO.Compression.ZipFile]::Open($zipTempPath, [IO.Compression.ZipArchiveMode]::Create)
    try {
        try {
            foreach ($file in Get-ChildItem -LiteralPath $Image -Recurse -File -Force) {
                $entry = 'UnU-Player/' + $file.FullName.Substring($Image.Length + 1).Replace('\', '/')
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $entry, $level)
            }
        }
        finally {
            $zip.Dispose()
        }
        if ([IO.File]::Exists($zipPath)) {
            [IO.File]::Replace($zipTempPath, $zipPath, [System.Management.Automation.Language.NullString]::Value)
        }
        else {
            [IO.File]::Move($zipTempPath, $zipPath)
        }
        Write-Host "已生成便携包: $zipPath"
    }
    finally {
        [IO.File]::Delete($zipTempPath)
    }
}

$files = @(Get-PackageFiles $AppImage)
if (-not (Test-Path -LiteralPath (Join-Path $AppImage 'app\UnU-Player.dll') -PathType Leaf)) {
    throw "发布目录必须为紧凑布局（根目录入口 + app/），请使用最新发布脚本重新发布到空目录: $AppImage"
}
$required = @(
    'UnU-Player.exe', 'licenses\VulkanRT-License.txt',
    'app\UnU-Player.dll', 'app\UnU-Player.deps.json', 'app\UnU-Player.runtimeconfig.json', 'app\UnU-Player.pri',
    'app\libmpv-2.dll', 'app\vulkan-1.dll',
    'app\coreclr.dll', 'app\clrjit.dll', 'app\hostfxr.dll', 'app\hostpolicy.dll', 'app\System.Private.CoreLib.dll',
    'app\Microsoft.UI.Xaml.dll', 'app\Microsoft.UI.Xaml.Controls.pri', 'app\Microsoft.UI.pri', 'app\Microsoft.WinUI.dll',
    'app\Microsoft.WindowsAppRuntime.dll', 'app\Microsoft.WindowsAppRuntime.pri',
    'app\Microsoft.Data.Sqlite.dll', 'app\e_sqlite3.dll', 'app\SQLitePCLRaw.provider.e_sqlite3.dll'
)
foreach ($culture in 'zh-CN', 'en-US', 'zh-TW') {
    $required += "app\$culture\Microsoft.UI.Xaml.dll.mui", "app\$culture\Microsoft.UI.Xaml.Phone.dll.mui"
}
foreach ($file in $files) {
    if ($file.Name -match '^(DirectML|onnxruntime[^.]*|NPUDetect|Microsoft\.ML|Microsoft\.Windows\.(Internal\.)?AI|Microsoft\.Asg\.SemanticIndex\.AiFabric)\.') {
        throw "精简发布目录残留 AI 或 ML 组件，请重新发布到空目录: $file"
    }
}
foreach ($name in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $AppImage $name) -PathType Leaf)) {
        throw "发布目录缺少必需文件: $name ($AppImage)"
    }
}

# 发布目录由 csproj 整理为紧凑布局，安装器与便携包直接共用。
$stageRoot = [IO.Directory]::CreateDirectory((Join-Path $toolsDir 'tmp'))
if ($stageRoot.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '暂存目录不能是重解析点' }
$stageName = "package-$Arch-" + [Guid]::NewGuid().ToString('N')
$stageDir = (New-Item -ItemType Directory -Path (Join-Path $stageRoot.FullName $stageName)).FullName
function New-PackageImage([string]$Image) {
    foreach ($file in $files) {
        $relative = $file.FullName.Substring($AppImage.Length).TrimStart('\')
        $destination = Join-Path $Image $relative
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
        [IO.File]::Copy($file.FullName, $destination)
    }
    Copy-Item -LiteralPath (Join-Path $repoRoot 'LICENSE') -Destination (Join-Path $Image 'LICENSE.txt') -Force
    Copy-Item -LiteralPath (Join-Path $repoRoot 'THIRD-PARTY-LICENSES.txt') -Destination $Image -Force
    $licenseDir = Join-Path $Image 'licenses'
    [void][IO.Directory]::CreateDirectory($licenseDir)
    foreach ($name in 'WindowsAppSDK-License.txt', 'WindowsAppSDK-ML-License.txt', 'WindowsAppSDK-Notice.txt') {
        Copy-Item -LiteralPath (Join-Path $repoRoot "windows\licenses\$name") -Destination $licenseDir -Force
    }
}
try {
    if (-not $SkipInstaller) {
        $setupImage = Join-Path $stageDir 'setup'
        New-PackageImage $setupImage
        Build-Installer $setupImage
    }
    if (-not $SkipPortable) {
        $portableImage = Join-Path $stageDir 'portable'
        New-PackageImage $portableImage
        Write-PortablePackage $portableImage
    }
}
finally {
    $stage = Get-Item -LiteralPath $stageDir -Force
    if ($stage.Parent.FullName -ne $stageRoot.FullName -or $stage.Name -ne $stageName -or
        ($stage.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "暂存目录校验失败，拒绝清理: $stageDir"
    }
    Remove-Item -LiteralPath $stage.FullName -Recurse -Force
}
