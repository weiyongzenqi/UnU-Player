[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$PublishDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($PublishDir)) {
    throw '缺少发布目录'
}
if (-not (Test-Path -LiteralPath $PublishDir -PathType Container)) {
    throw "未找到发布目录: $PublishDir"
}
$rootItem = Get-Item -LiteralPath $PublishDir -Force
if ($rootItem.Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw "拒绝整理重解析目录: $($rootItem.FullName)"
}
$root = $rootItem.FullName

# 由 csproj 的 CreateCompactAppHost 在发布末尾生成紧凑入口，随后整理为
# 根目录入口 + app/ 依赖 + licenses/ 许可的发布结构。
$compactHostDir = Join-Path $root 'compact-host'
$compactHostExe = Join-Path $compactHostDir 'UnU-Player.exe'
if (-not (Test-Path -LiteralPath $compactHostExe -PathType Leaf)) {
    throw "发布目录缺少紧凑入口 compact-host\UnU-Player.exe，请使用 CompactWindowsPackage=true 发布到全新空目录: $root"
}
$appDir = Join-Path $root 'app'
if (Test-Path -LiteralPath $appDir) {
    throw "发布目录已包含 app 目录，请使用全新空目录发布: $root"
}

[void][IO.Directory]::CreateDirectory($appDir)
try {
    foreach ($item in Get-ChildItem -LiteralPath $root -Force) {
        if ($item.Name -in @('compact-host', 'licenses', 'app')) { continue }
        # 普通 apphost 在紧凑布局下由根目录入口取代，不保留在 app/ 中。
        if ($item.Name -eq 'UnU-Player.exe') {
            [IO.File]::Delete($item.FullName)
            continue
        }
        $target = Join-Path $appDir $item.Name
        if ($item -is [IO.DirectoryInfo]) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "拒绝移动重解析目录: $($item.FullName)"
            }
            [IO.Directory]::Move($item.FullName, $target)
        }
        else {
            [IO.File]::Move($item.FullName, $target)
        }
    }
    [IO.File]::Move($compactHostExe, (Join-Path $root 'UnU-Player.exe'))
    [IO.Directory]::Delete($compactHostDir, $false)
}
catch {
    throw "整理紧凑发布目录失败: $($_.Exception.Message)"
}

foreach ($required in @(
        'UnU-Player.exe',
        'app\UnU-Player.dll',
        'app\libmpv-2.dll',
        'app\vulkan-1.dll',
        'licenses\VulkanRT-License.txt')) {
    if (-not (Test-Path -LiteralPath (Join-Path $root $required) -PathType Leaf)) {
        throw "整理后的发布目录缺少文件: $required ($root)"
    }
}
