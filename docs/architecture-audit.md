# ConvertTools 架构与开发流程审计

审计日期为 2026-11-21。以 Windows 当前工作区为准，`HEAD` 为 `db422283`，工作区包含在开发中的本地变更。检查了 `src` 下 28 个项目的直接 `ProjectReference`，未发现项目引用环。统计了 `src` 下 860 个 C# 文件，排除 `bin` 和 `obj`，其中 51 个文件达到或超过 1,000 行。分层结论以关键调用点为依据。整改时按 [开发规范](../DEVELOPMENT.md) 新增和评审代码。

## 优先处理项

| 优先级 | 偏差与影响 | 整改路径与验收 |
| --- | --- | --- |
| 高 | **测试基线已有失败。** 涉及 TikTok 队列与历史记录、快手上传计数、短剧工作流与下载、执照翻译。没有可用的全量通过基线来判断随后改动是否引入回归。 | 分别在干净提交和待合并分支运行失败用例，区分产品回归、夹具问题和 Windows 环境依赖。优先确认队列顺序、限额和计数，修复后使解决方案测试通过。见下文验证记录。 |
| 高 | **图像依赖出现 NuGet 审计警告。** 当前 restore 对 `SixLabors.ImageSharp` 3.1.11 报 `NU1902` 和 `NU1903`，直接引用分布在多个产品项目。 | 统一评估修复版本和 Drawing 兼容性，升级后复验输入图片、封面、工程图和发布包。验收以相同范围内 restore 的相关警告消失为准。 [短剧基础设施](../src/ShortDrama/ShortDrama.Infrastructure/ShortDrama.Infrastructure.csproj#L30) · [TikTok Core](../src/TikTokPublisher/TikTokPublisher.Core/TikTokPublisher.Core.csproj#L15) · [TikTok UI](../src/TikTokPublisher/TikTokPublisher.Ui/TikTokPublisher.Ui.csproj) |
| 高 | **发布状态写入缺少可恢复边界。** 初次审计发现视频号状态直接覆盖 JSON，读取失败按空记录处理。中断或文件损坏可能导致重复处理。 | 已改用原子替换并增加提交前记录和待确认状态，见下文发布状态整改。 [PublishRunStateStore](../src/ChannelsPublisher/ChannelsPublisher.Core/Publishing/PublishRunStateStore.cs#L27) |
| 高 | **独立产品存在跨产品程序集依赖。** 初次审计发现 TikTok 引用了云帆启动项目，云帆授权和视频号证书生成又依赖 TikTok 实现。 | 启动入口、授权、证书、配置存储和并发调度已拆分。云帆界面库仍复用部分界面、配置兼容规则及素材业务模型。 [TikTok 桌面引用](../src/TikTokPublisher/TikTokPublisher.Desktop/TikTokPublisher.Desktop.csproj#L29) · [云帆授权入口](../src/PlatformPublisher/PlatformPublisher.Ui/YunfanLicenseGate.cs) · [视频号证明服务](../src/PlatformPublisher/PlatformPublisher.Weixin/Publishing/WeixinProofArtifactsService.cs) |

## 分层与工程流程偏差

| 偏差 | 代码证据 | 整改与验收 |
| --- | --- | --- |
| Core 和 Common 混合业务规则与 I/O | `TikTokPublisher.Core` 直接依赖 `ShortDrama.Infrastructure`、Playwright 和 SQLite，队列与设置类直接打开数据库。`PlatformPublisher.Common` 包含发布策略和 SQLite 任务仓储。`ChannelsPublisher.Core` 的账号存储使用云帆持久化实现。 [TikTok Core 项目](../src/TikTokPublisher/TikTokPublisher.Core/TikTokPublisher.Core.csproj#L9) · [队列数据库](../src/TikTokPublisher/TikTokPublisher.Core/Queue/WorkspaceQueueDatabase.cs#L485) · [云帆任务仓储](../src/PlatformPublisher/PlatformPublisher.Common/Services/PublishJobStore.cs#L97) · [视频号账号存储](../src/ChannelsPublisher/ChannelsPublisher.Core/Services/AccountStore.cs#L3) | 按用例逐步引入仓储契约，SQL 和存储兼容逻辑归入适配器。选一个队列或账号功能试点，验收点为规则可独立测试、适配器使用真实临时库验证，现有数据库仍可读取。 |
| 界面负责业务调度和文件变更 | TikTok `MainViewModel` 约 7,882 行，构造账号存储并直接删除目录。`TikTokQueueView.axaml.cs` 约 4,765 行，直接构造浏览器自动化并持有调度器、发布配置和状态存储。云帆 `MainWindowViewModel` 约 5,655 行，直接写入配置并构造快手准备服务。短剧 `MainWindowViewModel` 约 5,217 行，直接写入项目配置。 [TikTok 主界面](../src/TikTokPublisher/TikTokPublisher.Ui/ViewModels/MainViewModel.cs#L318) · [TikTok 队列视图](../src/TikTokPublisher/TikTokPublisher.Ui/Views/TikTokQueueView.axaml.cs#L28) · [云帆主界面](../src/PlatformPublisher/PlatformPublisher.Ui/ViewModels/MainWindowViewModel.cs#L1963) · [短剧主界面](../src/ShortDrama/ShortDrama.Desktop/ViewModels/MainWindowViewModel.cs#L2299) | 结合下一次相关修改逐项迁移。优先提取项目删除、队列命令和运行配置生成用例。验收点为界面调用用例并反馈结果，状态变更可在无窗口环境测试，用户入口和数据行为通过回归。 |
| 浏览器适配器负责多个发布阶段 | `WeixinSeriesSubmissionPage` 约 5,730 行，包含首屏表单、分集上传、最终提交和诊断导出。TikTok 平台 API 和 Playwright 流程位于 `Ui/Services/TikTok`。 [视频号提交页](../src/ShortDrama/ShortDrama.Infrastructure/Automation/Weixin/Pages/WeixinSeriesSubmissionPage.cs#L198) · [TikTok 上传服务](../src/TikTokPublisher/TikTokPublisher.Ui/Services/TikTok/TikTokApiUploadService.cs) | 在下一次发布链路修改时，先从已有阶段接口拆出诊断和页面动作，保留既有调用次序。让浏览器适配器能够独立于 Avalonia 控件进行验证。 |
| 默认测试命令遗漏部分检查 | `PrepCheck`、`SchedulerCheck` 为可执行项目，由 `dotnet run` 验证。`ShortDrama.Cli.Tests` 本次没有发现测试。当前仓库未发现已跟踪的常见 CI 配置，远端合并规则待确认。 [素材准备检查](../tests/ChannelsPublisher.PrepCheck/ChannelsPublisher.PrepCheck.csproj) · [调度检查](../tests/ChannelsPublisher.SchedulerCheck/ChannelsPublisher.SchedulerCheck.csproj) · [CLI 测试项目](../tests/ShortDrama.Cli.Tests/ShortDrama.Cli.Tests.csproj) | 本地合并验收明确运行两项控制台检查。后续将检查迁入 xUnit 或纳入自动验证入口，并为 CLI 增加有业务意义的用例。自动化验收应能发现测试、检查退出码并报告失败。 |
| 调度检查漏掉账号内顺序断言 | `SchedulerCheck` 构造每个账号的 `expected` 顺序，后续仅断言完成条数。同账号任务串行但发生顺序变化时，该段断言仍可通过。 [调度检查](../tests/ChannelsPublisher.SchedulerCheck/Program.cs#L42) | 按提交顺序比较完整的任务 ID 序列，并保留全局并发上限、账号内并发和完成数的断言。 |
| 模块文档与实现有偏差 | 云帆 README 描述为完全分离，但存在跨产品引用。README 末尾仍将 `publish-jobs.json` 列为任务存储，而持久化说明记录了 SQLite 主库和旧 JSON 导入。视频号 README 的示例命令缺少一层 `ChannelsPublisher` 路径。 [云帆 README](../src/PlatformPublisher/README.md) · [持久化说明](../src/PlatformPublisher/docs/persistence.md) · [视频号 README](../src/ChannelsPublisher/README.md#L22) | 同步产品隔离范围、已共享边界和真实存储位置。以仓库根目录为起点执行 README 中的命令。 |
| 临时产物与源码在工作区混放 | `.gitignore` 已覆盖 `.tmp/` 和 `artifacts/`，当前 `tmp/` 与 `tools/ImageUploadProbe/` 为未跟踪目录，探针目录下存在发布产物。 [忽略规则](../.gitignore) | 确认探针源码的维护价值和产物归属后整理。保留可复用工具和必要文档，运行及发布产物写至已忽略目录。验收以干净构建后的状态检查为准。 |

## 当前工作区验证

使用 `./.dotnet/dotnet.exe`，版本 `8.0.422`。默认 Release 输出被运行中的 TikTok 桌面进程锁定。使用 `build ./ConvertTools.sln -c Release --artifacts-path <独立临时目录>` 构建通过，报告 145 条警告。独立执行 `PrepCheck` 和 `SchedulerCheck` 均通过。调度检查确认全局并发峰值为 2，账号内并发峰值为 1，完成 9 条素材。

`test ./ConvertTools.sln -c Release` 报告多处失败，`ShortDrama.Infrastructure.Tests` 未结束，随后终止本次全量执行。单独重跑该测试项目时，VSTest 在 45 秒无活动后中止并指向 `EnsureTokenAsync_Coalesces_Concurrent_Initial_Logins`。用独立构建产物单跑这条用例也触发了 30 秒超时。该用例对 `loginStarted.Task` 的等待没有超时，应检查登录替身未发出信号的执行路径，并让测试在该路径上可诊断地失败。 [并发登录用例](../tests/ShortDrama.Infrastructure.Tests/Automation/HongguoHighDramaChainTests.cs#L442)

下表为整改前报告的部分失败。

| 测试项目 | 失败样例 |
| --- | --- |
| `ShortDrama.Core.Tests` | `RunAsync_Should_Execute_CostReport_Step` 在 Windows 断言固定 `/` 路径分隔符。 [测试断言](../tests/ShortDrama.Core.Tests/Workflow/WorkflowRunnerTests.cs#L58) |
| `TikTokPublisher.Core.Tests` | 部分 `QueueWorkerRunnerTests` 的同账号顺序、追加顺序和限额停止断言失败。历史事件用例返回空集合，外部浏览器模式归一化结果也与断言不同。 [队列测试](../tests/TikTokPublisher.Core.Tests/QueueWorkerRunnerTests.cs) · [发布默认值测试](../tests/TikTokPublisher.Core.Tests/TikTokPublishDefaultsTests.cs) · [历史事件测试](../tests/TikTokPublisher.Core.Tests/TikTokExecutionHistoryServiceTests.cs) |
| `PlatformPublisher.Kuaishou.Tests` | `Finished_run_counts_even_when_the_state_file_still_says_running` 失败，应复查完成事件与落盘状态的判定优先级。 [上传计数测试](../tests/PlatformPublisher.Kuaishou.Tests/KuaishouTodayUploadCounterTests.cs) |
| `PlatformPublisher.Desktop.Tests` | 营业执照用例仍断言旧版印章文字，另一个用例在文件句柄释放前删除 Word 文件。 [营业执照翻译测试](../tests/PlatformPublisher.Desktop.Tests/BusinessLicenseTranslatorTests.cs) |
| `ShortDrama.Infrastructure.Tests` | 红果设备状态、Pikachu 视频夹具和工程图标题裁切用例出现失败。 [红果测试](../tests/ShortDrama.Infrastructure.Tests/Automation/HongguoStandardEditionTests.cs) · [下载测试](../tests/ShortDrama.Infrastructure.Tests/Automation/PikachuDramaChainTests.cs) · [工程图测试](../tests/ShortDrama.Infrastructure.Tests/Imaging/ProjectImageTemplate11Tests.cs) |

## 测试基线整改记录

在当前工作区和独立的 `f1039444` 干净检出中对照了测试失败。干净检出的对照运行排除了已知挂起的并发登录用例。其余失败中的固定日期、Windows 路径、旧协议夹具和过期行为断言在两边均有复现。

使用仓库内 `artifacts/remediation-verified` 作为独立输出目录，Release 构建通过。解决方案测试通过 2,273 项，失败 0 项。`ShortDrama.Cli.Tests` 仍无可发现用例。独立执行 `PrepCheck` 和 `SchedulerCheck` 均通过。检查了两种 `TikTokPublisher.Core` 产物，完整版包含截图脚本和证明模板等 11 项内嵌资源，登记 PDF 版按配置省去这些资源。

- 红果并发登录测试在进入替身前会读取本机注册表。缺少注册表时，请求提前失败，测试仍等待登录信号。现使用独立设备夹具，等待设有超时，仍断言八个并发请求只触发一次登录。共享设备缓存的两组测试已串行执行，避免临时目录覆盖。 [并发登录测试](../tests/ShortDrama.Infrastructure.Tests/Automation/HongguoHighDramaChainTests.cs#L443)
- 快手上传计数按实际落盘日期查询，并分别核对成功与草稿状态。TikTok 历史事件改用相对时间，串行队列用例显式使用单上传槽并保留顺序及限额断言。 [快手计数](../tests/PlatformPublisher.Kuaishou.Tests/KuaishouTodayUploadCounterTests.cs#L114) · [TikTok 队列](../tests/TikTokPublisher.Core.Tests/QueueWorkerRunnerTests.cs#L400)
- 短剧下载测试更新红果协议响应和 MP4 夹具。成本报表使用平台路径断言。工程图用例验证实际文字宽度超出视口后才触发裁切。执照 Word 测试验证两枚内嵌印章及引用关系，并在释放文件句柄后清理产物。
- 原始文件信息截图的自动测试在截图边界使用替身来验证真实素材选择、输出保留和目录清理。上传绑定用例使用预生成的测试图片。真实 Windows 资源管理器抓图仍需在交互桌面验证。 [截图测试](../tests/TikTokPublisher.Core.Tests/TikTokSourceFileInfoScreenshotServiceTests.cs)
- `RegistrationPdf` 引用删减资源的 `TikTokPublisher.Core` 变体，原先仅区分最终输出目录。并行构建可能共享中间 DLL，导致完整版丢失内嵌资源。登记版的中间目录已单独配置。 [登记 PDF 项目引用](../src/TikTokPublisher/TikTokPublisher.RegistrationPdf/TikTokPublisher.RegistrationPdf.csproj#L20)

## 整改顺序

1. 先建立可重复的验证基线。确认队列、限额、计数和依赖警告。对状态文件损坏、中断或重复投递补上针对性回归。将 build、test 和视频号控制台检查纳入同一个自动验证入口。
2. 再收敛跨产品引用。从授权和证书生成两个现有共享场景着手，以两个桌面应用的启动、打包、配置和历史数据作为验收边界。
3. 随功能和缺陷修复逐步迁移 UI 中的业务和 I/O。从风险较高的队列状态修改、项目路径删除及运行配置入手，每次只移动能独立验证的职责，并同步模块文档。

## ImageSharp 安全升级验证

2026-11-21 在包含本地改动的隔离检出中，将三处 `SixLabors.ImageSharp` 引用从 `3.1.11` 升至 `3.2.0`，保留 `ImageSharp.Drawing` `2.1.7`。解决方案还原开启直接和传递依赖审计，解析出的 ImageSharp 版本统一为 `3.2.0`，相关 `NU190x` 安全警告消失。其他包的警告继续报告。 [ImageSharp 3.2.0 发布说明](https://github.com/SixLabors/ImageSharp/releases/tag/v3.2.0)

Release 构建在 `SixLabors.ImageSharp.targets` 报告缺少许可证。候选版本保留在隔离检出中，主工作区仍使用原版本。有效的 Six Labors 许可证是继续构建、验证封面和工程图、检查安装包及重跑全量测试的前置条件。 [Six Labors 的许可证配置说明](https://docs.sixlabors.com/articles/imagesharp/)

## 视频号发布状态整改

发布调度持有状态文件的跨进程锁。写入使用同目录临时文件，刷新到磁盘后替换正式文件。旧版成功记录可直接续传。状态损坏时提交入口报错并保留文件，等待核对后恢复或清除。 [状态存储](../src/ChannelsPublisher/ChannelsPublisher.Core/Publishing/PublishRunStateStore.cs)

草稿保存和正式发表在触发提交前写入待确认状态。收到平台成功提示后，先更新记录再通知界面。取消、中断、提交反馈缺失和完成状态写入失败均保留待确认记录，后续运行会拦住该素材并继续处理其他可运行项。续传命中完成记录时会在浏览器连接前跳过。 [发布调度](../src/ChannelsPublisher/ChannelsPublisher.Core/Publishing/PublishScheduler.cs)

回归用例使用临时目录和替身验证旧记录、脏文件、并发写入、进程互斥、取消和完成落盘失败。视频号调度检查现逐项比对同账号完成顺序。真实平台的成功提示需要交互验收。 [状态恢复用例](../tests/PlatformPublisher.Materials.Tests/ChannelsPublishRunStateTests.cs) · [调度检查](../tests/ChannelsPublisher.SchedulerCheck/Program.cs)

Release 构建通过，解决方案通过 2,289 项测试，失败 0 项，其中包含 10 项状态恢复回归。`PrepCheck` 和 `SchedulerCheck` 均通过。

## 跨产品程序集整改

- `PlatformPublisher.Ui` 提供可嵌入的快手工作区和平台服务装配。TikTok 的快手入口引用该库。TikTok 与云帆启动项目各自生成独立产物，TikTok 发布时无需再过滤云帆启动器。 [平台界面库](../src/PlatformPublisher/PlatformPublisher.Ui/PlatformPublisher.Ui.csproj)
- `PublisherShared.Licensing` 提供授权协议、票据验证及授权状态存储，`PublisherShared.Licensing.Ui` 提供登录对话框。两个启动入口沿用各自的产品、接口前缀和授权数据目录，登记 PDF 也复用共享对话框。
- `PublisherShared.Certificates` 提供本地时间戳模板、字体及渲染。TikTok 通过队列适配器调用，视频号直接传递其工作目录、标题和申请人配置。`PlatformPublisher.Weixin` 的还原图中没有 TikTok 项目。 [视频号证书回归](../tests/PlatformPublisher.Weixin.Tests/WeixinProofArtifactsServiceTests.cs)

两个客户端分别通过 Release 构建和 `dotnet publish` 产物检查。分别离线启动到「软件授权登录」，登录后的主窗口尚未交互验收。全量测试通过 2,292 项，失败 0 项。视频号素材准备和调度检查均通过。

## 配置存储和任务隔离整改

- 云帆的授权设置、短剧下载配置、下载队列、AI 设置和远程调度参数由各自仓储写入云帆 `app.db`。内嵌快手和独立云帆共用云帆数据路径，TikTok 的下载页仍用 TikTok 的配置和任务库。设置保留原 JSON 键名及未知字段，设备标识等后台更新在事务中合并。 [云帆配置仓储](../src/PlatformPublisher/PlatformPublisher.Ui/Services/YunfanClientSettingsRepository.cs) · [配置回归](../tests/PlatformPublisher.Desktop.Tests/YunfanSettingsIsolationTests.cs)
- 两端分别创建调度器实例，并复用 `PublisherShared.Scheduling` 的占位和分发规则。其他平台在检查项目冲突时扫描文件元数据。快手归档与恢复使用快手任务时间和归档文件，保留现有元数据格式。 [调度库](../src/PublisherShared/PublisherShared.Scheduling/PublisherShared.Scheduling.csproj) · [归档回归](../tests/TikTokPublisher.Core.Tests/TikTokArchivedProjectServiceTests.cs)

隔离验收用临时数据目录打开了授权通过后的 TikTok 主窗口、快手内嵌工作区和云帆主窗口。测试宿主执行实际界面初始化，本轮未使用线上账号。Release 构建通过，全量测试通过 2,295 项，失败 0 项。视频号素材准备和调度检查均通过。

## TikTok 队列项目删除整改

- 勾选删除仍由界面确认及显示结果。用例校验当前工作区、账号绑定、队列成员、项目状态及 source 和 workflow 的归属，拒绝工作区外路径、保留目录、链接和其他队列项目的目录。运行中的工作区需先停队列，删除期间新的队列执行会被拦截。 [项目删除用例](../src/TikTokPublisher/TikTokPublisher.Core/Queue/QueueProjectDeletionUseCase.cs)
- 每个项目暂存到当前工作区的 `.queue-deletions`，队列删除和完成标记在同一 SQLite 事务提交。提交前取消、目录移动失败或队列写入失败时回滚目录，保留队列项目供重试。提交后写入版权恢复快照，再清理暂存目录。最终清理失败时反馈暂存路径和 `restore.json`，供核对及恢复。 [队列存储](../src/TikTokPublisher/TikTokPublisher.Core/Queue/WorkspaceQueueDatabase.cs)
- 完成标记用于屏蔽迟到的旧队列快照。扫描队列时只对通过路径校验的旧版待删除目录继续清理。完成标记不会触发物理删除，项目可通过显式导入重新加入。 [删除回归](../tests/TikTokPublisher.Core.Tests/QueueProjectDeletionUseCaseTests.cs)

验证在临时工作区完成，覆盖成对删除、路径和归属拒绝、占用回滚、暂存后取消、队列写入失败及暂存清理失败。Release 构建通过，全量测试通过 2,313 项，失败 0 项。视频号素材准备和调度检查均通过。

## TikTok 队列命令整改

- `QueueExecutionUseCase` 校验启动账号、账号工作目录、项目筛选和队列状态。工作区名额从启动准备持有到终态刷新和落盘结束，单工作区停止会取消该工作区的准备或运行，其他工作区可以继续执行。运行状态仍由原队列执行器记录，停止后的续跑沿用已完成步骤。 [队列执行用例](../src/TikTokPublisher/TikTokPublisher.Core/Queue/QueueExecutionUseCase.cs)
- `QueueRetryUseCase` 校验远程重试选中的项目并沿用原步骤状态。同账号运行队列可以接纳追加重试，空闲工作区经校验后重新启动。重试入口保留已完成步骤，项目删除记录继续屏蔽过期请求。界面负责选择、强制重跑确认和结果反馈。 [队列重试用例](../src/TikTokPublisher/TikTokPublisher.Core/Queue/QueueRetryUseCase.cs)

队列回归使用临时工作区、SQLite 和替身发布宿主，覆盖启动、按账号停止与续跑、失败重试、拒绝跨账号工作目录，以及多工作区启动时只取消指定工作区。 [队列回归测试](../tests/TikTokPublisher.Core.Tests/QueueWorkerRunnerTests.cs)

使用仓库 .NET SDK 8.0.422 执行 `dotnet build ./ConvertTools.sln -c Release` 和 `dotnet test ./ConvertTools.sln -c Release --no-build`，两条命令均使用同一隔离产物目录。Release 构建通过，定向回归 7 项通过，全量测试 2,321 项通过，失败和跳过均为 0。视频号素材准备和调度检查均通过。为避免固定延时和并发上传导致误判，机器资源测试等待有效采样，项目顺序测试显式串行上传。
