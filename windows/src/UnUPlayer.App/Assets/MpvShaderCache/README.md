# mpv 着色器缓存种子

本目录的 `shader_*` 文件是随包预置的 libplacebo DXBC 着色器缓存种子（首次运行时复制到
`%LOCALAPPDATA%\UnU-Player\cache\mpv`，仅在目标文件不存在时写入）。

- 生成环境: mpv `v0.42.0-303-gaf4a2cd74`（zhongfly/mpv-winbuild 2026-12-22 构建）,
  libplacebo `v7.420.0`, `vo=libmpv` + D3D11 render API + `gpu-next` + `d3d11va`,
  默认选项（含 `cscale=bilinear`）。
- 内容: 1080p SDR 8-bit H.264 (NV12/BT.709) 在窗口输出尺寸下的颜色转换/缩放/抖动等 DXBC 字节码，
  与 GPU 型号无关，D3D11 驱动按字节码再次编译；其它格式/选项在首次播放时按需生成并写入同一缓存目录。
- 维护: 升级 mpv/libplacebo 后旧缓存会被自动忽略（版本不匹配），可用新版本冷启动一次播放
  1080p H.264 测试片后，把 `cache/mpv/shader_*` 复制回本目录更新种子。
- 许可: 着色器字节码由 libplacebo（LGPL-2.1-or-later）在运行时生成，随 libmpv 一起分发；
  第三方许可声明见仓库后续的许可证清单。
