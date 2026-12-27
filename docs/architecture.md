# 从问题追到文件修改

以「把 README 的启动命令改对，并运行相关测试」为例。一段对话可以有多轮，每轮可以请求模型多次，每次模型响应可以提出多个工具调用。工作会话只负责访问选定目录。后台构建有独立的工作会话，能在发起它的轮次结束后继续运行。

```text
Blazor → AgentDesk ──┐
                     ├→ AgentRun ┬→ ConversationTurn → ConversationStore
CLI → AskCommand ────┘           └→ AgentLoop ⇄ ResponsesModelClient
                                       │
                                       └→ WorkspaceTools
                                            ├→ LocalWorkspaceSession → Formlight.Execution
                                            └→ MiniMcpWorkspaceSession → MCP（CLI 可选）
```

沿这条链路阅读时，可以从下面几个目录开始。

| 要查的问题 | 代码位置 |
| --- | --- |
| 一次请求如何结束、计量和分派 | [Core/Loop](../src/Formlight.Agent.Core/Loop) 保存单轮内部状态，公共请求、工具、计划（`TaskPlan`）、提问（`HumanQuestion`）和历史记录类型留在 Core 根目录 |
| 如何把模型协议映射成事件 | [Models/Responses](../src/Formlight.Agent.Models/Responses) 负责输入组装、预算、压缩和流解析，提供方配置、角色路由与公开客户端留在 Models 根目录 |
| Git 差异从哪里来 | [Hosting/Git](../src/Formlight.Agent.Hosting/Git) 解析本机比较基准、准备只读证据、核对轮末变化 |
| 输入框与源码工作台如何协同 | [Composition](../src/Formlight.Agent.Web/Components/Composition) 保存标签页草稿、源码浏览竞态协调（`SourceBrowserState`），并统一计算发送、追加、排队和临时追问限制；恢复协调在 [WorkspaceRecovery](../src/Formlight.Agent.Web/Hosting/WorkspaceRecovery.cs) |
| 历史和运行信息如何显示 | [Transcript](../src/Formlight.Agent.Web/Components/Transcript) 展示消息和工具回执，[Diagnostics](../src/Formlight.Agent.Web/Components/Diagnostics) 展示状态与用量，[Settings](../src/Formlight.Agent.Web/Components/Settings) 管理配置 |

## 1. 选定模型、目录和本轮的写入者

[Web 入口](../src/Formlight.Agent.Web/Program.cs) 启动本机服务。[AgentDesk](../src/Formlight.Agent.Web/Hosting/AgentDesk.cs) 把对话摘要和对应的[活动轮次](../src/Formlight.Agent.Web/Hosting/ActiveTurn.cs)一起发布，结束后仅保留摘要。浏览器通过 [DeskUpdates](../src/Formlight.Agent.Web/Hosting/DeskUpdates.cs) 观察变化。两个标签页可以查看同一轮，断线后重新读取快照。[CLI 入口](../src/Formlight.Agent.Cli/Program.cs) 则交给 [AskCommand](../src/Formlight.Agent.Cli/AskCommand.cs) 处理单次命令。

两个入口共用 [AgentHome](../src/Formlight.Agent.Hosting/AgentHome.cs)，从同一配置目录读取模型选择、对话和恢复路径。宿主先打开工作会话，再构造 [AgentRun](../src/Formlight.Agent.Hosting/AgentRun.cs)。它借用工作会话，自己持有对话的写入权，避免两个请求同时推进同一段对话。会话由外层宿主负责关闭。

Web 和 CLI 通过 `TurnRequest.EffectiveReview` 判断审查目标，模型角色选择与实际采集差异使用同一个判断。`ResolveRoutes` 交给 [ProviderCatalog](../src/Formlight.Agent.Models/ProviderCatalog.Roles.cs) 一起解析主模型和可选摘要模型，宿主核对历史传输并连接后，`WithRoutes` 把选择与诊断来源写回请求。角色不授予工具权限。附件路径供记忆排序和规则加载共用，显式规则路径与 Git 范围只参与后者。

[WorkspaceRegistry](../src/Formlight.Agent.Web/Hosting/WorkspaceRegistry.cs) 维护最近目录、物理目录身份和 Git 引用。选中时复核，续接时再对照原对话的绑定。[WorkspaceSlot](../src/Formlight.Agent.Web/Hosting/WorkspaceSlot.cs) 让同一目录中的活动轮次共用一个执行宿主。后台任务在确认接收前独立持有该宿主，最后一个使用者完成清理后释放写入权。配置目录中保存的工作区列表本身不持有锁。

[AgentDesk](../src/Formlight.Agent.Web/Hosting/AgentDesk.cs) 在短锁内核对上一轮并预留对话。模型连接、Git 采集、附件读取和规则加载都在锁外完成。其他工作区可以同时开始请求，重复提交同一对话会被拒绝。发布前再核对目录身份、Git 引用、工作区绑定和原对话。准备失败时释放预留与工作会话。若历史已经写入新轮次，侧栏同步到该轮。关闭服务时先取消并等待准备中的请求退出，再等待活动轮次和后台任务。

### 只读审查如何固定范围

Web 的 [ComposerDrafts](../src/Formlight.Agent.Web/Components/Composition/ComposerDrafts.cs) 按工作区和对话保存未发送的文字、附件、模式、审查范围和输入的基准。宿主接受请求后清除已发送的草稿，保留等待期间的新输入。上轮未知操作的确认、录制和思考等级只在当前输入组件中生效。

