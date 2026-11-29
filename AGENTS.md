# Project Memory

## 开发规范

- 修改代码前阅读 [ConvertTools 开发规范](DEVELOPMENT.md)，按业务模块和层级放置代码。新增依赖时检查项目引用及其传递影响。
- 功能和缺陷修复按规范验证受影响入口，记录测试命令、执行结果和已知失败。涉及发布、队列、账号或数据迁移时，覆盖隔离、取消、重试及旧数据兼容。
- 参考 [架构审计](docs/architecture-audit.md) 处理历史偏差。触及历史代码时按本次变更范围逐步收敛。

## Bundled .NET SDK

- Run commands from the repository root, the directory containing `ConvertTools.sln` and `global.json`.
- The required SDK version is `8.0.422`, pinned by `global.json`.
- Use the bundled SDK when present, or an installed SDK that reports `8.0.422`.

  ```powershell
  $sdk = if (Test-Path ./.dotnet/dotnet.exe) { './.dotnet/dotnet.exe' } else { 'dotnet' }
  & $sdk --version
  ```

- Start the TikTok assistant from source with the same SDK.

  ```powershell
  & $sdk run --project ./src/TikTokPublisher/TikTokPublisher.Desktop/TikTokPublisher.Desktop.csproj -c Release
  ```
