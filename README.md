# Formlight Agent

[![CI](https://github.com/Rukkhadevata123/formlight-agent/actions/workflows/ci.yml/badge.svg)](https://github.com/Rukkhadevata123/formlight-agent/actions/workflows/ci.yml)

Formlight Agent 是一个用 C# 编写的编程助手，通过 Responses API 请求模型。默认由 [Formlight.Execution](https://github.com/Rukkhadevata123/formlight-execution) 在本机直接执行 `read_file` 和 `bash`。已由 [MiniMcp](https://github.com/Rukkhadevata123/formlight-minimcp) 管理的工作区可以显式选择 MCP 连接。离线示例和工作区回放都无需模型密钥。

日常交互使用 Blazor Web。CLI 每次推进一轮问答或编辑，也可以查看历史、执行自动化检查和回放。完成返回 `0`，执行失败返回 `1`，用法错误返回 `2`，用户取消返回 `130`。

## 试试一批调用中有一项失败的情况

在 Windows 或 Linux 上安装 .NET 11 SDK。将两个仓库检出到同一父目录，Agent 通过 `ProjectReference` 引用执行库。在 `formlight-agent` 根目录执行以下命令，已有同级检出的开发者可跳过克隆。首次构建需要还原 NuGet 包。

```sh
git clone https://github.com/Rukkhadevata123/formlight-execution.git ../formlight-execution
git -C ../formlight-execution checkout --detach cb6f6b449629c441b079ec4b5a8b1c73a7f73c6b
dotnet build Formlight.Agent.slnx
dotnet run --project src/Formlight.Agent.Cli --no-build -- --replay MixedBatch
```

模型依次请求读取发布指南、草稿和备注。草稿不存在，另外两次读取仍然完成。第二次模型请求带回三个调用的 ID 和各自结果，脚本核对通过后才给出最终回答。

```text
[MixedBatch] Check the guide, draft and notes for release instructions.
Checking the release guide.
  read_file [guide] Completed — Run the offline checks.
  read_file [draft] Failed — File not found: draft.txt
  read_file [notes] Completed — Keep the test log.
guide.txt:2 — Run the offline checks. File not found: draft.txt. notes.txt:1 — Keep the test log.
Turn Completed (model requests: 2)
```

这里的 `Turn Completed` 表示这轮问答已经结束。`draft` 的工具结果仍然是 `Failed`。想看最小的单次调用，可以运行以下示例。

```sh
dotnet run --project src/Formlight.Agent.Cli --no-build -- --replay CompleteCall
```

## 在本机启动 Web

在 Agent 仓库根目录运行。工作区由启动者选定。Web 只通过执行库访问本机目录，可同时打开多个工作区。需要使用已由 MiniMcp 接管的目录时，可通过下方 CLI 显式选择 MCP 连接。

```sh
dotnet run --project src/Formlight.Agent.Web -- --root /path/to/project
dotnet run --project src/Formlight.Agent.Web -- --root /path/to/project --workspace docs /path/to/docs --port 8812
```

浏览器打开终端显示的回环地址，默认是 `http://127.0.0.1:8811`，输入本次启动的访问码。只在自己的设备上使用，避免将端口转发到外网。重启后访问码和登录会话都会失效。

- 从左下角「模型提供方」添加配置。填写唯一 ID、HTTPS API 基址、支持 Responses 工具调用的模型 ID 和 API Key。OpenAI 的基址为 `https://api.openai.com/v1`。保存后当前页面选用该项，第一项自动成为默认。可单独设为默认、换密钥或删除。保存配置不会发起模型请求。
- 选好目录和模型再发送。Enter 发送，Shift+Enter 换行。选择「编辑」会允许模型直接应用补丁和运行测试。运行中可以补充指令或停止本轮。当前工具先收尾，尚未启动的调用标为跳过。
- 回答由 [Markdig](https://www.nuget.org/packages/Markdig) 渲染，支持标题、列表、表格和代码块，关闭原始 HTML 和图片加载。工具参数、命令及源码保持纯文本。
- 如果模型以 `response.incomplete` 结束，页面会标出未完成的正文和可用的结束原因。没有服务端用量时显示「用量不完整」。该响应中的工具不会执行，程序也不会自动发起续写。可在「模型提供方」点击输入与输出预算，分别调整或恢复默认值，保存后下一轮生效，无需重新输入密钥。调高上限可能增加费用。
- 在「最近对话」中悬停并点击删除图标，确认后永久移除整段本机对话。正在运行或确认期间已更新的对话不能删除。操作不修改项目文件、补丁恢复目录或服务商保存的记录。
- 复制对话地址到另一标签页可以查看同一轮。离开页面不取消任务。重新打开后根据最新快照恢复对话、工具结果和状态。停止宿主会取消运行中的任务，已完成的记录保留在磁盘。
- [Web](src/Formlight.Agent.Web/Hosting/AgentDesk.cs) 与 CLI 共享[提供方目录](src/Formlight.Agent.Models/ProviderCatalog.cs)及历史。新对话默认使用全局默认项，续接优先使用上轮的提供方。切换后，新的服务会收到选中的历史片段。手工修改文件后请重启 Web，避免旧页面覆盖新配置。

## 配置与 CLI

**真实问答和编辑会消耗 API 额度。** 模型服务会收到问题和工具结果，其中可能包含源码。Bash 能以当前系统账号权限访问文件和网络。请使用允许发送给模型的项目，按需隔离执行账号和私有数据。

1. 准备 Bash 和 Git。Windows 使用 Git Bash，Linux 还需要 `/usr/bin/setsid`。CLI 默认使用当前目录，支持 `--root PATH`。配置、密钥、历史和恢复目录都应位于工作区外。
2. Windows 使用 `%LOCALAPPDATA%\Formlight.Agent\settings.json`，Linux 使用 `$XDG_DATA_HOME/Formlight.Agent/settings.json`（通常在 `~/.local/share` 下）。两个宿主都可以传入 `--settings PATH`。配置结构已变更，旧版单个提供方对象可放在 `providers` 里的自选 ID 下，再用 `defaultProvider` 指向它。操作前保留原件。
3. Windows 网页保存的 `protectedKey` 使用当前用户的 [DPAPI](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.protecteddata) 加密，并绑定 ID 与端点。Linux 网页需明确同意在 `credentials/` 下新建权限为 `0600` 的独立明文文件。两端都可以手工用 `apiKeyFile` 指向已有文件，路径相对配置目录或使用绝对路径。每个提供方只能有一种密钥来源。删除配置或更换密钥会保留独立文件。密钥框提交后会清空，已有密钥不会返回浏览器。

```json
{
  "defaultProvider": "sample",
  "providers": {
    "sample": {
      "protocol": "responses",
      "endpoint": "https://provider.example/v1",
      "model": "<model-id>",
      "apiKeyFile": "<private-key-file>",
      "maxRequests": 6,
      "maxInputTokens": 272000,
      "maxOutputTokens": 128000
    }
  }
}
```

可选的 `reasoningEffort` 按服务商支持的取值填写。SDK 会在基址下请求 `responses`。`providers` 只列出提供方信息，无需模型调用。`--provider ID` 只为本轮选择提供方，后续在同一对话中会沿用。

```sh
dotnet run --project src/Formlight.Agent.Cli -- providers
dotnet run --project src/Formlight.Agent.Cli -- ask --provider sample --root /path/to/snapshot "哪个测试覆盖发布冲突？请给出文件路径、行号和关键断言。"
```

同一目录只能有一个写入者。碰到占用时，选择其他 worktree，或显式连接拥有该目录的服务。Agent 不会自动切换执行端或重放命令。下面的命令适用于已经登记 `sample/main` 的服务。

单独启动 [MiniMcp v2.0.1](https://github.com/Rukkhadevata123/formlight-minimcp/releases/tag/v2.0.1) 的 `Local` 服务，登记要查阅的工作区。CLI 从指定的 MiniMcp 配置文件读取端口，并使用同目录的 `local-mcp-token` 访问回环地址。当前不接入 Cloudflare Access。

```sh
dotnet run --project src/Formlight.Agent.Cli -- ask --project sample --workspace main --minimcp-config /path/to/minimcp/settings.json "哪个测试覆盖发布冲突？请给出文件路径、行号和关键断言。"
```

标准输出提供最终回答，标准错误记录工具名、结果大小、读取范围、截断、退出码、请求数、用量和耗时。请核对引用和结论，成功退出只说明本轮正常结束。

默认 CLI 包含可选的 MiniMcp 适配器。只需要本机执行时，可以单独发布 CLI，输出中不包含该适配器和 MCP SDK。

```sh
dotnet publish src/Formlight.Agent.Cli -c Release -p:IncludeMiniMcp=false --artifacts-path artifacts/local -o artifacts/local-cli
```

[Responses 适配器](src/Formlight.Agent.Models/ResponsesModelClient.cs)使用 OpenAI .NET SDK，不自动重试。每轮限时 3 分钟，允许 2–8 次模型请求。最后一次请求只发送问题和收集到的证据，不提供工具。模型可以提前回答。

### 单次请求的 token 预算

省略配置中的 `maxInputTokens` 和 `maxOutputTokens` 时，默认使用 **272,000 输入 + 128,000 输出**。参考 [GPT-5.3-Codex](https://developers.openai.com/api/docs/models/gpt-5.3-codex) 的 400,000 上下文窗口和 128,000 最大输出，Agent 为输出保留足额空间。两项都应为正整数，输出最多 128,000，合计最多 400,000。调低其中一项不会自动增大另一项。请按实际服务支持的范围设置。

- 发送前使用 [Microsoft.ML.Tokenizers 的 o200k_base 词表](https://www.nuget.org/packages/Microsoft.ML.Tokenizers.Data.O200kBase/3.0.0) 在本机估算本次请求中已组装的指令、工具定义和输入项，包括工具回包及供应商续接项。估算超限时停止发送。不会额外访问计数服务，分词、消息格式和私有续接项的实际计数因提供方而异。
- 只将输出预算通过 `max_output_tokens` 传给模型。上限包含提供方计入输出的推理 token。实际用量以服务端返回为准。网页末尾的 token 数是整轮多次请求的累计用量。
- 上下文窗口是单次请求的上限。跨轮历史摘录、工具输出裁剪和超时分别处理。网页单次输入最多 1 Mi 个 UTF-16 代码单元，中途更正仍单独限制长度。

## 编辑与续接

`ask` 提供 `read_file` 和 `bash`。显式使用 `edit` 才会加入 `apply_patch`，允许模型修改文件、运行构建和测试。两种模式下 Bash 都能以当前账号权限写入文件。以下两个模型命令都会消耗额度，建议先用临时 worktree。

```sh
dotnet run --project src/Formlight.Agent.Cli -- edit --root /path/to/worktree "修复失败的测试，运行相关用例，说明改动和结果。"
dotnet run --project src/Formlight.Agent.Cli -- history
dotnet run --project src/Formlight.Agent.Cli -- history CONVERSATION_ID
dotnet run --project src/Formlight.Agent.Cli -- ask --root /path/to/worktree --resume CONVERSATION_ID "上一轮有哪些失败？"
```

- 标准错误会给出对话和轮次 ID。用真实 ID 替换占位符。每次续接都需要重新选择工作区和模式。一次对话同时只能推进一轮。不同工作区可以并发运行。
- 记录保存在配置旁的 `conversations/`，补丁恢复数据单独保存在本机 `recovery/` 或所属服务上。`history` 无需模型密钥，按行输出 JSON。带对话 ID 时按新到旧列出完整轮次。自定义配置请沿用 `history --settings PATH [ID]`。
- **历史包含提示词、命令、源码、差异和工具输出，按明文保存。** 使用私有配置目录，检查后再分享。已知模型密钥的原文会从工作区工具回包中过滤，无法防止同账号脚本读取或转发敏感数据。避免在提示词中写入秘密。
- 续接会将最近至多 8 轮的片段发送给当前配置的模型，共计最多 12 Ki 个 UTF-16 代码单元。长输出会缩短并标记截断。保留执行端实际返回的原始长度上限，已在执行端截掉的内容无法恢复。
- 提交补丁前必须在更早的一次模型响应中成功预演同一段补丁。提交时执行层会重新检查文件，预演不锁定版本。核对历史中的 `data.commit`、命令的 `exitCode` 和清理状态。结束一轮并不保证测试通过。
- 如果进程退出或连接中断，先查看历史和磁盘。工具分派前保存意图，未确认的执行显示 `Uncertain`。核实后在新请求中加 `--resume CONVERSATION_ID --reviewed TURN_ID`，说明已确认的事实。原记录不变，程序只处理新指令。
- 本机校验设备、目录、Git 仓库及分支或分离提交。远端续接须沿用原项目、工作区与连接参数，并添加 `--confirm-workspace`，由使用者核对服务实际指向的目录。工作会话和模型的私有续接数据只在本轮有效。

## 一轮请求怎样执行

1. [模型接口](src/Formlight.Agent.Core/Model.cs)逐项交付文本和工具参数分片。[响应缓冲](src/Formlight.Agent.Core/ModelResponse.cs)按调用 ID 拼接，同一批次允许不同调用的分片交错到达。
2. [AgentLoop](src/Formlight.Agent.Core/AgentLoop.cs) 等待整次响应成功结束，才校验整批调用。参数已经是合法 JSON 时断流，仍然不会启动工具。
3. [工具接口](src/Formlight.Agent.Core/Tools.cs)把参数校验和执行分开。某项参数无效时，整批都不执行。已通过校验的批次按调用开始顺序执行，单项读取失败保留诊断。取消时保留已完成结果，运行中的操作收到取消信号，未开始的操作标为跳过。
4. 带着本轮历史再次请求模型。模型不再请求工具时完成本轮。CLI 默认最多请求模型 6 次，每次响应最多 32 个调用，文本、调用 ID、工具名和参数共用 4 Mi 个 UTF-16 代码单元的内存保护上限。

## 离线检查

```sh
dotnet run --project tests/Formlight.Agent.Checks --no-build
```

[离线检查](tests/Formlight.Agent.Checks/ReplayChecks.cs)使用确定性输入，失败时返回非零退出码。CI 在 Windows 和 Linux 上运行相同的检查和两个 CLI 示例。

| 检查 | 关键断言 |
| --- | --- |
| `Steering` | 在两次调用间接收指令，保留完成项，跳过余项，按原 ID 交回结果并附上更正 |
| `BoundedHistory` | 10 轮长回答完整保存，限制发送片段，历史损坏时拒绝续接 |
| `RestartAfterWrite` | 子进程在写入后退出，重启后仍区分待核实和未执行，原操作没有重放 |
| `CompleteCall` | 合并分片，仅读一次指定行，按原 ID 返回 |
| `InterruptedCall` | 参数中间、参数完整后、工具项结束后断流，均执行零次 |
| `InvalidBatch` | 拒绝重复 ID、未知工具、无效参数和异常事件顺序，合法前缀也不执行 |
| `CancelledCall` | 用信号触发取消，逐项保留已完成、已取消、已跳过三种结果 |
| `MixedBatch` | 缺失文件或 I/O 异常不会遮住同批其他结果 |
| `RequestLimit` | 限制请求次数，允许不同响应复用同一调用 ID |
| `CliExamples` | 核对示例输出、错误参数和取消退出码 |
| `ResponsesRoundTrip` | 通过 SDK 模拟连续请求，核对交错参数、模型选择、调用 ID、用量与续接状态隔离 |
| `FinalRequestIsAnswerOnly` | 最后一次请求只做总结，拒绝额外调用和已知的纯文本调用标记 |
| `ResponsesBounds` | 大文本、超预算请求和续接项的本地估算、取消信号与 HTTPS 端点 |
| `ResponsesStopBeforeDispatch` | 截断、错误、流与完整响应不一致时不启动工具，HTTP 429 不重试 |
| `IncompleteAnswer` | 截断时保留正文、原因和用量，工具不执行，服务不重试 |
| `Markdown` | 每个前缀均可渲染，原始 HTML、图片和危险链接不能成为活动内容 |
| `SharedCatalog` | 在两个提供方之间切换，核对加密推理项、调用 ID、凭据轮换与默认项 |

## 在两个真实工作区回放

在 Linux x64 的 Bash 或 Windows x64 的 Git Bash 中运行。需要 Git、Bash 和 .NET 11 SDK，Linux 还需要 `setsid`。

```sh
dotnet build Formlight.Agent.slnx -c Release
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --local
bash eng/check-minimcp.sh
```

[本机检查](tests/Formlight.Agent.Checks/LocalChecks.cs)直接调用执行库。另可用 `--folio PATH` 对 Folio `29e4651` 的快照做确定性回放，核对测试注册、源码行和断言。这项检查使用预设回答，不评估模型的判断能力。

[脚本](eng/check-minimcp.sh)将 [MiniMcp v2.0.1](https://github.com/Rukkhadevata123/formlight-minimcp/releases/tag/v2.0.1) 的框架依赖版下载到 `artifacts/`，校验 SHA-256 后解压 CLI。已有该版本时，可直接指定发布包里的 DLL，跳过下载。

```sh
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --minimcp /path/to/cli/minimcp.dll
```

[集成检查](tests/Formlight.Agent.Checks/MiniMcpChecks.cs)启动独立的本机服务，临时生成凭据、回环端口、恢复目录和两个带中文路径的项目，结束后移除测试目录。它不读取日用配置。Bash 仍以当前系统账号运行，临时目录只用于隔离测试数据。

- [宿主](src/Formlight.Agent.MiniMcp/MiniMcpClient.cs)在同一个 MCP 客户端上核对工作区和 Git 状态，为不同对话分别开会话。[工具](src/Formlight.Agent.Tools/WorkspaceTools.cs)按本轮模式绑定到宿主选择的会话。项目、工作区和会话标识由适配器填写。
- [工作区回放](tests/Formlight.Agent.Checks/WorkspaceChecks.cs)交错读取同名文件，核对范围、换行、失败原因和调用 ID。Bash 返回 `Completed` 时仍须检查 `exitCode`，超时则保留已有输出和清理状态。
- 取消执行中的请求会关闭该工作会话，等待排队或运行中的操作收尾。下一次任务由宿主新开会话。关闭回包丢失时，原命令的结果仍可单独核实。
- 测试让命令向文件追加一次内容，再模拟回包丢失。Agent 将结果标为 `Uncertain`，跳过后续调用并中断本轮。测试检查文件只写入一次。认证失败或读取目标不符也会停止本轮。
- [补丁对照](tests/Formlight.Agent.Checks/PatchChecks.cs)在测试目录中比较预演、写入、冲突、文件字节与测试输出。[编辑检查](tests/Formlight.Agent.Checks/EditingChecks.cs)让两个临时 .NET 项目分别编译，核对产物、修改记录、取消和重新绑定。

## 浏览器验收

Windows 下安装 Chrome，完成 Release 构建后在仓库根目录运行。脚本使用临时浏览器配置、工作目录与模拟模型，检查登录、凭据遮蔽、CLI 读取、跨页更正、取消、重连、输出预算、未完成回答和删除确认。可加 `-Screenshots artifacts/screens` 保存截图。

```powershell
pwsh -NoProfile -File ./eng/check-browser.ps1
```

## 开发方向

后续计划验证长任务和专业工具。CI 只使用模拟模型和临时凭据，不访问付费模型服务。

[MIT License](LICENSE)
