# Formlight Agent

[![CI](https://github.com/Rukkhadevata123/formlight-agent/actions/workflows/ci.yml/badge.svg)](https://github.com/Rukkhadevata123/formlight-agent/actions/workflows/ci.yml)

Formlight Agent 是用 C# 编写的编程助手。通过本机 Blazor 页面选工作区和模型，让模型查阅项目、修改文件、运行测试。命令、补丁和测试结果保存在本机，关闭页面后可以回到同一段对话。

[Web 使用指南](docs/usage.md) · [模型与凭据](docs/configuration.md) · [脚本与 CLI](docs/cli.md) · [调用链](docs/architecture.md) · [测试与回放](docs/testing.md)

![本机 Web 的工作区、模型选择和新对话](docs/images/welcome.png)

## 先离线跑一次

准备 .NET 11 SDK 和 Git。在空的父目录检出两个同级仓库。Agent 直接引用 [Formlight Execution](https://github.com/Rukkhadevata123/formlight-execution)，无需启动 MiniMcp。已有检出时先核对 [CI 指定的提交](.github/workflows/ci.yml)，保留自己的工作区。

```sh
git clone https://github.com/Rukkhadevata123/formlight-agent.git
git clone https://github.com/Rukkhadevata123/formlight-execution.git
git -C formlight-execution checkout --detach 327a093a642b6d11fa2a68272b8f18cf30c4b2f6
cd formlight-agent
dotnet build Formlight.Agent.slnx -c Release
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- --replay MixedBatch
```

`MixedBatch` 用模拟模型读取三个内存文件。中间一个文件不存在，另两个读取结果仍然会交给下一次模型请求。看到 `Turn Completed (model requests: 2)` 即为通过。无需 API Key。

## 在本机打开 Web

Windows x64 使用 Git for Windows，Linux x64 需要 Bash、Git 和 `/usr/bin/setsid`。把示例路径换成一个允许发给模型的项目绝对路径，建议先用临时副本。

```sh
dotnet run --project src/Formlight.Agent.Web -c Release --no-build -- --root /path/to/project
```

1. 打开 `http://127.0.0.1:8811`，用终端输出的访问码登录。
2. 在「模型提供方」添加支持 Responses 流式工具调用的服务，核对基址、模型 ID、密钥和预算。保存配置不会请求模型。
3. 选「问答」，试着问「请找出程序入口和测试命令，给出文件路径与行号」。展开工具结果，核对模型引用的文件。

**发送真实问题会消耗 API 额度。** 提供方会收到提示词、历史片段和工具返回的源码。问答模式也能运行 Bash，拥有当前账号的文件与网络权限。请先阅读[工作区和数据边界](docs/usage.md)。

使用脚本时可让 CLI 每次推进一轮。如果目录已由 [MiniMcp](https://github.com/Rukkhadevata123/formlight-minimcp) 占用，可以通过 [CLI 的 Local 连接](docs/cli.md)复用服务。Web 只使用本机执行库。

[MIT 许可证](LICENSE)
