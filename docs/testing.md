# 测试与回放

按 [README](../README.md) 准备同级执行库。以下命令在 Agent 根目录运行。Windows 需要 Git for Windows，Linux 需要 Git、Bash 和 `/usr/bin/setsid`。默认[工作流](../.github/workflows/ci.yml)不需要模型密钥；还原 NuGet 包与联调检出 MiniMcp 时需要网络。

```sh
dotnet restore Formlight.Agent.slnx
dotnet build Formlight.Agent.slnx -c Release --no-restore --no-incremental -p:AnalysisModeStyle=Recommended -warnaserror
dotnet format style Formlight.Agent.slnx --no-restore --verify-no-changes --severity warn
```

## 离线检查

```sh
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build
```

不带参数时运行全部离线检查（不调用外部模型；部分用例会操作临时目录、Git、Bash 或子进程）。开发时可按名称或分组运行：

```sh
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --list
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --check PlanAdmissionFailure CompactionDelivery
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --group web models
```

[检查入口](../tests/Formlight.Agent.Checks/Program.cs)按登记顺序运行，每项独立限时 30 秒，首项失败返回 `1`，未知名称或参数错误返回 `2`。CI 在 Windows 和 Linux 上运行完整离线清单及 CLI 回放。[Fixtures](../tests/Formlight.Agent.Checks/Fixtures) 中的 `ReplayFixture` 直接提供模型事件，`ResponseFixture` 模拟 HTTP 端点驱动真实 SDK，`ResponseGate` 控制并发时序。[Integration](../tests/Formlight.Agent.Checks/Integration) 集中放置本机执行、浏览器、后台作业与 MiniMcp 联调夹具。

| `--group` | 主要用例文件 | 覆盖范围 |
| --- | --- | --- |
| `git` | [GitChecks](../tests/Formlight.Agent.Checks/Integration/GitChecks.cs)、[GitLifecycleChecks](../tests/Formlight.Agent.Checks/Integration/GitLifecycleChecks.cs) | 未提交/提交/分支三类只读审查范围、并发准入与停服释放、受保护与目录替换边界、大文件待核对、补丁与 Bash 轮末归因 |
| `history` | [ConversationBranchChecks](../tests/Formlight.Agent.Checks/ConversationBranchChecks.cs)、[MemoryChecks](../tests/Formlight.Agent.Checks/MemoryChecks.cs)、[HistoryChecks](../tests/Formlight.Agent.Checks/HistoryChecks.cs)、[ConversationCommandChecks](../tests/Formlight.Agent.Checks/ConversationCommandChecks.cs)、[PlanChecks](../tests/Formlight.Agent.Checks/PlanChecks.cs)、[InteractionChecks](../tests/Formlight.Agent.Checks/InteractionChecks.cs)、[RecoveryChecks](../tests/Formlight.Agent.Checks/RecoveryChecks.cs)、[ConversationChecks](../tests/Formlight.Agent.Checks/ConversationChecks.cs) | 临时追问、分叉、单条/工具引用、重命名/固定/归档、全文检索与安全导出、模型历史检索、项目记忆提取/失效/开关、计划模式与初始化失败回滚、主动提问/队列/后台事件及压缩送达语义、追加/排队/重启恢复 |
| `web` | [MarkdownChecks](../tests/Formlight.Agent.Checks/MarkdownChecks.cs)、[PresentationChecks](../tests/Formlight.Agent.Checks/PresentationChecks.cs)、[DeskChecks](../tests/Formlight.Agent.Checks/DeskChecks.cs)、[WorkbenchChecks](../tests/Formlight.Agent.Checks/WorkbenchChecks.cs) | 安全 Markdown 渲染、计量与草稿恢复、跨页历史跳转、排队状态机、已记录补丁反向预览与恢复、编译诊断源码定位、源码浏览竞态与截断提示 |
| `models` | [ProviderChecks](../tests/Formlight.Agent.Checks/ProviderChecks.cs)、[HarnessChecks](../tests/Formlight.Agent.Checks/HarnessChecks.cs)、[PersonalizationChecks](../tests/Formlight.Agent.Checks/PersonalizationChecks.cs)、[SelectionChecks](../tests/Formlight.Agent.Checks/SelectionChecks.cs)、[ModelChecks](../tests/Formlight.Agent.Checks/ModelChecks.cs) | 共享目录与凭据轮换、回环 HTTP 与重定向拦截、全局/工作区运行偏好分层、角色路由与独立摘要预算、目录发现与下线阻断、预设与费用、主动连通性测试、工作区选择 |
| `loop` | [ReliabilityChecks](../tests/Formlight.Agent.Checks/ReliabilityChecks.cs)、[ProgressChecks](../tests/Formlight.Agent.Checks/Integration/ProgressChecks.cs)、[DeadlineChecks](../tests/Formlight.Agent.Checks/DeadlineChecks.cs)、[ReplayChecks](../tests/Formlight.Agent.Checks/ReplayChecks.cs) | 批次校验与参数纠错、重复调用与提前收尾、整轮/请求/停滞超时首因保留、断流与流关闭边界、取消与请求上限、CLI 回放与退出码 |
| `tools` | [HostingChecks](../tests/Formlight.Agent.Checks/HostingChecks.cs)、[OutputChecks](../tests/Formlight.Agent.Checks/OutputChecks.cs)、[WebChecks](../tests/Formlight.Agent.Checks/WebChecks.cs)、[EditingChecks](../tests/Formlight.Agent.Checks/Integration/EditingChecks.cs) | 轮次写入权、超长日志补读、搜索截断标记、联网搜索/抓取边界与计费、跨请求行覆盖复用、分页配额、多文件补丁预演与历史保留 |
| `context` | [AttachmentChecks](../tests/Formlight.Agent.Checks/AttachmentChecks.cs)、[GuidanceChecks](../tests/Formlight.Agent.Checks/GuidanceChecks.cs)、[CompactionChecks](../tests/Formlight.Agent.Checks/CompactionChecks.cs)、[PersonalizationChecks](../tests/Formlight.Agent.Checks/PersonalizationChecks.cs) | 文件/图片附件与压缩隔离、全局/项目/子目录规则、手动技能与命令模板预览、技能预算与补读、手动与自动压缩、证据重建、中断与溢出保护 |
| `protocol` | [ResponsesChecks](../tests/Formlight.Agent.Checks/ResponsesChecks.cs)、[RecordingChecks](../tests/Formlight.Agent.Checks/RecordingChecks.cs)、[PersonalizationChecks](../tests/Formlight.Agent.Checks/PersonalizationChecks.cs) | Responses SDK 序列化与前缀复用、按轮录制与离线回放、请求耗时与计量、补丁冲突与大补丁省略、末次仅总结、429 与发送前失败分类重试、未完成回答与断流停止 |

