# CLI 与自动化

先按 [README](../README.md) 完成 Release 构建。以下命令从 Agent 根目录执行。交互使用 [Web](usage.md)，CLI 适合让脚本推进一轮、检查历史或回放测试。

## 本机工作区

普通 `ask` 和 `edit` 允许模型按需[检索历史](usage.md#选择后续上下文与查找旧依据)。同一个设置目录下，CLI 沿用 Web 保存的上下文选择。通过 MiniMcp 无法核对物理目录时，模型只能检索当前对话。

```sh
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- providers
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- ask --provider sample --root /path/to/project "哪个测试覆盖发布冲突？请给出路径、行号和断言。"
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- edit --root /path/to/worktree "修复失败的测试，运行相关用例，说明改动和结果。"
```

`providers` 只列出[提供方配置](configuration.md)的公开信息。`ask`、`review` 和 `edit` 会请求真实模型并消耗额度。问题放在选项之后，作为一个参数传入。省略 `--root` 时使用 CLI 进程的当前工作目录，建议传入绝对路径。问答也能运行 Bash，编辑另有补丁工具。后台任务仅在 Web 提供。

三种模式都能使用 [工作区搜索](usage.md#搜索当前工作区) 查找文件和文本，也可以用 [`read_output`](usage.md#补读长日志和差异) 补读本轮已保存的结果。标准错误里的 `source` 指向原回执，随后是字段和本页区间。`truncated=True captureIncomplete=False` 表示本机从输出流补齐了标准回执。编辑时可分别核对提交前发给模型的预演差异范围和执行端版本检查。

用 `--provider ID --model MODEL_ID` 选择连接下的模型。省略 `--model` 时，显式选择提供方会使用其主模型，续接同一对话时默认沿用上轮模型。`--effort high` 在本轮指定已配置的等级，`--effort omit` 省略服务端推理参数。没有传 `--effort` 时使用模型配置的默认值。`providers` 每个模型返回一项，`primary` 标记主模型，`isDefault` 标记全局默认项。

如果 Web 正在使用目标工作区，可以等待该目录的轮次和后台任务结束，或改用独立 worktree。请勿让并行脚本修改同一份文件。

CLI 返回 `0` 表示这一轮收到了完整回答。测试失败时模型也可以正常回答。标准错误中的 `Evidence` 汇总补丁、标记为验证的前台命令及跳过的操作。脚本可通过 `history CONVERSATION_ID` 查看 `result.evidence` 中的 `commits`、`passed`、`failed`、`pending` 和 `skipped`，再核对 `result.steps[].exchanges` 中的命令、结果及实际产物。没有验证记录时，零项失败也不能算作通过。

本机 `ask`、`review` 和 `edit` 与 Web 共用[规则和技能目录](usage.md#项目指令与技能)。标准错误按请求列出 `global/AGENTS.md`、`project/AGENTS.md`、`skill index` 及已读资料的来源和估算用量。需要自动化核对时，查看 `history` 的 `result.diagnostics.requests[].input.parts[]` 中的 `origin`、`tokens` 和 `note`。未选中的技能正文不会进入请求。

[运行偏好](configuration.md#运行偏好)与 Web 共用。CLI 在标准错误中列出用户和工作区覆盖及预算调整。用 `history` 查看每一轮的 `settings`，其中 `name`、`value`、`source` 和可选的 `adjustment` 分别给出字段、生效值、来源和调整原因。历史只记录是否有额外的摘要要求。

## 联网查资料

`--provider` 选择聊天模型的提供方，`--web` 选择本轮的 DeepSeek 凭据。两个参数都使用配置里的提供方 ID。假设你已配置 `sample` 和 `deepseek`，可运行以下命令。

```sh
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- ask --provider sample --web deepseek --root /path/to/project "查阅 DeepSeek 官方 Search API 文档，核对 count 的范围并附上出处。"
```

`ask`、`review`、`edit` 均支持 `--web`。启用后，DeepSeek 收到模型生成的搜索词和公开网址。标准错误单列搜索、读取、复用、费用估算和实际来源，标准输出保留回答。下一轮需显式再次开启。详见[联网查资料](usage.md#联网查资料)。

## 计划模式和目标

```sh
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- plan --root /path/to/project "先调查并列出验收清单"
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- goal CONVERSATION_ID
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- edit --root /path/to/project --resume CONVERSATION_ID --approve-plan VERSION "核对状态并实施"
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- goal CONVERSATION_ID pause VERSION
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- goal CONVERSATION_ID clear VERSION
```

`goal` 是本机离线命令，返回计划版本、任务步骤、剩余预算和工作区绑定。每次实施都需要传入当前版本；暂停、清除、模型更新和新的实施轮次会使旧版本失效。计划支持附件和历史检索，不提供 Bash、补丁、后台任务或联网。真实 `plan` 与 `edit` 仍消耗模型额度。缺少可验证目录身份时不授予计划编辑。参见[计划模式](usage.md#计划模式与跨轮目标)。

## 主动提问

`ask`、`plan` 和 `edit` 中遇到阻塞问题会结束本轮并报告等待状态（退出码 3），不会持续占用模型请求等待输入。标准错误给出对话、轮次、问题 ID 和选项。使用相同的设置目录查询问题并登记一次答复或取消：

```sh
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- question CONVERSATION_ID
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- question CONVERSATION_ID TURN_ID QUESTION_ID answer "OPTION_OR_TEXT"
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- question CONVERSATION_ID TURN_ID QUESTION_ID cancel
```

然后用原有的 `--resume` 继续；已有目标的编辑仍需要当前计划版本。后台作业及其自动续接仅由 Web 宿主管理。

## 只读审查

```sh
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- review --root /path/to/project
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- review --root /path/to/project --commit HEAD "重点核对取消和清理"
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- review --root /path/to/project --base main "检查这个分支引入的行为变化"
```

默认包含未提交改动和未跟踪文本。`--commit` 与 `--base` 互斥。可省略问题，范围和工具限制见[只读审查](usage.md#只读审查)。只支持本机 Git 根目录。没有可审查差异时退出码为 `1`，不发送模型请求。`--reviewed` 只用于确认上轮未知的操作结果。

标准输出是按严重程度排列的报告，退出码 `0` 只表示收到了有效报告。标准错误列出实际基准、文件和省略项。`history` 中的 `review` 保存这份范围，问答和编辑的 `result.changes` 保存[轮初与轮末状态](usage.md#核对-git-变更)。`verifiedPatch` 对应复核时仍吻合的本轮补丁编号。脚本处理历史时请保护其中的源码片段。

## 附加文件与图片

```sh
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- ask --root /path/to/project --file "src/应用 入口.cs:12-20" --file README.md --image /path/to/screen.png "对照截图核对启动代码。"
```

`ask`、`review` 和 `edit` 支持重复传入这些选项。每轮最多 6 段文件、3 张图片。`--file` 使用目标工作区的相对路径，支持全文、单行 `:12` 或行范围 `:12-20`。超出可读范围时整条请求会被拒绝。即使通过 MiniMcp 工作，`--image` 也从运行 CLI 的本机读取，路径相对于进程当前目录或使用绝对路径。CLI 发送原始 PNG，请自行检查图片内容和元数据。每张图最多 4 MiB、单边 4,096 像素、1,200 万像素，模型必须声明 `text,image`。

标准错误列出本轮附件说明。可以用 `history` 查看 `attachmentLabels`。续接时如需原图或代码片段，请重新传入相应选项。

## 查询目录与使用预设

```sh
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- models sample --refresh
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- models sample
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- ask --provider sample --preset code-review --root /path/to/project "检查测试覆盖情况"
```

将 `sample` 换成实际提供方 ID。第一条命令请求服务端目录，第二条只读本地缓存，没有记录时返回 `null`。自定义配置时在末尾加 `--settings PATH`。刷新会更新配置文件，已运行的 Web 请从页面内刷新，避免两个进程同时修改配置。

`providers` 列出已配置的模型和预设。通过 `--model ID --preset NAME` 选择附加模型的预设，省略模型时选用当前模型。未指定新选择时，优先使用对应角色，未配置角色则续接原模型及预设。显式 `--effort` 仅覆盖当轮。跨提供方发送历史需 `--allow-history-transfer`，包括独立摘要模型。标准错误分开列出本轮与整段对话中已知的估算、回报金额和未知次数。费用规则见[配置说明](configuration.md#费用)。

## 个性化规则、技能与命令

```sh
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- ask --root /path/to/project --rule-path src/module.cs --skill check-build "核对模块构建。"
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- ask --root /path/to/project --preview-command '/explain "src/my file.cs"'
```

规则目标路径与技能选项可以重复传入，最多分别 32 项和 4 项。命令预览仅读取本机模板并输出展开文本，不需要模型调用，也不自动执行展开后的任务。

## 检查历史并继续

```sh
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- history
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- history CONVERSATION_ID
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- ask --root /path/to/project --resume CONVERSATION_ID "/compact 保留失败的检查、退出码和受影响文件"
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- ask --root /path/to/project --resume CONVERSATION_ID "上一轮还缺哪项验证？"
```

`/compact` 是可选的独立请求，使用本轮选择的模型，标准输出为摘要。标准错误记录覆盖范围，历史里的 `result.steps[].compaction` 保存成功标记与独立保留的事实。自动压缩与正常问答共用请求上限。详见[压缩长对话](usage.md#压缩长对话)。

用标准错误中显示的实际 ID 替换占位符。`history` 每行输出一条 JSON（包含显示标题 `title`、`pinned` 与 `archived` 状态），无需模型密钥。指定对话后按新到旧列出完整轮次。若使用自定义配置，`history --settings PATH [ID]` 与 `history ID --settings PATH` 均可。重新选择同一工作区和本轮模式，程序会核对目录身份、Git 仓库和分支或分离提交。

续问时，标准错误中的 `History` 行列出历史输入的估算 token、所选轮次、工具回执数量和省略情况。历史中的文件内容与测试结果来自当时的工作区。

在同一个工作区运行 `ask --root /path/to/project --resume CONVERSATION_ID "继续"` 会使用新一轮预算。上次是 Git 审查时，单独的「继续」或 `continue` 会使用原比较方式重新取差异。需要改比较目标时用 `review` 明确指定。继续编辑仍需显式使用 `edit`。标准错误的 `Answer-only request` 说明进入总结的原因。

如果上一轮存在待核实的操作，先检查历史和磁盘。确认结果后才能使用 `--resume CONVERSATION_ID --reviewed TURN_ID`，在新问题里说明核实结果。程序保留旧记录，只执行新指令。

## 追问、引用、分叉和记忆

以下示例中的 `ID` 是 `history` 返回的对话 ID，轮次用从 1 开始的 `sequence`。第一条命令可在 Web 正在构建时执行。追问从本机历史取最近三轮的有限文字，跳过工作区和工具，单独报告费用。省略 `--resume ID` 可直接提独立问题。

```sh
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- ask --resume ID "/btw 这里的异步取消如何生效？"
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- ask --root /path/to/project --quote ID:2:answer:1-80 "解释这段回答。"
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- ask --root /path/to/project --resume ID --quote ID:1:tool:call-1:1-120 "结合这条工具输出继续排查。"
```

`--quote` 可在普通 `ask`、`review` 和 `edit` 中重复使用，最多 3 次，支持引用当前对话或其他对话中已保存的内容。将 `answer` 换成 `prompt` 可引用该轮问题，使用 `tool:CALL_ID` 可引用指定工具回执。最后两个数字是换行统一为 LF 后的 UTF-16 字符位置，从 1 开始且包含结束位置。省略 `:1-80` 表示全文，超过 4,096 个单元时请指定范围。

以下本机操作不请求模型，也不修改项目。使用自定义配置时把 `--settings PATH` 放在命令末尾。

```sh
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- fork ID 2
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- remember ID 2 conversation "示例使用 PowerShell。" --kind preference --path docs/usage.md
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- memories ID
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- memories ID --candidates
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- memory ID NOTE_ID --disable
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- memory ID NOTE_ID --enable --text "示例统一使用 PowerShell。"
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- forget ID NOTE_ID
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- rename ID "设计复盘"
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- pin ID
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- archive ID
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- restore ID
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- search "示例 源码" --limit 20
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- export ID --format jsonl
```

`fork` 输出新对话 ID，按正常方式在同一工作区续接。历史中的 `inherited` 记录来源和继承的回答。`remember` 输出记忆 ID，范围用 `conversation` 或 `workspace`，可选 `--kind fact|preference`、`--path PATH`（可重复，最多 8 个）和 `--disabled`。`memories` 在标准输出返回可用条目的 JSON 数组（含启用状态、类型、关联文件和核实时间），加 `--candidates` 在本机提取最新一轮的候选记忆（含去重计数、冲突与敏感提示），跳过无法核实的记忆文件时向标准错误输出提示。`memory` 支持按来源对话 ID 与记忆 ID 执行 `--text`、`--scope`、`--kind`、`--enable`/`--disable`、`--path`/`--clear-paths` 更新。`forget` 的第一个参数用来源对话 ID，第二个参数用记忆 ID。`rename`（传 `--clear` 恢复默认标题）、`pin`/`unpin`、`archive`/`restore` 原子更新独立元数据 `thread-meta`，不改动轮号；`search` 支持 `--conversation`、`--project`、`--active-only`、`--offset`、`--limit` 返回分页摘录；`export` 仅输出用户可见的允许字段（`--format markdown` 或 `jsonl`）。范围、失效复核、预算和删除规则见[项目记忆与来源管理](usage.md#项目记忆与来源管理)与[会话整理、全文检索与导出](usage.md#会话整理全文检索与导出)。

## 录制一轮并离线回放

仅在适合本机留存片段的任务中给 `ask` 或 `edit` 加上 `--record`。第一条会请求真实模型。将标准错误中的对话和轮次 ID 填入后两条命令。使用自定义配置时，三条都要指定同一路径。

```sh
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- ask --record --root /path/to/project "读取 guide.txt 的第二行"
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- recording CONVERSATION_ID TURN_ID
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- recording CONVERSATION_ID TURN_ID --delete
```

`recording` 每次请求输出一行 JSON。查看 `input.parts` 和 `excerpts` 对照输入来源与脱敏片段，`index` 从零开始。调用事件中的 `slot` 从 1 开始，在每次请求内配对调用和回执。普通文本和响应结束事件使用 0。

`Matched` 表示事件顺序、序号、工具名和状态匹配。`Interrupted` 表示流缺少结束事件，`Incomplete` 表示收到未完成或失败事件，`Mismatch` 表示调用与回执配对异常。回放用占位参数，不比对工具结果正文。同名、同状态的回执互换也可能匹配，实际执行结果仍看原回执。

回放与删除无需密钥或运行中的模型服务。`--delete` 仅移除本轮录制，保留对话与工具记录。已导出的副本需要单独处理。录制范围与限制见[网页说明](usage.md#录制与回放)。

## 已经在运行 MiniMcp

默认 CLI 包含 [MiniMcp 适配器](../src/Formlight.Agent.MiniMcp/MiniMcpClient.cs)。先在 [MiniMcp 最新稳定版](https://github.com/Rukkhadevata123/formlight-minimcp/releases/latest)（精确匹配提交见 [CI 工作流](../.github/workflows/ci.yml)）的 `Local` 模式登记 `sample/main` 并启动服务。`--project`、`--workspace`、`--minimcp-config` 必须一起使用，不能再传 `--root`。

```sh
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- ask --project sample --workspace main --minimcp-config /path/to/minimcp/settings.json "测试在哪里注册？"
dotnet run --project src/Formlight.Agent.Cli -c Release --no-build -- edit --project sample --workspace main --minimcp-config /path/to/minimcp/settings.json "用补丁修复拼写错误，再读取文件核对。"
```

`--minimcp-config` 指定服务端口和同目录的 `local-mcp-token`。`--settings` 仍指向 Agent 的模型配置。当前只连接本机回环地址，不支持 Cloudflare Access。客户端无法从项目 ID 判断实际根目录。续接前在服务端核对目录，沿用原连接参数，另加 `--resume CONVERSATION_ID --confirm-workspace`。

通过 MiniMcp 运行时，`find_files`、`search_text` 和 `--file` 都使用服务端的工作区。已知文件路径时，`--file` 直接按行读取，不需要先扫描项目。

全局指令和技能仍由 Agent 在本机加载。每轮开始时，CLI 通过当前工作会话的 `read_file` 尝试读取项目根的 `AGENTS.md`，文件缺失时可能在服务端留下失败记录。随后调用 `list_skills` 获取 `.agents/skills/` 的名称与说明。同名项目技能优先，模型可按需用 `read_skill` 读取正文，再读取同一技能的资料。目录发现不启动 Bash。具体限制见[指令与技能](configuration.md#全局规则与技能目录)。

若旧版 MiniMcp 缺少技能目录、工作区搜索或补丁预演版本字段，请先停服升级到与当前 CI 匹配的版本再使用原配置启动。Web 和传入 `--root` 的 CLI 都直接调用执行库，独立于 MiniMcp 版本。

## 退出码与本机打包

`ask`、`plan`、`review` 和 `edit` 的标准输出只写成功轮次的最终回答，诊断、用量和 ID 写入标准错误。退出码 `0` 表示本轮完成，`1` 表示失败、中断或超时，`2` 表示用法错误，`3` 表示本轮因阻塞主动提问进入等待，`130` 表示用户取消。自动化判断测试是否通过时，还要检查命令本身的退出码和实际产物。

CLI 与 Web 共用[时间预算和重试设置](configuration.md#时间预算)。标准错误显示请求编号、上限、阶段和已知的停止原因。重试记录区分 `HTTP 429` 和 `before send`（确认尚未交给传输层），列出实际等待毫秒数和是否启动重试。录制回放按请求列出 `httpStatus`、`retry`、用量、传输和批次状态。已保存的未完成回答可用 `history` 查看，自动化脚本仍只在标准输出中收到完整回答。

排查异常时先看 `result.stopReason`。限流为 `RateLimited`，服务报告失败为 `ProviderFailure`，服务主动提前结束为 `IncompleteResponse`，缺少结束事件为 `IncompleteStream`，连接中断为 `TransportFailure`。每项工具的执行状态、退出码和清理结果仍从该项回执读取。

只需本机执行时，可以发布不含 MiniMcp 适配器和 MCP SDK 的 CLI，用离线回放验证。

```sh
dotnet publish src/Formlight.Agent.Cli -c Release -p:IncludeMiniMcp=false --artifacts-path artifacts/local -o artifacts/local-cli
dotnet artifacts/local-cli/Formlight.Agent.Cli.dll --replay CompleteCall
```

完整选项见 [AskOptions](../src/Formlight.Agent.Cli/AskOptions.cs)，实测范围见[测试指南](testing.md)。
