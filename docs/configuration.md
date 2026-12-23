# 模型、凭据和用量

Web 与 CLI 默认共用一份 [ProviderCatalog](../src/Formlight.Agent.Models/ProviderCatalog.cs)。它只支持 `responses` 协议。提供方需支持流式 Responses 请求和函数工具调用，只有 Chat Completions 接口的服务无法直接使用。

## 从页面添加

从「模型提供方」填写 ID、HTTPS API 基址、模型 ID 和 API Key。首次添加的配置自动成为默认项。后续可以切换、设为默认、换密钥或删除。保存本身不会向模型发请求，密钥框提交后清空。若手工修改配置文件，请重启 Web。

- 提供方 ID 为 1 到 48 个英文字母、数字、连字符或下划线。模型 ID 由提供方指定，不含空白。
- 填写 API 基址，SDK 会在基址下请求 `responses`。不要在 URL 中放入账号、密钥、查询参数或片段。
- CLI 的 `--provider ID` 优先于上轮选择和全局默认项。选中的配置不存在或连接失败时，程序会停止，避免把请求悄悄发给另一个服务。

在「模型与思考」中添加同一连接下的其他模型，或调整每个模型的可选等级和默认值。它们共用 API 基址、密钥与请求预算。首次添加的模型是该连接的主模型。已发出的轮次保持原配置。

OpenAI、DeepSeek 官方地址有可编辑的候选档位，具体模型可能只支持其中一部分。自定义地址可以手工声明。输入区的覆盖只影响本轮。选择「省略参数」会省略 `reasoning.effort`，而 `none` 会显式发送该值。自定义模型没有声明档位时不显示等级选择器。

## 手动配置

Windows 默认文件为 `%LOCALAPPDATA%\Formlight.Agent\settings.json`。Linux 默认使用 `$XDG_DATA_HOME/Formlight.Agent/settings.json`，通常在 `~/.local/share` 下。两个宿主都可以传入 `--settings PATH`，要共享配置和历史请传入同一个绝对路径。这个文件与 MiniMcp 的服务配置各自独立。

以下为示例，在工作区外的私有目录保存。把基址、模型和文件名换成实际值，不要将密钥写进仓库。

```json
{
  "defaultProvider": "sample",
  "providers": {
    "sample": {
      "protocol": "responses",
      "endpoint": "https://provider.example/v1",
      "model": "<model-id>",
      "efforts": "none,low,high",
      "reasoningEffort": "high",
      "additionalModels": {
        "<another-model-id>": { "efforts": "low,high", "reasoningEffort": "low" }
      },
      "apiKeyFile": "<private-key-file>",
      "maxRequests": 6,
      "maxEditRequests": 12,
      "maxInputTokens": 272000,
      "maxOutputTokens": 128000
    }
  }
}
```

`apiKeyFile` 指向只含密钥的文件，可以是绝对路径或相对配置目录的路径。可选的 `reasoningEffort` 依服务端支持的取值设置。每项只能使用一种密钥来源。

| 密钥来源 | 保存方式 |
| --- | --- |
| Windows 网页保存 | `protectedKey` 使用当前用户的 DPAPI 保护，并绑定提供方 ID 和端点。切换账号或更换端点时重新录入 |
| Linux 网页保存 | 显式同意后在 `credentials/` 新建权限为 `0600` 的独立明文文件 |
| 手工指定文件 | Windows 和 Linux 均可使用 `apiKeyFile`。自行限制已有文件的访问权限。删除提供方或更换密钥不会删除原有独立文件 |

[凭据实现](../src/Formlight.Agent.Models/ProviderCredentials.cs)与[输出过滤](../src/Formlight.Agent.Models/OutputRedactor.cs)只能保护各自处理的内容。**历史、日志、补丁备份和产物可能含有明文源码或秘密。** 它们位于配置旁的 `conversations/`、`conversations/.jobs/`、`recovery/` 等目录。使用 MiniMcp 执行时，补丁由该服务保存。对外分享前逐项检查，避免把凭据放进问题、命令和输出。

## 三种容易混淆的限制