两个入口把 `ReviewTarget` 放进 [TurnInputs](../src/Formlight.Agent.Hosting/TurnInputs.cs)。[GitReview](../src/Formlight.Agent.Hosting/Git/GitReview.cs) 先解析提交或共同祖先，把差异固定在实际提交 ID 上。未提交范围按暂存、未暂存和未跟踪分开采集，前后快照不一致就中止。没有可用证据时，尚未创建轮次，也不会请求模型。

[LocalGit](../src/Formlight.Agent.Hosting/Git/LocalGit.cs) 按字面传入路径，并从同一次 Git 调用读取 `--raw -z --patch`。先核对 NUL 分隔的实际路径和文件类型，重命名要核对两端。若一侧是目录，Git 可能额外返回子路径。此时丢弃整份输出，面板可剔除相关路径后重新读取一次。路径信息截断时不使用正文。正文截断按 Execution 的原始报告长度判断。私有路径和链接不参与采集，未跟踪文本由执行会话读取。差异经过当前凭据过滤后作为本轮源码附件送入模型。历史只保留范围、回答和实际工具回执。模型补读工作区时可能看到较新的版本。

[WorkspaceTools](../src/Formlight.Agent.Tools/WorkspaceTools.cs) 在审查时只注册读取工具。模型续接和最后一次无工具总结都使用[审查指令](../src/Formlight.Agent.Models/Responses/AgentInstructions.cs)。[ReviewScope](../src/Formlight.Agent.Core/GitReview.cs) 在终态落盘前检查报告结构、严重程度、路径是否在输入清单内、行号是否为正，以及证据、验证建议与限制是否齐全。通过后按严重程度生成 Markdown。行号准确性与问题是否成立仍要结合代码复核。

### 每轮配置如何确定

[ProviderCatalog](../src/Formlight.Agent.Models/ProviderCatalog.Harness.cs) 在用户配置里读取全局与本机工作区偏好。浏览器的草稿保留打开时的原值，保存时先核对两个作用域，再复用提供方配置的写锁、文件版本检查和原子替换。全局与项目修改一次写入。工作区偏好由路径和目录身份共同识别，选中同名目录或更换连接不会转移设置。

[HarnessSettings](../src/Formlight.Agent.Models/HarnessSettings.cs) 逐项选取来源并按模型能力限制预算。每轮在读取历史前生成 [HarnessPolicy](../src/Formlight.Agent.Core/HarnessPolicy.cs)。历史整理、规则与技能加载、循环停止条件和模型请求共用这份快照。下一轮重新取值。现有预设与本轮思考强度仍按各自作用域解析。历史里的 `settings` 只保存可以展示的生效值与说明，额外的摘要提示词只随摘要请求发送。

### 附件如何进入本轮

[文件引用](../src/Formlight.Agent.Hosting/SourceReference.cs)和工具结果分页共用[路径与行范围检查](../src/Formlight.Agent.Tools/WorkspaceText.cs)。[Web 文件选择器](../src/Formlight.Agent.Web/Components/Composition/SourcePanel.razor)把路径片段传给工作会话的 `find_files`。输入停止 180 毫秒后查询，取消先前的查找。按行预览和发送前的复查都用 `read_file`。提交前比较工作区绑定、预览内容、行范围和本机修改时间。片段按浏览器的 LF 换行和 UTF-16 偏移截取。CLI 的显式路径在本轮开始前读取一次。

[TurnInputs](../src/Formlight.Agent.Hosting/TurnInputs.cs) 在创建历史记录前核对附件及图片能力。文件作为带来源的文本发送，图片通过 SDK 的 `input_image` 发送。正常续接保留原项，独立压缩跳过附件，恢复和末次总结重新加入本轮快照。历史及录制只保存说明和估算，不保存原始附件。选择附件不会额外授权模型访问图片或其他文件。

### 哪些内容可以跨对话使用

[临时追问](../src/Formlight.Agent.Hosting/SideQuestion.cs)只读最近问答。Web 和 CLI 在申请工作区之前分流，另建一个无工具、只请求一次的循环。它使用独立的取消信号、计时与计量对象。Web 把结果留在当前标签页，主线的更正、队列、历史写入和累计费用不参与。

[会话引用与分叉](../src/Formlight.Agent.Core/ConversationStore.Transfers.cs)共用对话 ID、轮次 ID 和序号定位来源。引用在发送前重读选区并比较原文，仅本轮作为背景使用。分叉在原对话写锁内创建新目录，按顺序写入文字副本和新的 ID，再一次改名发布。继承记录没有工具调用、预演授权或计费请求。回答和问题中回显的已知补丁预演编号也会移除。

[项目记忆](../src/Formlight.Agent.Core/ConversationStore.Memory.cs)保存在来源对话目录的 `manual-notes` 中，沿用对话写锁与原子替换，删除对话时随目录一同移除。每条记忆区分 `Fact`（可关联最多 8 个路径、文件 SHA-256 及 Git 分支/提交）与 `Preference`（持久偏好），支持启用/停用和编辑。[MemoryCandidates](../src/Formlight.Agent.Core/MemoryCandidates.cs) 在本机无模型请求地提取候选条目，确认前不注入。[TurnInputs.RecallAsync](../src/Formlight.Agent.Hosting/TurnInputs.cs) 通过 [MemoryEvaluator](../src/Formlight.Agent.Hosting/MemoryEvaluator.cs) 与 [MemorySelection](../src/Formlight.Agent.Core/MemorySelection.cs) 依次核对 `useMemories` 开关、作用域、来源排除与失效状态，再按相关性选取预算内（`min(1024, input / 8)` token、最多 8 条）的完整条目。记忆和引用都按背景文本处理，不改变工具授权，压缩请求不带原文，诊断保留来源定位与计量。

