# Mac Metal 4 transitions

This private helper is opt-in and built **on the target Mac**. It is not the default FFmpeg binary, not part of the Windows installer, and does not modify Homebrew FFmpeg. The desktop process does not download or build tools at runtime.

## Install

Requires Apple Silicon, macOS 26+, Xcode or Command Line Tools with the macOS 26 SDK, pkg-config and libx264 (Homebrew packages: `pkgconf`, `x264`). From the repository root:

```sh
bash tools/MacMetalTransitions/build.sh
```

The script verifies the pinned FFmpeg 8.1.2 source tarball, compiles the filter and installs the executable atomically in `~/.tiktok_publisher/tools/metal4-v1/`. For an offline build, set `FFMPEG_TARBALL` to the absolute path to the same release tarball. Building does not turn the feature on. The local build links to libx264 and enables FFmpeg's GPL configuration; do not distribute the executable without satisfying the applicable licenses. The transition timeline is derived from FFmpeg's LGPL vf_xfade.c.

## Enable and verify

In 系统设置 → TikTok 配置, set the shared processing limit to 4, enable **Metal 4 左滑 / 淡化转场（仅本机）** and save. The marker `mac-metal4-transitions.enabled` is outside account, preset and cloud-export settings. The 3+1 setting is independent. Metal takes precedence only for eligible episodes; look for `Metal 4 转场` and the encoder name in the log.

Supported: hardware-first H.264 VBR, progressive 8-bit SDR H.264/HEVC, matching 1080×1920 or 1920×1080 input/output geometry, even crop and bicubic scaling, speed/FPS/frame-drop filters and optional natural color. All junctions selected by the original planner must be slideleft or fade. Each Metal dispatch renders into a VideoToolbox pixel buffer; only the libx264 lanes download to system memory. Audio trim, tempo and crossfade use the existing timeline. Unsupported effects, mixed audio layouts or other transitions do not enter the helper. Render or output validation failures retry via the original encoder path; cancellation does not retry.

To verify the real queue integration using synthetic media and an isolated settings directory:

```sh
TEST_METAL4_HELPER="$HOME/.tiktok_publisher/tools/metal4-v1/ffmpeg" \
  dotnet test tests/TikTokPublisher.Core.Tests -c Release --filter FullyQualifiedName~MacMetalTransitionTests
```