| 范围 | 当前规则 |
| --- | --- |
| 单次模型请求 | `maxInputTokens` 默认 272,000，`maxOutputTokens` 默认 128,000。两项均为正整数，输出不超过 128,000，合计不超过 400,000。按实际提供方能力调低 |
| 一轮对话 | `maxRequests` 是通用上限，默认 6。`maxEditRequests` 可单独覆盖编辑模式。两项均为 2 到 32 的整数，最后一次仅用于总结，模型可以提前回答 |
| 跨轮续接 | 新请求使用最近至多 8 轮的历史片段，总计最多 12 Ki 个 UTF-16 代码单元。本地历史仍保留完整的轮次记录和当时获得的工具结果 |

在「模型提供方」中点击「预算」，填写通用上限和可选的编辑上限。示例中问答最多 6 次、编辑最多 12 次。编辑上限留空、配置中省略该字段或设为 `null` 时，编辑沿用通用上限。两种模式初始均为 6 次。同一提供方的模型共用这些设置。保存只影响随后开始的轮次，当前轮和历史记录保留原上限。CLI 的 `providers` 显示两项配置，`ask` 和 `edit` 启动时在标准错误中打印本轮生效值。

**给编辑任务留出验证机会。** 一个请求可以返回多项工具调用。默认 6 次请求最多安排 5 批工具，末次只总结。补丁预演和提交必须在不同请求中完成，因此设为 2 次时只能预演，至少 3 次才有机会写入。若要让模型根据提交回执再决定如何编译或修复，还要为这些操作留出请求。提高上限可能增加用量和费用，程序仍会在模型给出完整答案时提前结束。

[输入估算](../src/Formlight.Agent.Models/InputTokenEstimate.cs)使用 Microsoft.ML.Tokenizers 的 `o200k_base` 词表，在本机估算指令、工具定义、输入、工具回包和续接项。`max_output_tokens` 会传给提供方，包含计入输出的推理 token。实际计数以服务端返回为准。

**输入超限时**，普通请求在本机停止，保留工具调用与回包的配对关系。仅在最后一次独立总结中，如果有补丁预演，程序会把补丁参数正文替换成 `patchOmitted` 和原始 UTF-8 字节数 `patchBytes`，重新估算一次。仍超限就停止发送。这个过程不增加 API 调用，也不改本机历史。提高 `maxRequests` 不会扩大单次输入预算。

网页显示的「输入预算」使用单次估算值除以该次输入上限。估算分类包括指令、工具定义、独立工具结果以及消息与续接。末次总结中打包进消息的工具证据归入消息。整轮累计另列，重复使用的上下文可能多次计费，不能用累计值推算窗口占用。服务端未给出完整用量时，页面会提示。SDK 无法可靠区分细分计数的缺省与零，缓存读写和输出中的推理用量仅显示正值。修改预算从下一轮生效，无需重填密钥。

请求诊断保留数值、耗时和提供方公开的显示内容，不保存原始请求体或加密续接项。每次请求的公开思考文本和摘要各自最多保留 16 Ki 个 UTF-16 代码单元，超出会标明截断。披露这些内容的范围取决于服务和模型。分享历史时也应检查这些字段。

## 时间预算

在 Web 的「模型提供方」里打开用量和时限设置，或在对应提供方的配置对象内填写可选的 `timeouts`。所有模型共用该提供方的时限，Web 和 CLI 在每轮开始时读取。每项可设 1 至 86,400 秒，先触发的限制生效。

| 字段 | 默认秒数 | 计时范围 |
| --- | ---: | --- |
| `timeouts.turnSeconds` | 1800 | 进入模型循环到本轮结束，包括工具执行。到期后仍需等待运行中的操作清理 |
| `timeouts.requestSeconds` | 600 | 单次模型请求，从准备输入到读取响应结束 |
| `timeouts.idleSeconds` | 180 | 等待模型进展。非空正文、公开推理增量、工具调用起止和非空参数片段会重置计时，空事件和心跳不会 |

调整时限不会增加模型请求次数，也不会修改 Bash 的超时。提高上限可能增加费用。连接失败或上游提前终止时，程序不会自动重试。
