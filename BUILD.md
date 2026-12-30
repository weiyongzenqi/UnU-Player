# 构建说明

本文档说明如何从源码构建 UnU-Player 的 Android 与 Windows 原生版。

## 环境要求

- **JDK 21**（Android 构建）
- **Android 构建**：Android SDK（含 NDK / CMake，用于 libmpv）
- **Windows 原生版**：Windows 10 1809 及以上（x64）或 Windows 11（ARM64），.NET 10 SDK；打包安装程序需 [Inno Setup](https://jrsoftware.org/isinfo.php) 7
- 源码仓库不包含 `tools/` 目录；下载物、工具链、缓存与临时文件可放在仓库根 `tools/` 的对应子目录，但不要提交到版本库。

---

## Android

### 1. libmpv AAR（播放内核）

Android 端依赖本地 maven 仓库中的 `dev.jdtech.mpv:libmpv:1.0.0` AAR。

- **（首选：直接下载 CI release）** 前往 [weiyongzenqi/libmpv-android Releases](https://github.com/weiyongzenqi/libmpv-android/releases)，**release 资产直接就是 `.aar` 文件，下载即用**（ffmpeg 8.1.2 + mpv 0.41.0 + Vulkan/OpenSSL/AAudio 定制构建）。放入 `tools/libmpv/maven/dev/jdtech/mpv/libmpv/1.0.0/libmpv-1.0.0.aar`（版本号恒为 1.0.0），并同目录放置最小 POM（文件名 `libmpv-1.0.0.pom`，全文如下；POM 缺失时 Gradle 解析失败）。也可用命令：

  ```powershell
  gh release download --repo weiyongzenqi/libmpv-android --pattern "*.aar" --dir tools/downloads
  ```

  POM 内容（UTF-8，照抄）：

  ```xml
  <?xml version="1.0" encoding="UTF-8"?>
  <project xmlns="http://maven.apache.org/POM/4.0.0"
           xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
           xsi:schemaLocation="http://maven.apache.org/POM/4.0.0 http://maven.apache.org/xsd/maven-4.0.0.xsd">
      <modelVersion>4.0.0</modelVersion>
      <groupId>dev.jdtech.mpv</groupId>
      <artifactId>libmpv</artifactId>
      <version>1.0.0</version>
      <packaging>aar</packaging>
      <description>libmpv-android v1.0.0 (vulkan-enabled) 预编译 AAR, 仅 Android 框架 + kotlin stdlib 依赖(由消费方模块提供)。</description>
  </project>
  ```

- **（兜底：自行重编）**：运行仓库根目录的 `build-libmpv.sh`，它会自动克隆 [libmpv-android](https://github.com/jarnedemeulemeester/libmpv-android)、打补丁（Vulkan HDR、FFmpeg TLS 后端 mbedTLS→OpenSSL）并编译 arm64 AAR，产物替换到 `tools/libmpv/maven/`。耗时约 20–40 分钟，需要 Android NDK / CMake。

```bash
./build-libmpv.sh            # 无 ../libmpv-android 时自动克隆 v1.0.0
./build-libmpv.sh --existing # 仅用已有 ../libmpv-android
```

### 2. 构建 APK

```powershell
$env:ANDROID_HOME = (Resolve-Path 'tools\android-sdk').Path
.\gradlew.bat :androidApp:assembleRelease
```

产物：`androidApp/build/outputs/apk/release/androidApp-release.apk`（arm64-v8a）。

release 默认启用 R8（缩减 + 资源收缩 + 混淆），并要求在用户级 Gradle 属性中配置
`unu.storeFile`、`unu.storePassword`、`unu.keyAlias` 和 `unu.keyPassword`；`unu.storeFile` 必须指向
实际 keystore 文件，任一配置缺失或无效时任务会失败。

仅需验证本地 R8/打包链时，可显式使用 debug 证书：

```powershell
.\gradlew.bat :androidApp:assembleRelease -Punu.allowDebugReleaseSigning=true
```

该 opt-in 产物不是正式发布包，不得上传或分发；发布前仍须核对正式签名证书 SHA-256、ABI、R8 和覆盖安装。
不要把 `unu.allowDebugReleaseSigning=true` 写入用户级或仓库级 `gradle.properties`，应只在单次本地命令中传入。

### 3. 真机媒体服务器重定向测试

连接已授权 USB 安装的 arm64 Android 设备后执行：

```powershell
$env:ANDROID_HOME = (Resolve-Path 'tools\android-sdk').Path
.\gradlew.bat :composeApp:connectedAndroidDeviceTest "-Pandroid.testInstrumentationRunnerArguments.class=io.github.weiyongzenqi.unuplayer.core.player.MpvHttpRedirectDeviceTest"
```

测试在设备进程内创建两个不同端口的 localhost origin，只使用固定假 canary：FOLLOW 对照组必须访问
第二 origin 并转发自定义头，`HttpRedirectPolicy.DENY` 组的媒体服务器头只能到达首个 origin，第二
origin 必须在 3 秒观察窗内零命中。测试不读取或保存真实服务器 token，也不能替代真实 Jellyfin/Emby 播放验收。

---

## Windows 原生版（x64 / ARM64）

Windows 原生版源码位于 `windows/`，使用 C# / .NET 10、WinUI 3 与 libmpv。旧 `desktopApp/` 中的 Kotlin 桌面实现已停止发布，仅作历史参考。

### 1. 播放内核与 Vulkan Loader

Windows 原生版使用随包的 `libmpv-2.dll`，该 dll 取自公开构建仓库 [zhongfly/mpv-winbuild](https://github.com/zhongfly/mpv-winbuild)（GPL，基于上游 mpv）：

1. 前往 [zhongfly/mpv-winbuild Releases](https://github.com/zhongfly/mpv-winbuild/releases)，按目标架构下载 `mpv-dev-...7z` 开发包（x64 为 `mpv-dev-x86_64-<日期>-git-<hash>.7z`；不要下载完整播放器包）。
2. 解压取出 `libmpv-2.dll`，放入对应目录：
   - x64：`tools/mpv-winbuild/x64/libmpv-2.dll`
   - ARM64：`tools/mpv-winbuild/arm64/libmpv-2.dll`
3. 准备对应架构的 Khronos 官方 [Vulkan Loader](https://vulkan.lunarg.com/sdk/home) `vulkan-1.dll` 与 `VulkanRT-License.txt`，放入：
   - x64：`tools/vulkan/x64/`
   - ARM64：`tools/vulkan/arm64/`

构建和发布时，工程会从上述目录读取并复制播放内核、Vulkan Loader 与许可证，三份文件缺一不可。

### 2. 运行测试

```powershell
dotnet test windows/tests/UnUPlayer.App.Tests/UnUPlayer.App.Tests.csproj -c Release -p:Platform=x64
```

### 3. 发布与打包

发布目录必须使用全新空目录，紧凑布局仅支持自包含 CoreCLR 多文件发布。以下以 x64 为例：

```powershell
dotnet publish windows/src/UnUPlayer.App/UnUPlayer.App.csproj -c Release -p:Platform=x64 -r win-x64 -p:PublishAot=false -p:SelfContained=true -p:PublishTrimmed=true -p:TrimMode=full -p:PublishReadyToRun=true -p:CompactWindowsPackage=true -o tools/artifacts/windows/win-x64
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\windows\package-native.ps1 -Arch x64 -AppImage tools/artifacts/windows/win-x64
```

ARM64 使用相同工程，替换为 `-p:Platform=ARM64 -r win-arm64` 并输出到 `tools/artifacts/windows/win-arm64`，打包时传 `-Arch arm64`。

- 发布目录会整理为紧凑布局：根目录 `UnU-Player.exe` + `app/` 依赖 + `licenses/` 许可。
- 打包产物位于 `tools/artifacts/windows/installers/`：`UnU-Player-Setup-<version>-<arch>.exe` 与 `UnU-Player-portable-<version>-<arch>.zip`。
- Windows 原生版版本号统一读取 `windows/version.json`（格式 `x.y.z`）。

---

## 目录约定

以下本地目录不随源码提交：

- `tools/libmpv/maven/`：Android libmpv AAR 与最小 POM
- `tools/mpv-winbuild/{x64,arm64}/`：Windows 播放内核
- `tools/vulkan/{x64,arm64}/`：Windows Vulkan Loader 与许可证
- `tools/android-sdk/`、`tools/gradle-home/`、`tools/inno-setup/`：本地工具链与缓存
- `tools/downloads/`：下载物；`tools/artifacts/`：构建与打包产物；`tools/tmp/`：临时文件（用完即清）

**目录纪律**：工具、SDK、下载物、产物与缓存统一放在仓库根 `tools/` 对应子目录，不要散落在仓库根目录或提交到版本库。
