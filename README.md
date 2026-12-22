# Formlight Agent

[![CI](https://github.com/Rukkhadevata123/formlight-agent/actions/workflows/ci.yml/badge.svg)](https://github.com/Rukkhadevata123/formlight-agent/actions/workflows/ci.yml)

Formlight Agent 是一个用 C# 编写的编程助手，通过 Responses API 请求模型。默认由 [Formlight.Execution](https://github.com/Rukkhadevata123/formlight-execution) 在本机直接执行 `read_file` 和 `bash`。已由 [MiniMcp](https://github.com/Rukkhadevata123/formlight-minimcp) 管理的工作区可以显式选择 MCP 连接。离线示例和工作区回放都无需模型密钥。

日常交互界面规划为 Web。CLI 用于单次问答、自动化检查和脚本回放。完成返回 `0`，执行失败返回 `1`，用法错误返回 `2`，用户取消返回 `130`。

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

## 用模型查询仓库

**真实问答会消耗 API 额度。** 模型服务将收到问题和工具结果，其中可能包含源码。Bash 具有服务账号的文件和网络访问能力。提示词要求只查阅源码，无法限制操作系统权限。请使用允许发送给模型的仓库快照，并为执行端隔离凭据和其他私有数据。

1. 准备 Bash 和 Git。Windows 使用 Git Bash，Linux 还需要 `/usr/bin/setsid`。本机模式使用当前目录，也可传入 `--root PATH`。Agent 会在配置文件旁预留 `recovery` 目录。配置、密钥和恢复目录都应位于工作区外。
2. 在仓库外创建 Agent 配置。默认路径为 Windows 的 `%LOCALAPPDATA%\Formlight.Agent\settings.json` 或 Linux 的 `$XDG_DATA_HOME/Formlight.Agent/settings.json`（通常在 `~/.local/share` 下）。也可以在问题之前用 `--settings PATH` 指定另一份可信配置。
3. 将下面的占位值换成服务商提供的 HTTPS API 基址、支持 Responses 流式函数调用的模型 ID 和密钥文件路径。`apiKeyFile` 可以是绝对路径，也可以相对 Agent 配置目录。单独文件中只写密钥，限制目录和文件的访问权限。切换提供方时一起核对目标域名和密钥。

```json
{
  "protocol": "responses",
  "endpoint": "https://provider.example/v1",
  "model": "<model-id>",
  "apiKeyFile": "<private-key-file>",
  "maxRequests": 6,
  "maxOutputTokens": 1536
}
```

可选的 `reasoningEffort` 按服务商支持的取值填写。SDK 会在基址下请求 `responses`。例如，在 Agent 仓库根目录查询一份本机快照。

```sh
dotnet run --project src/Formlight.Agent.Cli -- ask --root /path/to/snapshot "哪个测试覆盖发布冲突？请给出文件路径、行号和关键断言。"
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

[Responses 适配器](src/Formlight.Agent.Models/ResponsesModelClient.cs)使用 OpenAI .NET SDK，不自动重试。每轮限时 3 分钟，允许 2–8 次模型请求，每次输出上限 1–8192 token。每次请求前检查问题、历史回答、工具参数和结果的总长度，上限为 96 Ki 个 UTF-16 代码单元。最后一次请求只发送问题和收集到的证据，不提供工具。模型可以提前回答。

## 一轮请求怎样执行

1. [模型接口](src/Formlight.Agent.Core/Model.cs)逐项交付文本和工具参数分片。[响应缓冲](src/Formlight.Agent.Core/ModelResponse.cs)按调用 ID 拼接，同一批次允许不同调用的分片交错到达。
2. [AgentLoop](src/Formlight.Agent.Core/AgentLoop.cs) 等待整次响应成功结束，才校验整批调用。参数已经是合法 JSON 时断流，仍然不会启动工具。
3. [工具接口](src/Formlight.Agent.Core/Tools.cs)把参数校验和执行分开。某项参数无效时，整批都不执行。已通过校验的批次按调用开始顺序执行，单项读取失败保留诊断。取消时保留已完成结果，运行中的操作收到取消信号，未开始的操作标为跳过。
4. 带着本轮历史再次请求模型。模型不再请求工具时完成本轮。默认最多请求模型 8 次，每次响应最多 32 个调用，文本、调用 ID、工具名和参数共用 256 Ki 个 UTF-16 代码单元的上限。

## 离线检查

```sh
dotnet run --project tests/Formlight.Agent.Checks --no-build
```

[离线检查](tests/Formlight.Agent.Checks/ReplayChecks.cs)使用确定性输入，失败时返回非零退出码。CI 在 Windows 和 Linux 上运行相同的检查和两个 CLI 示例。

| 检查 | 关键断言 |
| --- | --- |
| `CompleteCall` | 合并分片，仅读一次指定行，按原 ID 返回 |
| `InterruptedCall` | 参数中间、参数完整后、工具项结束后断流，均执行零次 |
| `InvalidBatch` | 拒绝重复 ID、未知工具、无效参数和异常事件顺序，合法前缀也不执行 |
| `CancelledCall` | 用信号触发取消，逐项保留已完成、已取消、已跳过三种结果 |
| `MixedBatch` | 缺失文件或 I/O 异常不会遮住同批其他结果 |
| `RequestLimit` | 限制请求次数，允许不同响应复用同一调用 ID |
| `CliExamples` | 核对示例输出、错误参数和取消退出码 |
| `ResponsesRoundTrip` | 通过 SDK 模拟连续请求，核对交错参数、模型选择、调用 ID、用量与续接状态隔离 |
| `FinalRequestIsAnswerOnly` | 最后一次请求只做总结，拒绝额外调用和已知的纯文本调用标记 |
| `ResponsesBounds` | 请求前检查上下文大小、取消信号和 HTTPS 端点 |
| `ResponsesStopBeforeDispatch` | 截断、错误、流与完整响应不一致时不启动工具，HTTP 429 不重试 |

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

- [宿主](src/Formlight.Agent.MiniMcp/MiniMcpClient.cs)在同一个 MCP 客户端上核对工作区和 Git 状态，为不同对话分别开会话。[工具](src/Formlight.Agent.Tools/WorkspaceTools.cs)只向模型提供 `read_file` 和 `bash`。项目、工作区和会话标识由适配器填写。
- [工作区回放](tests/Formlight.Agent.Checks/WorkspaceChecks.cs)交错读取同名文件，核对范围、换行、失败原因和调用 ID。Bash 返回 `Completed` 时仍须检查 `exitCode`，超时则保留已有输出和清理状态。
- 取消执行中的请求会关闭该工作会话，等待排队或运行中的操作收尾。下一次任务由宿主新开会话。关闭回包丢失时，原命令的结果仍可单独核实。
- 测试让命令向文件追加一次内容，再模拟回包丢失。Agent 将结果标为 `Uncertain`，跳过后续调用并中断本轮。测试检查文件只写入一次。认证失败或读取目标不符也会停止本轮。
- [补丁对照](tests/Formlight.Agent.Checks/PatchChecks.cs)只在测试目录中启用 `apply_patch`，比较预演、写入、冲突、文件字节与测试输出。日常 `ask` 仍只提供读取和 Bash。

## 开发方向

下一步接入日常编辑、对话历史和中断续接。CI 只使用模拟模型和临时凭据，不访问付费模型服务。

[MIT License](LICENSE)
