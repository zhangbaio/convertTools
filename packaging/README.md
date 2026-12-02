# TikTok 短剧助手安装包

## 构建

构建机需要安装 .NET SDK 和 Inno Setup 6，然后运行：

```powershell
.\packaging\package-tiktok-installer.ps1
```

输出安装包：

```text
artifacts\INSTALL\TikTokShortDramaUploader-Setup-<version>.exe
```

只发布文件、不编译安装包：

```powershell
.\packaging\package-tiktok-installer.ps1 -SkipInstallerCompile
```

下载并打包 Playwright Chromium：

```powershell
.\packaging\package-tiktok-installer.ps1 -InstallPlaywrightChromium
```

## 发布可自动更新的 Windows 版本

XINGE 需要部署客户端发布接口。管理员在「阿里云配置」保存对应 Bucket 的凭据，发布对象位于 `client-releases/tiktok/` 下，该前缀需要能通过 HTTPS 下载。发布脚本使用短时上传地址。

```powershell
dotnet tool install --global vpk --version 1.2.161
$server = "https://xinge.dramaflow.vip"
$version = "3.24.0"
.\packaging\build-tiktok-client-update.ps1 -ServerUrl $server -Version $version
.\packaging\publish-tiktok-client-update.ps1 -ServerUrl $server -ReleaseDir ".\artifacts\client-updates\$version" -Notes "版本说明"
```

每次使用递增的三段版本号和固定包 ID `TikTok.ShortDramaAssistant`。构建脚本先获取上一版作为差分基线，首版只生成完整包。发布脚本校验文件并上传到独立目录，最后登记当前版本。客户端启动和手动检查都读取当前版本。Velopack 安装的客户端优先尝试差分，必要时下载完整包。原 Inno 安装的电脑需要先运行 Velopack Setup。

## 安装体验

- 安装向导支持选择安装目录，默认安装到当前用户目录，不需要管理员权限。
- 安装向导有“重置本地数据”复选框，默认不勾选。
- 勾选重置时会清理当前用户的 `%USERPROFILE%\.tiktok_publisher` 中的账号、登录态、授权态等本地数据，但保留 `app.db` 和 `reports` 上传记录；同时会清空 `app.db` 中的红果新接口账号/密码、红果高码率账号/密码、AI 文本 Key 和 AI 图片 Key，不会删除工作目录中的短剧素材。高码率启动密钥缓存在 `%LOCALAPPDATA%\HongguoHighClient\`，不随这次重置删除。

## 从 TikTok 台账打开客户端

在 Windows 客户端登录与网页相同的 XINGE 账号。台账中选择「打开 TikTok → 在客户端打开」。客户端根据注册邮箱匹配本地 TikTok 用户名，找不到时导入并以公司中文名称作为默认昵称。企业认证页会在浏览器登录账号核对通过后打开。

Inno Setup 安装时会注册唤起协议。使用自动更新安装包的用户更新后需启动一次客户端。国际站账号可通过台账中的独立 Edge 窗口打开。

## 可随安装包携带的依赖

- .NET 运行时：脚本使用 `--self-contained true`，会打进发布目录。
- 字体：自动复制 `src\ShortDrama\tools\fonts` 到安装目录的 `tools\fonts`。
- ffmpeg/ffprobe：当前仓库没有内置二进制。需要离线运行时，把 full build 文件放到 `packaging\dependencies\tools\win-x64\ffmpeg\ffmpeg.exe` 和 `ffprobe.exe`，脚本会复制进安装包。打包脚本会校验扩展视频解码器，避免播放器可正常播放、精简版 FFmpeg 却无法抽帧的情况。
- Frida / embeddable Python：打包脚本会下载 Python 3.11 embeddable 和 **固定版本** `frida==16.7.19` 的 Windows wheel，放到 `packaging\dependencies\tools\win-x64\python`。不要改成 PyPI latest：Frida 17.x 能挂钩 HG 2.1.6，但抽不到 Enc/Sign Master。不依赖短剧助手，也不要求用户 `pip install frida`。
- Playwright Chromium：使用 `-InstallPlaywrightChromium` 下载到发布目录，或预先放到 `packaging\dependencies\ms-playwright`。
- WebView2 Runtime：把 `MicrosoftEdgeWebView2RuntimeInstallerX64.exe` 放到 `packaging\dependencies`，安装器会在目标机器上静默安装/修复 WebView2。若文件只有约 2MB，则它是 Evergreen bootstrapper，目标机器安装时仍需联网；纯离线完整包请放入 Microsoft 官方 Evergreen Standalone Installer。

`packaging\dependencies` 是本地缓存目录，默认不入库。
