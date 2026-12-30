# UnU-Player

<div align="center">
  <img src="img/poster.jpg" alt="海报墙预览" width="800">
</div>

一款以个人需求为基准的面向二次元内容的视频播放器，支持 Android 与 Windows。Android 端使用 Kotlin + Compose Multiplatform 开发；Windows 原生版使用 C# / .NET 10 + WinUI 3，播放内核基于 [libmpv](https://github.com/mpv-player/mpv)。主要针对 WebDAV、本地及媒体服务器中刮削后的二次元番剧内容进行解析、海报墙展示与播放；Android 端支持 HDR 播放以及无拷回硬件解码。

## 功能

- **播放源**：本地文件、WebDAV 服务器、Jellyfin / Emby 媒体服务器（Android SAF / Windows 文件系统）
- **播放**：基于 mpv，软解 / 硬件解码、倍速、音轨 / 字幕轨选择；Android 支持 HDR 处理与无拷回硬件解码，Windows 原生版使用 D3D11 渲染
- **弹幕**：弹弹 play 自动 / 手动匹配，Atlas 批渲染与手动匹配覆盖
- **字幕**：内封轨、同目录外挂字幕自动 / 手动加载、字体与样式设置
- **海报墙**：本地 / WebDAV 扫描、在线刮削（Bangumi / TMDB）、搜索、分季海报、集照、收藏与屏蔽
- **时间表**：每周放送表、历史季度浏览、观看计划标记与 Ani-RSS 订阅
- **播放记录**：续播、历史记录、跨设备同步与媒体库导入导出

## 下载

预编译版本见 [Releases](https://github.com/weiyongzenqi/UnU-Player/releases)：

- Android：`UnU-Player-<version>-android-arm64.apk`（arm64-v8a）
- Windows x64：`UnU-Player-Setup-<version>-x64.exe`（安装版）、`UnU-Player-portable-<version>-x64.zip`（便携版）
- Windows ARM64：`UnU-Player-Setup-<version>-arm64.exe`（安装版）、`UnU-Player-portable-<version>-arm64.zip`（便携版）

## 构建

从源码构建请阅读 [BUILD.md](BUILD.md)（含 Android 与 Windows 原生版的依赖准备、测试与打包步骤）。

## 开发主线
Android 端与 Windows 原生版均在持续维护，Windows 原生版是当前重点完善的开发方向。

## 使用建议
使用[Ani-RSS项目](https://github.com/wushuo894/ani-rss) 进行内容的下载并刮削，需确保有twshow.nfo文件，以此解析后可展示海报墙，须确保目录结构为刮削格式。

## 许可证

本项目**源代码**以 [GNU General Public License v3](LICENSE)（GPLv3）许可发布。

```
Copyright (C) 2026  weiyongzenqi
```

- UnU-Player 的原创源代码遵循 GPLv3（或更高版本）。
- 二进制发行版包含基于 GPL 的组件（mpv、FFmpeg），组合作品整体同样受 GPLv3 约束；为方便用户使用而提供，并随程序附带本许可证副本与对应源码获取方式。
- 项目直接引用的第三方库（Kotlin、Compose、.NET、WinUI 3 等）保有各自的开源许可证，清单见应用「设置 → 关于 → 依赖与致谢」。

## 文档

- [构建说明（BUILD.md）](BUILD.md)

## 感谢

本项目依赖以下开源项目与服务(许可证详见应用「设置 -> 关于 -> 依赖与致谢」):

- [mpv](https://github.com/mpv-player/mpv)
- [FFmpeg](https://ffmpeg.org/)
- [OpenSSL](https://www.openssl.org/)
- [弹弹play](https://www.dandanplay.com/)
- [libmpv-android](https://github.com/jarnedemeulemeester/libmpv-android)
- [mpv-android](https://github.com/mpv-android/mpv-android)
- [mpv-winbuild (zhongfly)](https://github.com/zhongfly/mpv-winbuild)
- [JNA](https://github.com/java-native-access/jna)
- [Kotlin](https://kotlinlang.org/)
- [kotlinx.coroutines](https://github.com/Kotlin/kotlinx.coroutines)
- [kotlinx.serialization](https://github.com/Kotlin/kotlinx.serialization)
- [Compose Multiplatform](https://github.com/JetBrains/compose-multiplatform)
- [Material 3](https://m3.material.io/)
- [Material Icons](https://github.com/google/material-design-icons)
- [Navigation Compose](https://github.com/JetBrains/compose-multiplatform-core)
- [Lifecycle](https://github.com/JetBrains/compose-multiplatform-core)
- [AndroidX Jetpack](https://developer.android.com/jetpack/androidx)
- [Ktor](https://github.com/ktorio/ktor)
- [OkHttp](https://github.com/square/okhttp)
- [SQLDelight](https://github.com/cashapp/sqldelight)
- [Coil](https://github.com/coil-kt/coil)
- [.NET](https://dotnet.microsoft.com/)
- [Windows App SDK](https://github.com/microsoft/WindowsAppSDK)
- [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows)

部分弹幕前期设计有参考[NipaPlay](https://github.com/AimesSoft/NipaPlay-Reload)