### 内存 CLI 回放

以下示例无需密钥或真实目录，用于快速验证工具批次与单项失败：

```sh
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- --replay CompleteCall
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- --replay MixedBatch
```

```text
[MixedBatch] Check the guide, draft and notes for release instructions.
Checking the release guide.
  read_file [guide] Completed — Run the offline checks.
  read_file [draft] Failed — File not found: draft.txt
  read_file [notes] Completed — Keep the test log.
guide.txt:2 — Run the offline checks. File not found: draft.txt. notes.txt:1 — Keep the test log.
Turn Completed (model requests: 2)
```

## 预算评估与本机集成

```sh
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --evaluate
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --local
```

- `--evaluate`（[BudgetEvaluation](../tests/Formlight.Agent.Checks/Integration/BudgetEvaluation.cs)）在真实临时工作区用预设 Responses 响应检验编辑预算边界（2 次仅预演、3 次写入未验证、4–48 次均在第 4 次完成验证）、分段审查预算（30 段任务在 6/24/48 上限下的覆盖与续接）、运行中改配置、CS0103 编译修复闭环（[EditingChecks](../tests/Formlight.Agent.Checks/Integration/EditingChecks.cs)）及重复失败提前总结（[ProgressChecks](../tests/Formlight.Agent.Checks/Integration/ProgressChecks.cs)）。`--local` 会一并运行 `--evaluate`。
- `--local`（[LocalChecks](../tests/Formlight.Agent.Checks/Integration/LocalChecks.cs)）直接调用本机执行库，覆盖多工作区并行、搜索与补读、取消与会话关闭、真实 .NET 编译与补丁恢复；另支持 `--folio PATH` 对 Folio 快照做确定性回放。

### 联调 MiniMcp

`formlight-minimcp` 对应提交以 [CI 工作流](../.github/workflows/ci.yml) 中的 `ref` 为准。将同级 `formlight-minimcp` 检出到兼容版本后运行联调脚本（会在 Agent 的 `artifacts/` 下临时构建 MiniMcp CLI）：

```sh
bash eng/check-minimcp.sh
```