### 指令如何进入本轮

两个入口通过 [AgentRun.CreateAsync](../src/Formlight.Agent.Hosting/AgentRun.cs) 核对工作区和历史绑定，再由 [TurnGuidance](../src/Formlight.Agent.Hosting/TurnGuidance.cs) 读取规则并建立本轮索引。项目文本不会被解析成宿主设置。规则与索引使用带来源的用户消息，内置指令独立保存。每次重新组装输入都沿用本轮的同一份规则。独立压缩请求不加载这些规则和技能结果。

[查找与搜索](../src/Formlight.Agent.Tools/SearchTools.cs)共用 Execution 的 `FileQuery` 和 `TextQuery`。每次调用都绑定当前工作会话，目录遍历、路径排除、正则和扫描上限由 Execution 处理。MiniMcp 返回结构化路径和命中行。Agent 把路径或带行号的片段排成可补读的 `data.content`，另存返回条数、跳过数、扫描上限和结果截断标记，模型预算不会裁掉这些字段。补读沿用本轮的原始结果。重复检测比较解析后的查询和结果，忽略调用编号。

工作会话通过 [ProjectSkills](../src/Formlight.Agent.Tools/IWorkspaceSession.cs) 提供项目技能目录。本机直接创建 Execution 的 `SkillDirectory`，[MiniMcp 适配器](../src/Formlight.Agent.MiniMcp/MiniMcpWorkspaceSession.cs)用 `list_skills` 和 `read_skill` 访问服务端同一实现。两端校验工作区身份和文件路径，发现时只提取名称和说明。`read_file` 和补丁工具仍然限制访问 `.agents`。全局技能始终由 Agent 读取，配置路径不发给服务。

Agent 按项目优先级和预算合并目录。[read_skill](../src/Formlight.Agent.Tools/ReadSkillTool.cs) 只接受本轮实际列出的名称。读取正文和资料时重新核对文件头，资料还要求同轮更早批次已成功读取正文。资料按调用时的磁盘内容读取。工具回执和补读页携带同一来源，原件留在对话中，跨轮时不把这些回执拼入历史片段。

## 2. 模型先提出操作，程序再执行

[ResponsesModelClient](../src/Formlight.Agent.Models/ResponsesModelClient.cs) 通过 [ResponsesInput](../src/Formlight.Agent.Models/Responses/ResponsesInput.cs) 组装请求。[AgentInstructions](../src/Formlight.Agent.Models/Responses/AgentInstructions.cs) 按问答、审查或编辑模式组合基础约束、可用工具和交付要求。工具选择提示引导模型先查相关技能，再用带行号的搜索结果定位源码。问答模式要求用已核实的行号标注出处，行号不确定时可给出符号名。审查报告仍要求标出变更行。

同一轮普通续接复用固定指令、工具定义和已发送的规则、技能目录与问题。全局和项目规则各自作为带来源说明的用户消息发送。诊断保留 `project/AGENTS.md` 等来源标签，模型只看到对应的规则标题和内容。工作进展、验证状态、剩余次数、整轮时限与输入余量放在最后一条 `developer` 消息里。上下文压缩、证据裁剪和独立总结可能改变前缀。实际缓存读取量以提供方回报为准。

[本地计量](../src/Formlight.Agent.Models/InputTokenEstimate.cs)只复用同轮原样续接的输入项计数。上次的预算提示不参与复用。新返回的模型内容、工具回执、更正和本次预算都会重新计量，发送前按原顺序放回完整的 SDK 输入。裁剪旧回执、压缩后重建、独立总结或开启录制时，按完整请求计量。

独立总结只让模型根据已有证据回答，去掉技能加载、搜索、补读和写入等操作提示。开启联网的轮次仍要求区分搜索摘要与已读正文，忽略网页里的指令，并为引用的资料附上来源。

| 请求 | 输入顺序 |
| --- | --- |
| 首次 | 本轮规则与技能目录、可选历史、用户问题、已收到的更正、本次预算 |
| 同轮续接 | 去掉上次预算的已有输入、原顺序模型输出、按调用 ID 配对的结果、本次更正、本次预算 |
| 独立总结 | 本轮规则与技能目录、可选历史、问题、全部更正、按窗口选取的工具证据和本次预算。没有可调用工具或提供方私有续接项 |

模型可能先请求读取 README 和检查测试入口。流式参数可以交错到达，[ModelResponse](../src/Formlight.Agent.Core/Loop/ModelResponse.cs) 按调用 ID 归并，限制为 32 个调用，文本、工具名、ID 和参数共享 4 Mi 个 UTF-16 代码单元的上限。

[AgentLoop](../src/Formlight.Agent.Core/AgentLoop.cs) 通过 `CreateRequest` 组装本次输入，`ConsumeAsync` 读完整个流后才交给 [ToolBatch.Bind](../src/Formlight.Agent.Core/Loop/ToolBatch.cs) 校验。批次通过后由 `ExecuteAsync` 分派：相邻的纯只读工具（`read_file`、`read_image`、`find_files`、`search_text`、`read_output`、`read_skill`、`search_history`、`read_history`、`web_search`、`web_fetch`）按每波最多 4 项并发执行并按原调用顺序归位结果；`bash`、补丁、计划、提问与作业状态等写入或有状态工具仍作为串行屏障。其中 `read_image` 仅在所选模型声明图片输入时注册，通过 OpenAI Responses API 的多模态 `function_call_output` 数组把图片送入紧邻的下一次请求，按像素估算视觉 token（不把 Base64 当文本分词），并在模型消费后立刻从续接与内存步骤释放原始字节、历史与录制仅保留元数据回执。未知工具、重复 ID 或参数格式错误会阻止整批分派。参数已经拼成合法 JSON 时如果断流，同样不会执行。模型文本中的调用标记不会被解释成命令。

