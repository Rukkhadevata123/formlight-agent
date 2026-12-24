# 测试与回放

按 [README](../README.md) 准备同级执行库。以下命令在 Agent 仓库根目录运行。Windows 需要 Git for Windows，Linux 需要 Git、Bash 和 `/usr/bin/setsid`。默认[工作流](../.github/workflows/ci.yml)不需要模型密钥。还原 NuGet 包和检出指定提交的 MiniMcp 需要网络。

```sh
dotnet restore Formlight.Agent.slnx
dotnet build Formlight.Agent.slnx -c Release --no-restore --no-incremental -p:AnalysisModeStyle=Recommended -warnaserror
dotnet format style Formlight.Agent.slnx --no-restore --verify-no-changes --severity warn
```

## 离线检查

```sh
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build
```

不带参数时运行全部离线检查。离线表示不调用外部模型，部分用例仍会访问临时文件、执行 Git、启动 Bash 或运行子进程。开发时按名称或分组选取相关场景。

```sh
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --list
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --check DraftDelivery FailedAdmission
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --group web models
```

[检查入口](../tests/Formlight.Agent.Checks/Program.cs)按登记顺序运行，打印每项耗时，首项失败返回 1。名称忽略大小写，未知名称或缺少参数返回 2，避免选错用例却得到通过结果。每项独立计时 30 秒。运行器向可取消的操作传递令牌，等待任务和异步清理结束再报告结果。同步操作或不响应取消的代码仍可能超时运行，CI 另设作业时限。带 `--local` 等参数的专项入口各自计时。

CI 在 Windows 和 Linux 上运行完整离线清单及真实 CLI 入口。

[Fixtures](../tests/Formlight.Agent.Checks/Fixtures) 中的 `ReplayFixture` 直接提供模型事件，`ResponseFixture` 模拟 HTTP 端点，让真实 SDK 处理请求和流。需要停在某次请求时，用 `ResponseGate` 等待到达并显式放行。工作区夹具提供隔离目录和异常退出子进程。[Integration](../tests/Formlight.Agent.Checks/Integration) 集中放置本机执行、浏览器、后台任务和 MiniMcp 联调代码。默认执行范围以入口登记的用例为准。

[GitChecks](../tests/Formlight.Agent.Checks/Integration/GitChecks.cs) 在临时目录真实创建提交、分支、暂存区和未跟踪文件，模型端点使用固定响应。可据此检查差异选择、工具权限和报告处理。评估模型发现缺陷的能力需要另做真实对照。取消信号由运行器传给 Git 进程、CLI 调用或 Web 宿主。

| 检查 | 关键断言 |
| --- | --- |
| [ConcurrentReviewAdmission、ShutdownDuringAdmission](../tests/Formlight.Agent.Checks/Integration/GitLifecycleChecks.cs) | 暂停一次 Git 采集。另一工作区可以完成问答并移出最近列表，同一对话拒绝重复提交。停服释放准备中的租约 |
| `CancelDuringGitInspection` | 暂停轮末采样，核对迟到的停止请求被拒绝，原回答不变，已排队的下一轮只启动一次 |
| `ReviewComparisons` | 空范围零请求，首提交按空树比较，指定提交和分支忽略工作区噪声。固定的两条发现按风险排列，干净样例不增加问题。分支增加提交后说「继续」，重新取差异并保留只读工具 |
| `ReviewBoundaries` | 非 Git、非法基准、受保护路径、已跟踪和未跟踪长文本截断、轮末分层提示、密钥过滤、范围外引用以及模型调用 Bash 的拒绝路径 |
| `ReviewPathScope` | 目录与文件双向替换，核对未提交、指定提交、分支和本地面板均未带出受保护子文件，普通文件仍可见 |
| `ReviewReplacement` | 暂存删除后在原路径新建文件。审查同时收到两层证据，面板不存未跟踪正文，二进制替换不影响删除证据 |
| `ReviewUnverifiedWorktree` | 在两次采样间等长改写大文件，保留暂存层及其他文件，工作区内容标为待核对 |
| `GitAttribution` | 实际执行补丁和 Bash。两层同时修改、重命名、既有未跟踪文件、外部续写同一文件，核对持久化状态与写入回执的 `changeId` |