也可直接指定已解压 [MiniMcp 发布包](https://github.com/Rukkhadevata123/formlight-minimcp/releases/latest)中的 DLL（自包含版用 `app/minimcp.dll`，框架依赖版用 `cli/minimcp.dll`）：

```sh
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --minimcp /path/to/app/minimcp.dll
```

[MiniMcpChecks](../tests/Formlight.Agent.Checks/Integration/MiniMcpChecks.cs) 使用独立回环端口、临时凭据与临时目录（不触碰日用配置），核对本机与 MiniMcp 共用搜索/技能/补丁行为、预演版本冲突、回包丢失标记 `Uncertain`、大输出补全与截断差异及取消清理。如需对照旧版不支持预演版本的宿主，可用 `--minimcp-legacy /path/to/old/cli/minimcp.dll`。

## 后台构建与几何报告

```sh
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --jobs
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --long-build
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --geometry
```

- `--jobs`（[JobChecks](../tests/Formlight.Agent.Checks/Integration/JobChecks.cs)、[JobFailureChecks](../tests/Formlight.Agent.Checks/Integration/JobFailureChecks.cs)）：在真实临时 .NET 项目构建期间验证独立目录并行、同目录排队/取消、临时追问与分叉隔离、Windows 环境变量保留、重启后产物读取，以及回包丢失、异常退出和凭据过滤。`--long-build` 额外等待 3 分钟以上确认后台构建跨轮存活（日常 CI 只跑 `--jobs`）。
- `--geometry`（[GeometryChecks](../tests/Formlight.Agent.Checks/Integration/GeometryChecks.cs)）：通过 CLI 和 Web 回放已录制的 [OCCT 与 Slang 对照数据](../tests/Formlight.Agent.Checks/Fixtures/nurbs-grid.json)，无需 GPU；传入可选 `--geometry BUILD_DIR` 可调用本机另行构建的 Vulkan 探针 `nurbs_grid_check.exe`。

![Web 回放固定报告的结果](images/geometry.png)

## 浏览器验收

完成 Release 构建后在仓库根目录运行。`-Suite Http` 仅需 PowerShell 7（Linux/Windows CI 均运行）；完整浏览器套件需要 Windows 和 Chrome，可加 `-Screenshots artifacts/screens` 保存截图（截图时自动把临时目录替换为示例路径，分享前仍请逐张核对）。

```powershell
pwsh -NoProfile -File ./eng/check-browser.ps1 -Suite Http
pwsh -NoProfile -File ./eng/check-browser.ps1 -Suite Review
pwsh -NoProfile -File ./eng/check-browser.ps1
```

[检查脚本](../eng/check-browser.ps1)使用独立临时配置、随机端口和双标签页模拟模型，退出时通过 `Browser.close` 与 `stop-host` 干净关闭 Chrome 与测试宿主。默认按序执行 [eng/browser](../eng/browser) 下的全部 14 个场景：

| 场景 | 验证重点 |
| --- | --- |
| `http`、`login` | 跨域拒绝、防伪 Cookie、登录与焦点可见性、空工作区启动、弹窗无模糊、提供方与 CLI 同步 |
| `conversation` | 临时追问、断线重连防重放、跨标签页追加/排队/改序/撤回、429 重试、代码高亮与滚动定位、预算恢复与删除确认 |
| `workspaces`、`models` | 同名工作区独立草稿、后台构建重连与产物下载、几何报告、连通性探测、回环 HTTP、模型目录/预设/录制/状态栏 |
| `context`、`attachments` | `/compact`、规则与技能诊断、全局/工作区偏好、文件/图片附件、项目记忆同步/失效复核、分叉与会话引用 |
| `finish`、`review`、`web` | 多页补读折叠与「现在收尾」、Git 审查三范围与续接、单轮联网授权/来源/费用 |
| `organize`、`plan`、`interaction` | 双标签页改名/固定/归档、全文检索与跨页跳转、安全导出与 404 撤销、计划双标签确认失效、阻塞提问刷新恢复 |
| `workbench`、`personalization` | 源码树对齐/面包屑/焦点/双栏与 360px 返回、编译诊断跳转、逐轮补丁与双标签恢复、角色设置/命令预览/手动技能 |

## 发布包验收

在 Windows x64 或 Linux x64 上使用 PowerShell 7.3+ 从仓库根目录运行 `pwsh -NoProfile -File eng/package.ps1`（再次打包用 `-OutputDirectory` 指定新目录；用 `-CheckDirectory` 仅验收已解压目录）。[打包脚本](../eng/package.ps1)核对 Web 与 CLI 同名文件、合并运行时并解压验证版本、离线回放、空配置登录和静态资源。

发布时先确认该提交在两个平台 [CI](../.github/workflows/ci.yml) 均通过，再推送匹配 `Directory.Build.props` 版本号的标签（例如 `v0.2.3`）；[发布工作流](../.github/workflows/release.yml)会核对版本号并直接复用该提交已通过 CI 产出的两份自包含包与 `SHA256SUMS` 发布，无需重复跑构建和测试。

## 何时需要真实模型

离线和浏览器检查验证执行语义、预算边界与交互状态；只有在评估引用准确度、重复调用率、真实流式工具兼容或费用表现时才需要真实模型请求。使用可发送的项目副本，固定模型、问题、预算与验收命令，分别记录结果、用量与实际磁盘改动。