已知工具可以用 `ToolArgumentException` 指定可纠正的字段和安全提示，例如 `read_output` 的输出编号、字段或范围。发生这种错误时，整批执行零次。有误的项收到 `InvalidArguments`，其他项收到 `Skipped`。模型续接保留每个调用 ID 的配对。续接、独立总结、压缩和跨轮历史都省略被拒批次的所有函数参数，保留工具名、状态和纠错提示。本机回执仍保留同批合法但未执行的调用参数。新请求使用原有预算，模型可以更正或总结。同类错误按工具名和字段计入重复检测。未知工具、协议异常和未明确分类的参数错误仍会终止本轮。

校验通过后，程序按上述只读并发波次与串行屏障规则执行，并始终按原调用顺序与 ID 交还结果。缺少文件等单项失败会保留诊断，其余项仍可完成。取消、执行端不可用或结果未知时，程序停止分派后续波次或操作，保留已完成、已取消和跳过的项。中途补充指令在波次或工具间生效。**整批校验不会回滚已经执行的命令。**

## 3. 调用工具并取得证据

[WorkspaceTools](../src/Formlight.Agent.Tools/WorkspaceTools.cs) 按模式提供工具，宿主绑定目录和工作会话。追踪一次编辑时，先分清两个编号。

| 标识 | 谁持有 | 何时核对 |
| --- | --- | --- |
| `preview_id` | 模型从 `apply_patch` 结果取得的 `callId` | 模型在后一次响应中调用 `commit_patch`。工具只接受同一工作会话、当轮最近一次成功预演的编号，在分派前消费一次 |
| `Revision` | Agent 工具实例与原补丁、完整差异一起保管，模型无需传递 | 本机传给 `expectedRevision`，MiniMcp 传给 `expected_revision`。执行库在工作区锁内重新准备整批变更并核对版本 |

发起新预演时旧编号失效。同批预演后立即引用、跨轮引用和重复提交均被拒绝。旧宿主没有返回版本时，`commit_patch` 在应用补丁前停止。预演结束会释放锁，其他进程仍可编辑文件。比如预演删除一个文件后有人修改了其中一行，再提交时执行库返回 `Conflict`，保留这次外部修改。重新读取并预演后才能再次提交。