[PresentationChecks](../tests/Formlight.Agent.Checks/PresentationChecks.cs) 核对有缺报时的计量、追加与排队的输入限制、草稿恢复时的模式与比较范围、历史分页、跨页跳转（`ReadThrough`）、改名后的过期分页拒绝和录制删除后的刷新。

[SelectionChecks](../tests/Formlight.Agent.Checks/SelectionChecks.cs) 对照 Web 和 CLI 发到模拟端点的模型 ID 和思考档位，覆盖省略参数、显式关闭、无效选择与删除。工作区检查覆盖空列表启动、目录占用、重试、空闲释放、重启、原路径替换和历史绑定。

| 检查 | 关键断言 |
| --- | --- |
| [`HarnessLayers`](../tests/Formlight.Agent.Checks/HarnessChecks.cs) | 两个工作区的身份绑定、独立记忆读写开关（含只读审查强制关闭生成）、窗口约束、预设与单轮覆盖、清除设置、陈旧表单和非法字段 |
| `HarnessAdmission` | 在第一次模型请求中修改偏好，核对本轮和下一轮的实际规则、工具裁剪、重复停止次数及 CLI 与 Web 的一致性 |
| `ExpandedHistory` | 近期问答和执行事实均设为 8,192 个单元，核对重新载入摘要后仍能看到最新更正 |
| `CompactionSettings` | 同一历史切换自动、关闭、手动压缩和输入溢出，检查阈值取整、提示词、摘要输出与录制隔离 |
| `Discovery` | 只向配置端点请求模型目录，覆盖分页、缺字段、小窗口、按模型上限预留输出、离线回退及下线拒绝 |
| `ConnectivityProbe` | 主动连通性测试，覆盖目录可用、流式事件、模拟函数调用与结果续接，以及缺目录、直返文本、认证拒绝、断流、重定向和非法函数调用 |
| `PresetsAndCosts` | 核对 Web 和 CLI 生效的 48 次预设、模型 ID、思考等级与 1M 输入预算。检查预设删除、工具能力、混合币种、缺少计数和跨轮累计 |
| `TurnOwnership` | 绑定失败后释放写入权，宿主仍可用原会话，读取历史不要求模型配置可用 |
| [`ProjectGuidance`](../tests/Formlight.Agent.Checks/GuidanceChecks.cs) | 两个工作区使用不同构建约定和同名技能，核对 SDK 请求中的规则标题、技能名称、同轮前缀、工具授权、端点、凭据、续接刷新与压缩隔离 |
| `SkillBoundaries` | 自定义全局目录、文件头与正文分离、读取顺序、越界和同名资料。Linux 另测符号链接 |
| `GuidanceBudget`、`SkillPages` | 4,096 输入预算下的目录与指令裁剪、遗漏项不可读取、技能补读页的来源和录制隔离 |
| `ReadDuringCheckpoint` | 等待排队消息写入后读取快照，检查并发更新期间的完整性和撤回后的持久状态 |
| `Steering` | 在两次调用间接收指令，保留完成项，跳过余项，按原 ID 交回结果并附上更正 |
| `RepeatedReads` | 同一文件换调用 ID、调整参数顺序和显式默认值，核对剩余时间、输入余量、换策略提示与提前总结。收尾前收到更正时继续调用工具 |
| `FinalRequestSteering`、`PendingMessages` | 末次请求只能排队，核对撤回后的额度、换行、代理对和未确认送达的指令 |
| `QueuedMessages`、`PausedQueue` | 两个调用者撤回同一项，按顺序合并下一轮。仅修改请求上限时下一轮使用新额度，拒绝旧轮次和变更思考等级的预设。取消或提供方失效后重启不重放 |
| `CancelledDraft`、`UnconfirmedCancellation` | 中断时保留已完成工具、部分正文和相关补充，写入未确认时保留待核实状态 |
| `Deadlines`、`ProviderTimeout` | 模拟时钟覆盖 210 秒连续进展、停滞及多项时限相继触发，断言收尾时保留首因。轮末核对期间触发整轮期限和宿主关闭，核对已完成的回答及队列不丢失。用不返回响应的模拟端点验证 Web 与 CLI 共用时限 |
| `BoundedHistory` | 34 轮长回答完整保存，限制读取轮数。在 4,096 和 272,000 输入窗口下核对附件、规则、历史原文和省略提示，历史损坏时拒绝续接 |
| `ResumeEvidence` | 连续读取 8 个位置后中断，替换同名文件再载入会话。核对 SDK 请求中的早期原文、未完成草稿、更正、过期提示和新读取结果 |
| `RestartAfterWrite` | 子进程在写入后退出，重启后仍区分待核实和未执行，原操作没有重放 |
| `CompleteCall` | 合并分片，仅读一次指定行，按原 ID 返回 |
| `InterruptedCall` | 参数中间、参数完整后、工具项结束后断流，均执行零次 |
| [RejectedBatchSummary](../tests/Formlight.Agent.Checks/ReliabilityChecks.cs) | 核对续接、独立总结、压缩和下一轮请求正文。拒绝批次仍有错误提示，跳过的 Bash 与补丁参数只保留在本机回执中 |
| [CorrectOutputId、RepeatedRejection、RejectedUsage](../tests/Formlight.Agent.Checks/ReliabilityChecks.cs) | 原批次写入零次，纠正 ID 后补读原快照，重复错误提前总结，拒绝响应仍按请求计量 |
| `HistoryPages` | 128、129、160 个历史页进入独立总结和压缩。对照实际发送的页和已交付差异范围，4,096 token 窗口优先保留早期失败并标注缺口 |
| `FinishAtBoundary`、`LateSteering`、`StreamDrain` | 等待首事件、仅收到模型进展、完成后无 EOF、工具执行中收尾、中途更正和收尾时停止分派旧调用，核对取消原因及用量 |
| `InvalidBatch` | 拒绝重复 ID、未知工具、无效参数和异常事件顺序，合法前缀也不执行 |
| `CancelledCall` | 用信号触发取消，逐项保留已完成、已取消、已跳过三种结果 |
| `MixedBatch` | 缺失文件或 I/O 异常不会遮住同批其他结果 |
| `RequestLimit` | 允许不同响应复用同一调用 ID，核心循环拒绝派发预留总结请求中的工具调用 |
| `CliExamples` | 核对示例输出、错误参数和取消退出码 |
| `ResponsesRoundTrip` | 对照录制与普通续接的 SDK 输入项和逐项计数，覆盖私有续接与工具回包。另核对脱敏片段、动态预算和共同前缀长度。回放交错参数并交换成功与失败回执，确认能识别状态错配 |
| `RecordAndReplay` | 检查按轮开启、带历史的请求、断流、敏感字段隐藏、离线回放及只删除录制，确认请求数不变 |
| `RequestMeasurements` | 核对各次输入估算、服务端用量、请求设置与回报的差异 |
| `ChangedDiffIsEvidence` | 预演删除后外部又改了文件。断言文件仍在，冲突送达模型，未生成差异相同的标记 |
| `LargePatchSummary` | 输入上限 4,096 token，最终总结省略大型补丁参数正文。本机仍保留原补丁和预演差异 |
| [`RecoverLog`](../tests/Formlight.Agent.Checks/OutputChecks.cs) | 编译错误在第 20,000 个字符之后。核对首批脱敏诊断片段，再按行补读原文，拒绝跨轮和跨工作区引用 |
| `SearchPages` | 搜索命中超过条数和输入预算时，两种截断标记同时保留，折叠组提示结果不完整。替换源文件后仍能补读原有命中 |
| [WebLookup、WebBoundaries](../tests/Formlight.Agent.Checks/WebChecks.cs) | 模拟独立对话与联网凭据。核对完整链接和嵌套网址、搜索摘要裁剪、长页补读、网页内指令、来源、复用时的编号与截断、计费、关闭与离线回放。覆盖无匹配、限流、超时、取消和额度耗尽 |
| `ReadCoverage` | 短结果把余量让给长文件。跨请求复用重叠的完整行，同路径内容变化后发送新结果，原始记录保持完整 |
| `PageLimits` | 同批查询和验证按权重分配预算。文件被替换后仍按游标读取原快照，已发送的整页只引用原范围，换页长读取已有范围仍算重复，拒绝落在代理对中间的偏移。检查本机采集上限 |
| `PartialPreview` | 44 个文件的变更列表和差异分别分页。提交版本核对通过，同批补读没有计入提交前的可见范围 |
| `PatchHistory` | 对照预演后读六次再提交、提交并验证失败后再读六次。压缩后核对八文件补丁的末项长路径和退出码 17 |
| [`Manual`](../tests/Formlight.Agent.Checks/CompactionChecks.cs) | 连续两次带重点的 `/compact`，核对模型请求无工具、摘要覆盖、用量、离线回放、重启和原件字节。在 4,096 token 窗口对照摘要输入与历史缺口提示 |
| `ModelHistory` | 两个工作区、同目录不同对话、先压缩后排除、跨轮检索与分段读取、再次压缩和分叉。检查实际 SDK 请求、过期选择、远程范围和本机原文 |
| [`PlanLifecycle`、`PlanRejectsWrites`、`PlanRecovery`、`PlanInterruptedAfterWrite`](../tests/Formlight.Agent.Checks/PlanChecks.cs) | 实际 SDK 工具定义、未确认与过期确认、CLI 目标查询、稳定步骤、阻塞原因、未验证状态、目录与分支隔离、预算预留、确认写入后取消和重启恢复 |
| `Automatic` | 用相同历史对照 4,096 和 16,000 输入上限，在压缩期间追加更正，核对固定消息和下一次实际请求 |
| `RebuildEvidence` | 对同一组文件和退出码 17，比较自然回答、末次总结、缩短旧文件或搜索回执、自动压缩和带重点的手动压缩。核对两份文件的中段原文、最新更正、调用配对和待办事项 |
| `Interruptions`、`Overflow` | 取消、断流和摘要中的工具调用都不会覆盖上次摘要。重新估算仍超限时不向服务发送超限请求 |
| `RetainedBatch` | 本轮预演后连续读取六个结果，再压缩和提交。六次调用与回执完整配对，预演仍由原工具实例核对 |
| `FinalRequestIsAnswerOnly` | 最后一次请求只做总结，拒绝额外调用和已知的纯文本调用标记 |
| `ResponsesBounds` | 大文本、超预算请求和续接项的本地估算、取消信号与 HTTPS 端点 |
| `ResponsesStopBeforeDispatch` | 截断、错误、流与完整响应不一致时不启动工具，HTTP 429 默认不重试 |
| `RateLimit` | 模拟 HTTP 429，推进手动时钟，核对等待上限、取消、预留总结、二次限流、缺报用量、请求与回执配对及两次更正的送达 |
| `IncompleteAnswer` | 区分缺少结束事件、服务报告失败和提前结束，保留允许显示的正文、原因和已知用量，不分派工具 |
| [`AsideIsolation`、`BranchAndQuote`、`ManageAndSearch`、`ExportSafety`、`ExplicitMemory`、`ProjectMemoryLifecycle`、`ConversationCli`](../tests/Formlight.Agent.Checks/ConversationFeatureChecks.cs) | 同步检查主线请求、队列、费用与历史，分叉时剔除预演编号，验证同对话与工具回执引用（LF 规范化、emoji UTF-16 边界、4096 上限与删除失效）、重命名/固定/归档/恢复与并发版本冲突、中文路径与同名对话的分页可取消检索及按需读原文、Markdown/JSONL 安全导出、项目记忆编辑/停用/来源排除/诊断跳转、本地候选提取与去重/冲突/敏感标记、只读审查零产出、独立读写开关、相关性排序、文件/分支变化复核与持久偏好区分、同名目录隔离及 CLI 命令 |
| [`FailedAdmission`、`FailedPublication`、`ReadCheckpoints`、`IsolatedNotes`、`LatestConstraint`](../tests/Formlight.Agent.Checks/RecoveryChecks.cs) | 首轮和续接初始化失败后能重试，排队后继在首次请求前失败可恢复且不会重放，序列化、文件替换和分叉失败后的原件与临时文件，只读回执落盘，隔离损坏、越界路径、非法哈希或来源不符的记忆，512 字符下手动和自动压缩保留更正 |
| [SourceBoundaries、AttachmentAdmission、AttachmentRequests、AttachmentCompaction](../tests/Formlight.Agent.Checks/AttachmentChecks.cs) | 中文与空格路径、重名筛选、越界、文件替换和错误工作区，图片大小与模型能力，Web 和 CLI 的实际 SDK 请求、压缩、录制与跨轮隔离 |
| `Markdown` | 每个前缀均可渲染，原始 HTML、图片和危险链接不能成为活动内容 |
| `SharedCatalog` | 在两个提供方之间切换，核对加密推理项、调用 ID、凭据轮换与默认项 |
| `LoopbackEndpoints` | 核对回环 HTTP（`127.0.0.1`、`[::1]`、`localhost`）、非固定截取标签、独立占位 Key、拒绝近似域名/局域网明文/凭据/查询/片段/重定向、绕过 `HTTP_PROXY` 及拒绝污染解析 |

