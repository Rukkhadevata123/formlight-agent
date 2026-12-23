# Formlight Agent

[![CI](https://github.com/Rukkhadevata123/formlight-agent/actions/workflows/ci.yml/badge.svg)](https://github.com/Rukkhadevata123/formlight-agent/actions/workflows/ci.yml)

Formlight Agent 是用 C# 编写的编程助手。通过本机 Blazor 页面选工作区和模型，让模型查阅项目、审查 Git 差异、修改文件或运行测试。命令、补丁和测试结果保存在本机，关闭页面后可以回到同一段对话。

[Web 使用指南](docs/usage.md) · [模型与凭据](docs/configuration.md) · [脚本与 CLI](docs/cli.md) · [调用链](docs/architecture.md) · [测试与回放](docs/testing.md)

需要查公开文档时，在「＋ → [联网查资料](docs/usage.md#联网查资料)」中单独选择 DeepSeek 凭据。联网默认关闭，只在本轮生效。聊天模型可以继续使用其他提供方。

![本机 Web 的工作区、模型选择和新对话](docs/images/welcome.png)

## 先离线跑一次

准备 .NET 11 SDK 和 Git。在空的父目录检出两个同级仓库。Agent 直接引用 [Formlight Execution](https://github.com/Rukkhadevata123/formlight-execution)，无需启动 MiniMcp。已有检出时先核对 [CI 指定的提交](.github/workflows/ci.yml)，保留自己的工作区。

```sh
git clone https://github.com/Rukkhadevata123/formlight-agent.git
git clone https://github.com/Rukkhadevata123/formlight-execution.git
git -C formlight-execution checkout --detach b5fc290b486c232906e1ba61c8eef5d59de6c0ec
cd formlight-agent
dotnet build Formlight.Agent.slnx -c Release
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- --replay MixedBatch
```

`MixedBatch` 用模拟模型读取三个内存文件。中间一个文件不存在，另两个读取结果仍然会交给下一次模型请求。看到 `Turn Completed (model requests: 2)` 即为通过。无需 API Key。

## 在本机打开 Web

Windows x64 使用 Git for Windows，Linux x64 需要 Bash、Git 和 `/usr/bin/setsid`。首次体验建议先用临时副本。

```sh
dotnet run --project src/Formlight.Agent.Web -c Release --no-build
```

1. 打开 `http://127.0.0.1:8811`，用终端输出的访问码登录。在「选择工作区」粘贴路径或浏览本机目录，核对路径和 Git 分支后确认。
2. 在「模型提供方」添加支持 Responses 流式工具调用的服务，核对基址、模型 ID、密钥和预算。保存配置不会请求模型。
3. 选「问答」，输入 `@` 选择文件，试着问「请找出程序入口和测试命令，给出文件路径与行号」。点击回答中带下划线的源码位置，核对模型引用的代码。

**发送真实问题会消耗 API 额度。** 提供方会收到提示词、[审查时选定的 Git 差异](docs/usage.md#只读审查)、[你附加的代码和图片](docs/usage.md#引用文件与添加图片)、[全局和项目指令、技能目录](docs/usage.md#项目指令与技能)、历史片段、你保存且在本轮生效的记忆和工具返回的内容。问答模式也能运行 Bash，拥有当前账号的文件与网络权限。请先阅读[工作区和数据边界](docs/usage.md)。

## 开始复盘或修改项目

- **查代码**时，可以边看回答边补充问题。Enter 追加到本轮，Alt+Enter 留到下一轮。点击状态栏查看各次请求的用量、耗时和工具结果。见[对话与诊断](docs/usage.md)。
- **临时追问**时，输入 `/btw 问题` 单独提问。用 `@` 引用其他对话的片段，或在已完成的回答下点「分叉」「记住」。见[对话与记忆](docs/usage.md#临时追问与对话分叉)。
- **审查代码**时，选「审查」，检查未提交改动、指定提交或相对分支的差异。模型只能读取证据。展开[审查范围](docs/usage.md#只读审查)核对基准和省略项，在[Git 变更](docs/usage.md#核对-git-变更)里区分原有改动、补丁和其他来源的差异。
- **改代码**时，选「编辑」，写清目标和验证命令。Agent 先预演补丁，再按预演时的文件版本提交。操作中断后先核对写入结果，见[补丁与恢复](docs/architecture.md)。
- **写脚本**时，用 CLI 每次推进一轮。目录已由 MiniMcp 占用时，可以通过 [CLI 的 Local 连接](docs/cli.md#已经在运行-minimcp)复用服务。请使用支持工作区搜索的 MiniMcp 2.4.0 或更新版本。Web 直接使用本机执行库。

Web 使用 Markdig 渲染回答，并从本地加载 [Highlight.js 11.11.1](src/Formlight.Agent.Web/wwwroot/vendor/highlight-LICENSE.txt)（BSD-3-Clause）。语法高亮脚本随源码提供。

[MIT 许可证](LICENSE)