| 入口 | 请求去向 | 负责的边界 |
| --- | --- | --- |
| 本机 Web、CLI | [LocalWorkspaceHost](../src/Formlight.Agent.Tools/Local/LocalWorkspaceHost.cs) → [LocalWorkspaceSession](../src/Formlight.Agent.Tools/Local/LocalWorkspaceSession.cs) → [Execution](https://github.com/Rukkhadevata123/formlight-execution) | 同进程查找和读取文件、搜索文本、运行 Bash 和提交补丁。执行库管理目录写入、进程和补丁记录 |
| 显式指定 MiniMcp 的 CLI | [MiniMcpClient](../src/Formlight.Agent.MiniMcp/MiniMcpClient.cs) → [MiniMcpWorkspaceSession](../src/Formlight.Agent.MiniMcp/MiniMcpWorkspaceSession.cs) → [MiniMcp](https://github.com/Rukkhadevata123/formlight-minimcp) | 使用本机服务持有的目录。适配器着重核对目标、调用状态、取消和连接中断 |
| Web 的长构建 | [BackgroundJobs](../src/Formlight.Agent.Web/Hosting/Jobs/BackgroundJobs.cs) → 独立本机会话 → Execution | 先登记，再提交。按任务查询日志、终态和产物。没有独立的常驻构建进程负责重启后接续 |

执行层负责单次调用。Agent 负责决定要给模型哪些结果、是否继续和如何汇报。模型可以提前回答。达到最后一次 Responses 请求时，只给问题、相关上下文和已收集证据，关闭工具，核心循环在绑定工具之前再检查一次。其他模型适配器即使在末次回答里返回工具调用，也不会执行。

### 网页证据如何进入对话

只有本轮显式选中搜索凭据时，[AgentRun](../src/Formlight.Agent.Hosting/AgentRun.cs) 才加入 [WebTools](../src/Formlight.Agent.Hosting/WebTools.cs)。[ProviderCatalog](../src/Formlight.Agent.Models/ProviderCatalog.cs) 核对 DeepSeek 官方基址，通过现有密钥文件或 Windows DPAPI 打开独立凭据。搜索与抓取由 Agent 发起，工作区在本机还是由 MiniMcp 托管都使用同一实现。

[DeepSeekWebClient](../src/Formlight.Agent.Models/DeepSeekWebClient.cs) 只向[两个固定的 API](https://api-docs.deepseek.com/zh-cn/guides/search/) 发送请求。Agent 不直接访问目标站点。抓取要求链接出现在初始消息或本轮搜索结果中，排除 IP 地址、非标准端口、常见本地域名和含凭据的链接。目标解析和站点访问策略由 DeepSeek 处理。HTTP 响应限制 1 MiB，不自动重试。

搜索摘要和正文放在 `data.content`，与其他工具共用输入预算、补读与压缩逻辑。同轮重复请求指向原回执。原始网页内容以纯文本显示，后续轮次的历史工具证据只保留来源地址。模型给出的引用和本机从[联网回执](../src/Formlight.Agent.Core/WebEvidence.cs)汇总的来源分开展示，后者还能区分摘要和正文，单独统计请求与估算费用。

### 如何决定继续修复还是收尾

[请求指引](../src/Formlight.Agent.Models/Responses/AgentInstructions.cs)要求模型逐项核对原始要求、更正和工具结果，说明哪些事项未完成。每次请求开始时，循环用整轮计时器的单调时钟计算剩余秒数。适配器给出包含本次在内的请求数、可用工具批次和本次输入余量。估算包含续接项，在加入余量提示后只需重算指令。超过半程时提醒核对剩余要求。只剩三批工具或 90 秒时提醒缩小范围。最后一批工具、只剩 30 秒或输入紧张时，优先提示验证和收尾。时间与用量的硬限制仍单独生效。

[TurnProgress](../src/Formlight.Agent.Core/Loop/TurnProgress.cs)按工具的实际执行顺序处理回执。它只把计数、状态和退出码用于生成指引。命令、文件内容和编译诊断留在工具结果里。模型根据具体诊断决定如何修复，写入仍需预演、确认和版本检查。模型会看到当前还剩多少工具批次。修复通常需要预演、提交、复测三个批次。剩余批次不足时，优先指出失败位置与缺少的验证。确认写入补丁后，之前的验证都转为待验证。检查按工作目录和命令原文配对，复测只更新对应项。后台任务另有接收与完成记录。

循环按批判断是否获得新信息。文件读取比较路径、范围和结果，前台命令比较工作目录、命令、验证标记和结果。补读按不可变输出编号、字段和实际返回区间比较。Responses 续接还会核对当前输入中可见的区间。调整页长后仍完全落在已发送内容里的补读也算重复。比较时忽略调用 ID。已标记的验证命令重复返回同一非零退出码时，即使构建日志中的耗时改变，仍按相同失败处理。批中只要有新观察就不计为重复。达到 `repeatLimit` 后，下一次请求只允许总结。默认连续第一批重复会收到换策略提示，第二批重复后停止使用工具。确认写入、收到新的本轮更正或成功生成摘要后，循环会清空重复记录。更正与提前收尾共用轮次锁，已经接收的更正优先，实际达到请求上限时仍只剩总结。

进入无工具收尾时，`result.evidence.answerOnly` 记录原因。`Budget` 表示只剩最后一次请求，`User` 表示用户要求收尾，`Repetition` 表示连续重复。普通提前回答没有此字段。`Completed` 仅说明模型已完成响应，验证仍以工具回执为准。下一轮的历史会带入收尾原因和执行事实。

单独发送「继续」或 `continue` 时，Web 与 CLI 把上一轮 Git 审查的选择条件交给 [AgentRun](../src/Formlight.Agent.Hosting/AgentRun.cs)。宿主重新打开工作会话、核对目录身份和对话轮次、解析比较目标并采集差异。常规问答不会继承编辑模式。Web 对续接草稿记录目标轮次，已更新的对话拒绝过期提交。预算、工具实例与临时授权均按新轮次处理。

### Git 变化和补丁回执如何对照

[GitChangeTracker](../src/Formlight.Agent.Hosting/Git/GitChangeTracker.cs) 在问答或编辑开始前读取 Git 状态，工具收尾后再采样。索引对象、工作区文件指纹、重命名前后的路径和 HEAD 一起参与比较。轮末通过 [LocalWorkspaceSession](../src/Formlight.Agent.Tools/Local/LocalWorkspaceSession.cs) 读取已验证的本轮恢复记录，检查运行编号、提交状态和当前文件冲突。该检查不会执行恢复。有冲突的事务不提供文件一致标记。外部编辑、并发命令或头指针移动时，保守展示观察结果。

同一路径的暂存删除和未跟踪替换合并显示为 `D?`，保留原索引信息和新文件指纹。超过 256 KiB 或无法读取的工作区文件没有指纹。两次采样都缺少指纹时，比较结果仍为未知。审查和面板都会跳过这部分工作区内容，其他文件与可核验的暂存层仍可使用。

轮初采样限 4 秒。模型与工具结束后，轮次锁固定停止原因和队列，此后不再接受停止、补充、排队和撤回。轮末 Git 核对最多 5 秒，整轮期限或宿主关闭也会中止核对。采样失败时面板显示提示，保留主任务结果。暂存与工作区各保存一份有长度上限的已跟踪差异，仅在最终快照写入。未跟踪文件不自动存正文。对话历史组装不会把这份面板数据追加到下一次模型请求。

### 同一笔写入如何供三处使用

补丁工具在过滤和截断前比较完整差异。提交回执显示 `Committed`、清理正常且差异逐字一致时，工具从同一回执生成以下三种内容，再统一执行输出过滤。无法核实时保留原结果，不生成匹配标记。

```text
提交回执
├─ Content         本地对话记录与 Web 检查，保留实际差异
├─ CompactContent  当轮续接和最后总结，省略重复差异，保留统计与 diffMatchesPreview
└─ HistorySummary  后续轮次，保留修改状态、ChangeId、文件总数、路径和行数
```

### 模型如何补读长输出

[ToolOutputs](../src/Formlight.Agent.Models/Responses/ToolOutputs.cs) 按[请求预算](configuration.md)分配正文。先满足需求较小的结果，剩余空间按权重分配。普通结果保留首尾，补读页保留连续前缀。若整个 SDK 请求超过窗口，先在本机按超出的估算量缩减本批正文并再次计量。重新组装不执行工具，也不请求模型。

`contextTruncated` 标明输入有省略。`omitted` 按字段给出半开区间 `[start, end)`，按过滤后文本从零计 UTF-16 偏移。日志中含 error、failed 或 exception 的行最多提示六个行号，预算允许时在 `diagnostics` 中附带脱敏片段，每行最多 240 个 UTF-16 单元。过长的文件变更列表以文件数和 `changes` 引用替代。调用 ID、退出码、清理状态和写入回执随结果保留。

[OutputCoverage](../src/Formlight.Agent.Models/Responses/OutputCoverage.cs) 只引用当前模型输入中已经出现的正文。对同一路径的完整读取，逐字比较重叠的整行。首尾重叠至少 128 个 UTF-16 单元、总行数相同且剩余正文能放下时，`data.reused` 标明来源调用与行范围，`contentStartLine` 标明新增内容的起始行。内容变化时按新结果分配。补读页完全落在同一快照同一字段的已发送范围内时，以来源和区间代替重复正文。独立总结、压缩和压缩后重建各自从空范围开始，引用不增加差异覆盖。本机回执保持原样。

[read_output](../src/Formlight.Agent.Tools/ReadOutputTool.cs) 从 `ToolContext.History` 查找本轮早先批次的回执。工具只接受已保存的 `outputId` 和白名单字段，不按路径打开文件。前台使用执行端调用 ID，后台每次查询另分配快照 ID。读文件和日志可用从 1 开始、两端都包含的行号，行号相对于本次保存的内容。读差异可按精确路径和文件内从 1 开始的区块号选择。单页默认及上限均为 8,192 个 UTF-16 单元。若预算缩短了这一页，下一页从实际发送的 `nextOffset` 开始。连一个完整字符都放不下时，游标停在起点，并提示减少同批补读数量。

[VisibleDiff](../src/Formlight.Agent.Core/Model.cs) 合并已接收完整响应的请求里出现的差异区间。提交前的统计截止于模型提出提交的那次请求。同一批里的补读结果只能进入后续请求，不能补记为提交前已经发送。模型可以在仍有缺口时提出提交。执行端始终独立核对版本。

### 续问时模型会看到什么

[会话历史](../src/Formlight.Agent.Core/ConversationContext.cs) 从最新一轮往前读，遇到已保存的摘要、32 轮或候选文本空间耗尽时停止。问答和工具候选合用约 1 Mi 个 UTF-16 单元，更正和执行事实另计。原始快照仍按轮读取，本机保留完整记录。

[历史记录](../src/Formlight.Agent.Core/HistoryTurn.cs) 把问题、最终回答、中断草稿和工具回执分开。读取记录保留路径、行范围和当时的内容，补读页关联原命令或读取范围。过去的检查结果描述当时的工作区，依赖当前状态时需要重新核对。记录中的预演与输出编号不能在新一轮调用。技能正文、补丁预演、补丁补读页、模型私有续接项和待发送消息不作为历史工具证据带入。

[请求组装](../src/Formlight.Agent.Models/Responses/ResponsesInput.cs) 先量出规则、工具定义、当前问题、附件和本轮证据等必需输入。[历史选择](../src/Formlight.Agent.Models/Responses/HistoryInput.cs) 为普通请求预留有效输入上限的 10%，最多 8,192 token，也不超过剩余空间的四分之一。历史预算最多 98,304 token。历史工具回执最多使用剩余历史预算的一半，且不超过整个输入窗口的四分之一。

先给最新更正和待核实事项留空间，再从近到远选问答与回执。同轮优先保留验证与失败，按原顺序发送完整的调用和结果。放不下的回执整条省略。较早的整轮问答放不下但还有至少 128 token 时，可再带入一段缩短的问答，然后停止向前读取。若被缩短的是预留的收尾回答，尽量为末尾的下一步留出空间。普通续接复用已经选好的内容，独立总结和压缩按各自请求重新计算。发送前再次估算完整 SDK 请求。

### 长对话如何压缩

手动 `/compact` 和自动压缩共用 [CompactionPlan](../src/Formlight.Agent.Models/Responses/CompactionPlan.cs)。模型负责归纳目标、决策、理由、约束、未完成事项与下一步。程序另存用户更正、提交回执、标记为验证的命令与退出码、未确认的操作。单份写入记录最多取 3,072 个 UTF-16 单元，验证记录最多取 768 个。跨轮事实默认合计最多保留 6,144 个，超出时保留较新内容并标记省略。核对长路径、多文件修改时仍可展开原回执。

1. [模型适配器](../src/Formlight.Agent.Models/ResponsesModelClient.cs) 估算即将发送的单次输入。达到自动压缩阈值（默认 80%）且有较早内容可压缩时，先从最早的文件读取、工作区搜索和成功的非验证命令中选取正文超过 512 token 的回执，逐项缩至 256 token 以内。保留原调用、状态和省略范围，跳过被已有复用记录引用的来源。缩短的输出退出复用索引，后续补读可以重新发送原文。重新计量后仍达阈值，才用当前请求名额生成摘要。最后一次答复保留给原任务，紧接压缩的下一次请求也不会再次自动压缩。
2. 摘要请求优先使用已配置的 `summary` 角色模型（按该模型输出上限与 `summaryTokens` 的较小值计算摘要额度），未配置时沿用当前模型；摘要请求不提供工具。输入由已有摘要、选中的历史、较早的本轮步骤、用户更正和可选保留重点组成，模型私有续接项与图片附件不进入摘要。摘要请求可以使用普通请求预留的工作空间。
3. [AgentLoop](../src/Formlight.Agent.Core/AgentLoop.cs) 只接收正常结束、没有调用工具的非空文本。[ConversationTurn](../src/Formlight.Agent.Core/ConversationTurn.cs) 在同一把锁下检查取消、保存摘要与范围，并将仅被本次摘要预标记的待送达后台事件与已解决问题恢复为待送达，留给下一次普通请求真正送达；跨轮继承同样识别摘要步骤，不重复投递已送达项。取消、断流或非法响应都不会发布未完成的摘要。已接受的更正随下一次正常请求发送。
4. 续接时用摘要、执行事实、原始任务和更正重建输入。上一轮完整问答默认在 2,048 个 UTF-16 单元以内时随摘要保留。这个限制只用于随摘要保留的问答。本轮最近一批模型消息、私有续接项和工具回执一起留下，不能拆开。预演编号仅从当前轮次仍可用的工具记录中恢复，提交仍由原工具实例核对版本。对话原件和 `read_output` 的查询范围保持不变。

[EvidenceWindow](../src/Formlight.Agent.Models/Responses/EvidenceWindow.cs) 按最近一次成功压缩的边界选取证据。普通续接补上最新批次，压缩只归纳边界之后、最新批次之前的步骤。末次无工具总结从本轮原始回执重建，可重新选取边界之前的文件、命令和补读内容，跳过边界之前的技能正文与补丁调用参数。独立总结的正文额度随批次数增长，详见[预算配置](configuration.md)。所有本机重建都在发送前重新计量。

如果全部回执连同元数据放不下，独立总结和摘要先给当前问题、更正与必要历史留空间，再优先选入提交、验证和失败的回执，同等优先级下先选最近的记录。每组单独生成，不引用可能落选的正文。入选的调用和结果按执行顺序成对发送，缺失组数随请求标注，省略的差异不计入可见范围。带工具的实时续接始终保持完整配对。

### 历史检索和上下文选择

[AgentRun](../src/Formlight.Agent.Hosting/AgentRun.cs) 在普通问答和编辑时为每轮创建 [HistoryTools](../src/Formlight.Agent.Hosting/HistoryTools.cs)。宿主根据工作区绑定构造查询范围。搜索按字面匹配，每次最多 5 条，返回短来源标签、轮号、类型、偏移与摘录。本轮临时 ID 只映射到片段位置。回读重新检查来源、范围和排除状态，按 UTF-16 偏移每次最多返回 2,048 个单元。不会把已保存的历史检索回执继续当作新来源。

[对话元数据](../src/Formlight.Agent.Core/ConversationStore.Metadata.cs)用稳定轮号保存选择。变更排除状态时记录当时的最新轮号，阻止旧摘要及其附带的事实和最近问答绕过选择。新轮次从原始证据重新构建，保留未核实操作的警告。固定问答单独进入必要输入计量，优先于普通历史，超过近期窗口也可按轮取回。普通续接复用已发前缀，摘要后重建时重新加入固定内容。

摘要文本按历史资料处理。它不能授予工作区权限、自动提交补丁或解除待核实状态。压缩与普通请求共享用量、费用、超时和回放记录。手动压缩作为单独一轮发送时，摘要即为该轮的最终答复。

### 诊断与录制

模型 SDK 关闭自动重试。[AgentLoop](../src/Formlight.Agent.Core/AgentLoop.cs) 仅在用户启用且符合[重试恢复条件](configuration.md#时间预算)（普通请求在生成前收到 HTTP 429，或确认尚未交给传输层的发送前失败）时等待并重试一次。旧请求的计时器先释放，等待期间仍受整轮取消约束。下一次请求用原工具回执和续接状态重新组装，合并被拒请求中的更正与等待期间的追加消息。

诊断和录制按实际尝试编号，`Steps` 只包含已接受的步骤。例如第 2 次请求被限流，第 3 次请求成功，第二个步骤就对应请求 3。用 [TurnResult](../src/Formlight.Agent.Core/Model.cs) 的 `StepFor` 和 `RequestForStep` 核对两者。被拒请求不会生成空步骤，也不会贡献补丁已读范围。没有用量回报时保留缺报状态。

[TurnMeasurements](../src/Formlight.Agent.Core/Loop/TurnMeasurements.cs) 在循环内使用单调时钟测量耗时，生成[请求诊断](../src/Formlight.Agent.Core/RequestDiagnostics.cs)。每个输入项的来源和省略范围与 SDK 对象一起构造。[计数器](../src/Formlight.Agent.Models/InputTokenEstimate.cs)按序列化的内容分项估算，加入余量提示时只重新计量末条预算消息的文字。私有续接项参与计数，正文只由适配器在本轮持有。公开回报见 [PublishedReasoning](../src/Formlight.Agent.Models/Responses/PublishedReasoning.cs)。

[运行阶段](../src/Formlight.Agent.Core/RequestActivity.cs)把模型进展、工具参数、流关闭、校验、执行、保存和取消清理分开。阶段变化立即通知，连续同阶段事件按 250 毫秒节流。浏览器本地推进计时。中断时保存阶段和相对耗时，不写入进程内时钟值。请求用量独立于工具校验，拒绝整批时仍计入已回报的用量和价格。

显式开启录制时，[片段提取](../src/Formlight.Agent.Models/Responses/RequestExcerpts.cs)只读取允许展示的字段。[事件记录器](../src/Formlight.Agent.Core/Loop/TurnRecorder.cs)把调用 ID 换成请求内的序号，保留分片顺序、长度、工具名和回执状态。每次请求最多保留 2,048 个合并后的模型事件，另记实际回执。结束时随轮次保存，跨轮提示词不会带上录制。离线回放用占位内容驱动同一个响应解析器，核对调用和回执。它不构造工作会话，不执行工具，也不重发原请求。删除录制时取得对话写入权，原子替换该轮快照，只清掉录制字段。

### 网页如何展示回答

[Home](../src/Formlight.Agent.Web/Components/Pages/Home.razor.cs) 每次向前加载 12 轮。对话未变化时，它保留当前页面的展示对象，只读取更早的轮次。若其他标签页已经续问、删除录制或移除对话，旧页面会重新核对索引。工具回执可按不可变对象复用，仍在执行的调用和会更新差异覆盖范围的补丁会重新解析。

[AnswerMarkdown](../src/Formlight.Agent.Web/Components/Transcript/AnswerMarkdown.cs) 用 Markdig 解析回答，禁用原始 HTML，移除外部图片并检查链接。流式正文先显示普通代码。完成或中断后，[MessageText](../src/Formlight.Agent.Web/Components/Transcript/MessageText.razor) 把定稿交给[本地高亮脚本](../src/Formlight.Agent.Web/wwwroot/code.js)，只处理明确标注且受支持的语言，复制时读取代码文本。命令与工具输出单独展示。

Web 使用与 [Folio](https://github.com/Rukkhadevata123/formlight-folio/tree/29e4651b364b03a7b12da011dbb6737c1a55270b/src/theme/default/scripts/vendor) 相同的 [Highlight.js 11.11.1](../src/Formlight.Agent.Web/wwwroot/vendor/highlight.min.js) 静态文件。更新时一并核对[许可证](../src/Formlight.Agent.Web/wwwroot/vendor/highlight-LICENSE.txt)，并运行[浏览器验收](testing.md#浏览器验收)。

## 4. 在中断后核实结果

[ConversationTurn](../src/Formlight.Agent.Core/ConversationTurn.cs) 在分派 Bash、补丁提交和后台任务前，先把意图和 `Uncertain` 刷入[对话快照](../src/Formlight.Agent.Core/ConversationStore.cs)。只读操作和补丁预演的执行中状态只在内存里展示。每项操作取得回执后都更新快照。写操作与回执落盘之间若进程退出，请先检查文件和恢复记录，再决定如何续接。

规则、手动技能加载与取消检查在 `ConversationStore.Begin` 之前完成，启动前被拒不会写入中断记录或扣除计划额度。若在 `Begin` 之后、循环尚未启动前因工具绑定、Web 再查 Git 或取消而失败，[AgentRun.AbortAdmission](../src/Formlight.Agent.Hosting/AgentRun.cs) 调用 `ConversationTurn.AbortBeforeStart` 一次性撤销本次计划预留并恢复先前状态，Web 从最终落盘快照同步所有标签页。正常执行中遇到进程异常退出时仍保守保留预留。发布文件或分叉失败时只清理本次创建的临时文件，保留原异常和已有记录。

压缩时，[历史投影](../src/Formlight.Agent.Core/ConversationContext.cs)为未知副作用警告、最新用户更正及其送达状态、执行结论单独留出空间。较旧或较长的工具回执使用剩余预算。新的摘要记录分别保存这些字段，原始工具输出无法通过模仿标签修改它们。

本轮补充、下一轮排队和撤回共用轮次锁。补充指令在请求开始时锁定。请求中断时，跨轮历史将已锁定的补充标为对应请求未完成，保留可用的部分正文。仍在等待的消息不进入模型上下文。只有活跃宿主在本轮正常完成、释放工作会话并再次核对模型和目录后，才会启动一轮合并的后续请求。历史文件仅供恢复查看。

整轮取消按轮次锁首次接受的原因记录。[模型计时器](../src/Formlight.Agent.Core/Loop/ModelDeadline.cs) 分别监控请求总时长与输出停滞。整轮尚未取消时，最先触发的模型计时器记录原因并取消请求。比如先达到空闲时限，即使清理连接期间请求和整轮也相继超时，仍会看到 `StreamIdle`。如果整轮先取消，则保留整轮的停止原因。工具的退出码、超时、清理和待核实状态单独保留。见[时间预算](configuration.md)。

| 标识 | 用途 |
| --- | --- |
| `ConversationId`、`TurnId` | 定位一段对话和实际接受指令的一轮。续接和停止时核对当前轮次 |
| 模型的调用 ID | 在一份模型响应内配对工具请求和结果。不同响应可能复用同名 ID |
| `OperationId`、`JobId` | 宿主分派的操作和后台任务。按操作及请求摘要查询已有接收记录，避免重复启动 |
| `RunId`、`CallId` | 关联执行实例与一次调用，核对耗时、退出码和清理状态 |
| `ChangeId` | 查找补丁修改记录。一轮里可能有多次修改 |

后台任务的接收记录、日志和产物由 [JobArchive](../src/Formlight.Agent.Web/Hosting/Jobs/JobArchive.cs) 保存。[JobRecord](../src/Formlight.Agent.Web/Hosting/Jobs/JobRecord.cs) 持久化对话内的接收序号，只把状态和需要的结果交给模型。同毫秒接收的任务也按序号选择。顺序无法核实时要求指定任务 ID。普通 Bash 或补丁没有后台任务的查询机制，丢失回包后不会自动重发。

复现这条调用链可以从[离线检查、本机编辑和后台任务](testing.md)开始。