以下两个示例在内存里运行，可用来对照工具失败和整轮完成。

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

P2.6 的 `QuestionLifecycle`、`QuestionAndQueue`、`JobContinuation`、`QuestionAndJobOrder` 和 `JobEventActiveAndBudget` 纳入 history 组。模拟模型的真实 SDK 请求覆盖阻塞边界、重复答复、重启后显式续接、队列版本冲突、作业完成和回答的两种顺序、同一活动写入者与自动续接预算边界。浏览器脚本额外检查双标签页编辑冲突、等待状态刷新和答复同步。

P2.7 的 `RestoreRecordedPatch` 与 `DiagnosticNavigation` 纳入 web 组。前者通过真实 Responses 工具调用写入四种文件操作，再验证完整反向预览、外部改写冲突、活动租约、重复确认、原文件字节及对话不变；后者构建临时 .NET 项目，解析实际 CS0103 日志并读取原源码，核对 Clang/CMake 格式及越界、私有和不存在路径，再修复并重新构建。浏览器 `workbench` 场景覆盖按需浏览、诊断位置、逐轮差异和双标签页恢复。

## 对照编辑预算

在 Windows 或 Linux 上运行[预算评估](../tests/Formlight.Agent.Checks/Integration/BudgetEvaluation.cs)。它也随 `--local` 运行，两者选一个即可。模型端点使用预设的 Responses 事件，SDK、工作区、补丁和 Bash 都在本机实际运行，无需模型密钥。

