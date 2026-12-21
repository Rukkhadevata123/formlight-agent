# Formlight Agent

[![CI](https://github.com/Rukkhadevata123/formlight-agent/actions/workflows/ci.yml/badge.svg)](https://github.com/Rukkhadevata123/formlight-agent/actions/workflows/ci.yml)

Formlight Agent 是一个用 C# 编写的编程助手，当前实现了可以离线回放的 Agent 循环。脚本化模型先请求工具，收到结果后再生成回答。两个示例只读内存里的样例文件，无需模型密钥、网络或运行中的 MCP 服务。

日常交互界面规划为 Web。CLI 用于自动化检查和脚本回放，目前只接受两个固定场景。脚本可通过退出码判断整轮是否成功。成功返回 `0`，回放失败返回 `1`，用法错误返回 `2`，取消返回 `130`。

## 试试一批调用中有一项失败的情况

在 Windows 或 Linux 上安装 .NET 11 SDK，在仓库根目录运行以下命令。

```sh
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

## 一轮请求怎样执行

1. [模型接口](src/Formlight.Agent.Core/Model.cs)逐项交付文本和工具参数分片。[响应缓冲](src/Formlight.Agent.Core/ModelResponse.cs)按调用 ID 拼接，同一批次允许不同调用的分片交错到达。
2. [AgentLoop](src/Formlight.Agent.Core/AgentLoop.cs) 等待整次响应成功结束，才校验整批调用。参数已经是合法 JSON 时断流，仍然不会启动工具。
3. [工具接口](src/Formlight.Agent.Core/Tools.cs)把参数校验和执行分开。某项参数无效时，整批都不执行。已通过校验的批次按调用开始顺序执行，单项读取失败保留诊断。取消时保留已完成结果，运行中的操作收到取消信号，未开始的操作标为跳过。
4. 带着本轮历史再次请求模型。模型不再请求工具时完成本轮。默认最多请求模型 8 次，每次响应最多 32 个调用，文本、调用 ID、工具名和参数共用 256 Ki 个 UTF-16 代码单元的上限。

## 验证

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

## 开发方向

下一步用隔离的 [MiniMcp](https://github.com/Rukkhadevata123/formlight-minimcp) 实例验证真实工作区，再接入模型 API。计划让两个产品共用 `Formlight.Execution`，支持本机直接调用和通过 MCP 访问另一实例。当前 CLI 仅提供上面的离线示例，尚未接入真实模型、磁盘工具或 Shell。

[MIT License](LICENSE)
