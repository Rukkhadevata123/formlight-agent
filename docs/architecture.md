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

## 1. 选定模型、目录和本轮的写入者

[Web 入口](../src/Formlight.Agent.Web/Program.cs) 启动本机服务。[AgentDesk](../src/Formlight.Agent.Web/Hosting/AgentDesk.cs) 在宿主内持有活动轮次。浏览器通过 [DeskUpdates](../src/Formlight.Agent.Web/Hosting/DeskUpdates.cs) 观察变化。两个标签页可以查看同一轮，断线后重新读取快照。[CLI 入口](../src/Formlight.Agent.Cli/Program.cs) 则交给 [AskCommand](../src/Formlight.Agent.Cli/AskCommand.cs) 处理单次命令。

两个入口共用 [AgentHome](../src/Formlight.Agent.Hosting/AgentHome.cs)，从同一配置目录读取模型选择、对话和恢复路径。宿主先打开工作会话，再构造 [AgentRun](../src/Formlight.Agent.Hosting/AgentRun.cs)。它借用工作会话，自己持有对话的写入权，避免两个请求同时推进同一段对话。会话由外层宿主负责关闭。

[WorkspaceRegistry](../src/Formlight.Agent.Web/Hosting/WorkspaceRegistry.cs) 维护最近目录、物理目录身份和 Git 引用。选中时复核，续接时再对照原对话的绑定。[WorkspaceSlot](../src/Formlight.Agent.Web/Hosting/WorkspaceSlot.cs) 让同一目录中的活动轮次共用一个执行宿主。后台任务在确认接收前独立持有该宿主，最后一个使用者完成清理后释放写入权。配置目录中保存的工作区列表本身不持有锁。

## 2. 模型先提出操作，程序再执行

[ResponsesModelClient](../src/Formlight.Agent.Models/ResponsesModelClient.cs) 组装指令、先前记录、可用工具和本轮输入。模型可能先请求读取 README 和检查测试入口。流式参数可以交错到达，[ModelResponse](../src/Formlight.Agent.Core/ModelResponse.cs) 按调用 ID 归并，限制为 32 个调用，文本、工具名、ID 和参数共享 4 Mi 个 UTF-16 代码单元的上限。

[AgentLoop](../src/Formlight.Agent.Core/AgentLoop.cs) 等到响应完整结束，才调用 `PrepareBatch` 为整批操作绑定工具。未知工具、重复 ID 或参数格式错误会阻止整批分派。参数已经拼成合法 JSON 时如果断流，同样不会执行。模型文本中的调用标记不会被解释成命令。

校验通过后，程序按调用开始的顺序逐项执行，按原 ID 交还结果。缺少文件等单项失败会保留诊断，其余项仍可完成。取消、执行端不可用或结果未知时，程序停止分派，保留已完成和跳过的项。中途补充指令在工具间生效。**整批校验不会回滚已经执行的命令。**

## 3. 调用工具并取得证据

[WorkspaceTools](../src/Formlight.Agent.Tools/WorkspaceTools.cs) 只向模型暴露当前模式可用的工具，目录和会话由宿主绑定。提交补丁时会核对最近一次成功预演的内容。一个响应内同时提出预演和提交，不能让该预演授权同批的提交。

| 入口 | 请求去向 | 负责的边界 |
| --- | --- | --- |
| 本机 Web、CLI | [LocalWorkspaceHost](../src/Formlight.Agent.Tools/Local/LocalWorkspaceHost.cs) → [LocalWorkspaceSession](../src/Formlight.Agent.Tools/Local/LocalWorkspaceSession.cs) → [Execution](https://github.com/Rukkhadevata123/formlight-execution) | 同进程读文件、运行 Bash 和提交补丁。执行库管理目录写入、进程和补丁记录 |
| 显式指定 MiniMcp 的 CLI | [MiniMcpClient](../src/Formlight.Agent.MiniMcp/MiniMcpClient.cs) → [MiniMcpWorkspaceSession](../src/Formlight.Agent.MiniMcp/MiniMcpWorkspaceSession.cs) → [MiniMcp](https://github.com/Rukkhadevata123/formlight-minimcp) | 使用本机服务持有的目录。适配器着重核对目标、调用状态、取消和连接中断 |
| Web 的长构建 | [BackgroundJobs](../src/Formlight.Agent.Web/Hosting/Jobs/BackgroundJobs.cs) → 独立本机会话 → Execution | 先登记，再提交。按任务查询日志、终态和产物。没有独立的常驻构建进程负责重启后接续 |

执行层负责单次调用。Agent 负责决定要给模型哪些结果、是否继续和如何汇报。模型可以提前回答。达到最后一次 Responses 请求时，只给问题、相关上下文和已收集证据，关闭工具，避免把最后的请求也用于查找。

在构造模型输入时，若提交已核实、清理正常，且同轮已有相同补丁的预演，适配器还会比较两次完整 Diff。逐字相同才在提交结果里用 `diffMatchesPreview` 标记省去重复差异。文件统计、变更回执、本地历史和页面上的完整差异都保留。提交时文件状态发生变化导致的差异仍按普通输出处理。

[请求诊断](../src/Formlight.Agent.Core/RequestDiagnostics.cs)在循环内使用单调时钟测量耗时，并随已有检查点保存。模型层只提取序列化请求的计数与思考参数、服务端回报和[明确公开的内容](../src/Formlight.Agent.Models/PublishedReasoning.cs)。续接状态由适配器保管，跨轮历史提取不包含这些诊断字段。

## 4. 在中断后核实结果

[ConversationTurn](../src/Formlight.Agent.Core/ConversationTurn.cs) 在分派前记录意图并暂记 `Uncertain`，取得结果后更新[对话快照](../src/Formlight.Agent.Core/ConversationStore.cs)。若执行结束后进程退出，记录可能停留在待核实状态。先看文件和恢复记录，再决定如何续接。不能据此推断操作没有发生。

| 标识 | 用途 |
| --- | --- |
| `ConversationId`、`TurnId` | 定位一段对话和实际接受指令的一轮。续接和停止时核对当前轮次 |
| 模型的调用 ID | 在一份模型响应内配对工具请求和结果。不同响应可能复用同名 ID |
| `OperationId`、`JobId` | 宿主分派的操作和后台任务。按操作及请求摘要查询已有接收记录，避免重复启动 |
| `RunId`、`CallId` | 关联执行实例与一次调用，核对耗时、退出码和清理状态 |
| `ChangeId` | 查找补丁修改记录。一轮里可能有多次修改 |

后台任务的接收记录、日志和产物由 [JobArchive](../src/Formlight.Agent.Web/Hosting/Jobs/JobArchive.cs) 保存。[JobRecord](../src/Formlight.Agent.Web/Hosting/Jobs/JobRecord.cs) 只把状态和需要的结果交给模型。普通 Bash 或补丁没有后台任务的查询机制，丢失回包后不会自动重发。

复现这条调用链可以从[离线检查、本机编辑和后台任务](testing.md)开始。