```sh
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --evaluate
```

每个样本从同一份 `status.txt` 开始。固定动作依次为预演、提交、用 Bash 检查内容、回答。表中 `requests` 统计模拟端点实际收到的请求，`written` 根据磁盘内容判断，`verified` 还要求验证命令退出码为零。

| 编辑上限 | 实际请求 | 已写入 | 已验证 |
| --- | --- | --- | --- |
| 2 | 2 | 否 | 否 |
| 3 | 3 | 是 | 否 |
| 4、6、8、12、24、32、48 | 4 | 是 | 是 |

分段审查回放每次只取一段，第二次故意使用错误行号。模拟端点用实际收到的内容生成覆盖数和下一处行号，检查程序另从工具执行记录核对报告、调用顺序和请求次数。18 段任务在上限 6 次时取得 4 段，上限 24 和 32 次时均在第 20 次回答。30 段任务的预期如下。

| 上限 | 实际请求 | 取到的段数 | 待核对 | 收尾 |
| --- | --- | --- | --- | --- |
| 6 | 6 | 4 | 26 | 末次总结，从第 5 段继续 |
| 24 | 24 | 22 | 8 | 末次总结，从第 23 段继续 |
| 48 | 32 | 30 | 0 | 提前回答 |

用量来自模拟端点，仅用于验证计量。固定的回放任务检验预算边界，真实审查质量还需人工核对。

