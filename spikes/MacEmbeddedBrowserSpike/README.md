# Mac ARM64 内置浏览器验证

这是独立的本地兼容性测试。正式桌面项目不引用它。输入一段本地 H.264/AAC MP4 即可复测：

```sh
dotnet run --project spikes/MacEmbeddedBrowserSpike -c Release -- "/absolute/path/to/sample.mp4"
```

程序创建临时 CEF 缓存并在 Avalonia 窗口加载本地测试页。先检查样片是否解出视频帧，再用项目当前版本的 Playwright 连接该页、填写中文、选择文件并检查播放状态。成功退出码为 0。测试不读取业务账号或发布队列。

在 M1 Pro 上，CefGlue 120.6099.215 默认运行时能加载本地页面，但 H.264 High/AAC LC 样片返回 MediaError 4，Playwright 1.52 连接时收到 `Browser.setDownloadBehavior: Browser context management is not supported`。这组依赖不用于正式账号。替换 CEF 构建后需重新验证媒体、CDP 和账号隔离。