Web 另在首次请求途中修改配置，验证正在运行的编辑仍以 9 次为限，下轮问答采用新上限 4 次。随后更改原文件并发送「继续」，核对新证据、最新轮次、旧提交被拒绝。浏览器另用两个标签页验证审查续接只发送一次，保留另一页的过期草稿。这些数字只用于复现预算边界。评估真实任务还应固定仓库快照、模型、问题和验收命令，另行记录实际通过率与费用。

同一命令还会运行两项验证。

- [RepairAsync](../tests/Formlight.Agent.Checks/Integration/EditingChecks.cs) 在临时 .NET 项目编译出 `CS0103`，检查下一次请求包含诊断和修复提示。预演并提交修复后，原检查变成待验证。重跑同一条构建命令，核对源文件、退出码和 `Sample.dll`。
- [FailedChecksAsync](../tests/Formlight.Agent.Checks/Integration/ProgressChecks.cs) 用一条返回 `17` 的验证命令和一次成功的目录查询，检查查询成功后失败记录仍在。重复相同失败后第 5 次请求只做总结，原上限为 12 次。这一轮回答正常完成，验证失败数仍为 1。

## 在两个真实工作区回放

在 Linux x64 的 Bash 或 Windows x64 的 Git Bash 中运行。需要 Git、Bash 和 .NET 11 SDK，Linux 还需要 `setsid`。

```sh
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --local
```

[本机检查](../tests/Formlight.Agent.Checks/Integration/LocalChecks.cs)直接调用执行库。另可用 `--folio PATH` 对 Folio `29e4651` 的快照做确定性回放。它对照 Bash 和 `search_text` 的注册行，区分常规与非 Windows 链接路径的中断阶段，再用 `read_file` 核对用户文件受到保护的断言。这项检查使用预设回答，不评估模型的判断能力。

[CI](../.github/workflows/ci.yml) 按提交固定 MiniMcp 和 Execution。[联调脚本](../eng/check-minimcp.sh) 从同级的 MiniMcp 源码构建 CLI，产物放在 Agent 的 `artifacts/` 下。已有检出时核对版本，跳过克隆。

```sh
git clone --branch v2.4.2 --depth 1 https://github.com/Rukkhadevata123/formlight-minimcp.git ../formlight-minimcp
bash eng/check-minimcp.sh
```

[本机与 MiniMcp 共用的样例](../tests/Formlight.Agent.Checks/Integration/WorkspaceChecks.cs)核对中文和空格路径、相对目录、glob、正则上下文、字面无命中、跳过与返回上限、取消和按行预览。

也可以直接指定 [MiniMcp 2.4.2](https://github.com/Rukkhadevata123/formlight-minimcp/releases/tag/v2.4.2) 发布包中的 DLL，跳过源码构建。自包含版用 `app/minimcp.dll`，框架依赖版用 `cli/minimcp.dll`。

```sh
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --minimcp /path/to/cli/minimcp.dll
```

新版检查要求预演返回版本，覆盖带版本正常写入、过期删除被拒、重新预演成功、提交后丢失回包仍标为 `Uncertain`。如需对照 [2.1.0](https://github.com/Rukkhadevata123/formlight-minimcp/releases/tag/v2.1.0)，用 `--minimcp-legacy /path/to/old/cli/minimcp.dll` 单独验证旧宿主的读取、Bash、预演和拒绝提交。旧版不能通过新版的验收。

[集成检查](../tests/Formlight.Agent.Checks/Integration/MiniMcpChecks.cs)启动独立的本机服务，临时生成凭据、回环端口、恢复目录和两个带中文路径的项目，结束后移除测试目录。它不读取日用配置。Bash 仍以当前系统账号运行，临时目录只用于隔离测试数据。

- [宿主](../src/Formlight.Agent.MiniMcp/MiniMcpClient.cs)在同一个 MCP 客户端上核对工作区和 Git 状态，为不同对话分别开会话。[工具](../src/Formlight.Agent.Tools/WorkspaceTools.cs)按本轮模式绑定到宿主选择的会话。项目、工作区和会话标识由适配器填写。
- [指令与技能](../tests/Formlight.Agent.Checks/GuidanceChecks.cs)对本机和 MiniMcp 运行同一组模拟模型请求，核对项目规则、同名覆盖、技能正文及资料的按需读取、全局技能来源和凭据过滤。
- [工作区回放](../tests/Formlight.Agent.Checks/Integration/WorkspaceChecks.cs)交错读取同名文件，核对范围、换行、失败原因和调用 ID。Bash 返回 `Completed` 时仍须检查 `exitCode`，超时则保留已有输出和清理状态。
- 取消执行中的请求会关闭该工作会话，等待排队或运行中的操作收尾。下一次任务由宿主新开会话。关闭回包丢失时，原命令的结果仍可单独核实。
- 测试让命令向文件追加一次内容，再模拟回包丢失。Agent 将结果标为 `Uncertain`，跳过后续调用并中断本轮。测试检查文件只写入一次。认证失败或读取目标不符也会停止本轮。
- [补丁对照](../tests/Formlight.Agent.Checks/PatchChecks.cs)在测试目录中比较预演、写入、冲突、文件字节与测试输出。[编辑检查](../tests/Formlight.Agent.Checks/Integration/EditingChecks.cs)让两个临时 .NET 项目分别编译，核对产物、修改记录、取消和重新绑定。
- `LargePatchBuildAsync` 在输入上限 12,000 token 下预演三文件补丁，先取中间文件的第二区块，再补齐缺口。核对重叠区间只统计一次，完成提交、源文件读回、实际编译和独立总结。相同的 20,000 字符 Bash 输出分别验证本机补全和 MiniMcp 截断。

## 后台构建

[编译关卡](../tests/Formlight.Agent.Checks/Integration/JobChecks.cs)在 `CoreCompile` 等待期间发起一次临时追问并取消另一次，同时从已完成的轮次分叉。核对原任务继续运行且最终产物可下载，新分支查不到原任务。

```sh
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --jobs
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --long-build
```

[常规构建](../tests/Formlight.Agent.Checks/Integration/JobChecks.cs) 使用真实的临时 .NET 项目，核对不同目录独立运行、同一目录排队和取消、同一任务只启动一次、重启后仍能读取原 DLL。[故障检查](../tests/Formlight.Agent.Checks/Integration/JobFailureChecks.cs) 验证接收回包丢失、进程退出、日志截断和凭据过滤。`--long-build` 单独让构建等待超过 3 分钟，验证前台轮次结束后后台构建仍能继续。日常 CI 只运行 `--jobs`。

## 专业工具报告

```sh
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --geometry
```

[几何检查](../tests/Formlight.Agent.Checks/Integration/GeometryChecks.cs) 在 CLI 和 Web 中读取同一份 [OCCT 与 Slang 对照数据](../tests/Formlight.Agent.Checks/Fixtures/nurbs-grid.json)，核对单位、误差最大值、采样位置和折痕处的法向数量。默认使用保存的实机数据和脚本化回答，不需要 GPU，也不能据此评价真实模型的数值分析能力。

![Web 回放固定报告的结果](images/geometry.png)

可选的 `--geometry BUILD_DIR` 需要另行准备 Windows 探针 `nurbs_grid_check.exe`、运行所需的 DLL 和 `shaders/nurbs_grid.comp.spv`，并使用支持该探针的 Vulkan 设备。参数指向包含这些文件的构建目录。探针本身不随本仓库提供。

## 浏览器验收

完成 Release 构建后在仓库根目录运行。[HTTP 检查](../eng/browser/http.ps1)只需要 PowerShell 7，在 Linux CI 和 Windows 上检查来源限制、防伪令牌和旧 Cookie 清理。浏览器流程还需要 Windows 和 Chrome。脚本使用临时浏览器配置、工作目录与模拟模型，检查登录、凭据遮蔽、CLI 读取、跨页更正、取消、重连、输出预算、未完成回答和删除确认。可加 `-Screenshots artifacts/screens` 保存截图。

```powershell
pwsh -NoProfile -File ./eng/check-browser.ps1 -Suite Http
pwsh -NoProfile -File ./eng/check-browser.ps1 -Suite Review
pwsh -NoProfile -File ./eng/check-browser.ps1
```

按需选择一条命令。`Review` 运行 HTTP 检查、登录和 Git 审查流程。默认执行[全部场景](../eng/browser)，各场景共用一组临时目录和标签页，输出当前场景及耗时。

[浏览器脚本](../eng/check-browser.ps1)从未登记目录的 Web 开始，覆盖同名目录切换、独立草稿、构建期间另开对话、两页重连后的日志与产物。脚本还检查桌面与窄屏下的几何报告、补丁差异、单轮思考设置和新对话的默认选择。审查样例从空差异开始，用真实 Bash 修改临时仓库，再检查变更面板、范围选择、报告位置、刷新和 360 像素布局。切换对话后应保留相对分支 `main`，发送后提示没有差异。改选未提交范围，排队后取消，再恢复消息并发送。模拟端点核对实际请求包含读取工具，且未开放 Bash 和写入工具。截图可能含临时目录、用户名和命令，分享前先逐张核对。

测试结束时通过 DevTools 的 `Browser.close` 关闭本次 Chrome，在独立临时目录创建 `stop-host` 通知 Web 测试宿主退出。脚本分别等待两个进程退出，超时才尝试终止测试进程树。需要强制结束进程时，脚本会报告清理失败。若场景本身已经失败，脚本仍会保留原始错误，另列清理结果。

[请求回放](../tests/Formlight.Agent.Checks/ResponsesChecks.cs)覆盖 SDK 请求参数与回报不同、公开摘要、私有续接项、缓存、缺失用量和中断。浏览器回放还覆盖菜单定位、弹窗关闭动画、字段排序、保存后重载以及窄屏下的请求明细。

排查计划额度、压缩和源码浏览问题时，可在 Release 构建后运行以下检查。

```sh
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --check TurnOwnership PlanAdmissionFailure CompactionDelivery RoleRouting ScopedRulesAndCommands RetryClassification SourceBrowserCoordination
pwsh -NoProfile -File ./eng/check-browser.ps1 -Screenshots artifacts/screens
```

第一条检查初始化失败后的额度归还、撤销后拒绝启动、压缩前后的问题与作业送达、独立摘要的请求上限、规则和技能、重试分类及源码预览竞态。第二条运行完整浏览器流程。[工作台场景](../eng/browser/workbench.ps1)核对目录对齐、键盘焦点、窄屏返回和诊断跳转。[个性化场景](../eng/browser/personalization.ps1)等待普通角色保存后出现思考等级选择器，再检查命令预览、展开文本及规则和技能的实际发送内容。

浏览器还在 Bash 执行时发送临时追问，核对费用和主线状态。在窄屏中保存两种范围的记忆，检查另一标签页的列表同步与过期删除确认。从选中轮次分叉后，切换引用来源并连续重选 `guide.txt:1`，确认预览和发送的都是这 11 个字符。

附件用例把目标文件放在首批 200 个候选之后，连续输入不同关键词，在重名文件中选择带空格的中文路径和行号。浏览器核对 `search_text` 命中位置，检查选中文字、超大图片提示、粘贴和拖入、切换模型以及窄屏下的源码跳转。模拟端点检查实际图片项和引用范围。

[联网场景](../eng/browser/web.ps1)用模拟服务检查单轮授权、来源链接、正文读取标记、独立费用和窄屏布局。CI 不使用真实凭据。手工验收只使用公开关键词和文档，分别核对搜索摘要、正文出处和服务商账单。

[整理与检索场景](../eng/browser/organize.ps1)在 14 轮长对话和同名对话上验证双标签页并发改名冲突与同步、固定分组和刷新持久化、中文路径与 emoji 工具结果的全文检索与按需读原文、跨 12 轮分页跳转并展开目标工具回执、同对话单条工具回执引用、删除后撤销检索入口并拒绝旧预览重新读取且使另一标签页未发送引用失效、导出前范围与敏感信息提示、Markdown/JSONL 实测下载与隐私字段排除、归档/恢复、360 像素窄屏布局以及未登录 `/export` 重定向和删除后 404。

撤回用例把四个字和两个换行接到 8,190 个字符的草稿后，核对超限提示、禁用发送和删减后恢复。代码框用例在桌面和手机上比较代码框与输入框的左右边缘，检查截断后的 C++、C# 高亮、未知语言、框内横向滚动、明暗配色以及复制原文。截图时会将正文中的临时测试目录替换为示例路径。

## 发布包验收

在 Windows x64 或 Linux x64 上使用 PowerShell 7.3 及以上版本。首次打包从仓库根目录运行 `pwsh -NoProfile -File eng/package.ps1`。再次打包时用 `-OutputDirectory` 指定新目录。使用 `-CheckDirectory` 指向已解压的发布包根目录，可以跳过构建，仅验收安装结果。

[打包脚本](../eng/package.ps1)核对 Web 与 CLI 的同名文件，合并运行时，解压后检查版本、离线回放、空配置登录和静态资源。主分支 CI 上传通过验收的包。发布时先确认该提交在两个平台都通过，再推送匹配 `Directory.Build.props` 版本号的标签（例如 `v0.2.0`）。标签工作流重新验证并发布两份自包含包和 `SHA256SUMS`。

## 何时需要真实模型

只有在判断引用是否准确、模型会不会重复调用工具、某个服务能否处理流式工具或费用是否合理时才需要真实请求。使用允许发送的项目副本，固定模型、问题、请求预算和预期答案，分别记录返回内容、用量和实际工作区改动。测试外部客户端的授权和页面交互时再做人工联调。
