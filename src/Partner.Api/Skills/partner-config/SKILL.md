---
name: partner-config
description: 说明 Partner 的配置文件、数据目录、设置参数及生效方式；用户询问或需要读取、解释、排查、修改 Partner 自身配置时使用
---
# Partner 软件配置

用于回答 Partner 桌面软件自身的数据位置、设置含义和配置问题。用户只是在 Partner 中处理与软件配置无关的一般任务时，不要使用本技能。

## 默认访问范围

- 查询实际目录时调用 `partner_config`，传入 `{"section":"paths"}`。它返回安装目录、工作区、配置目录、配置文件及其存在状态、实际引擎目录和桌宠资源目录。API 的第一个启动参数可以覆盖默认工作区。
- 用 `partner_app_list` 和 `partner_app_read` 查看安装目录中的文件。相对路径从安装目录起算。用 `partner_config` 读取工作区的运行配置，传入对应配置组，例如 `{"section":"model"}`。模型结果提供 `saved` 设置和 `environmentKeysSet`，用于确认环境变量是否已填写。API 密钥和服务令牌以是否已设置表示。
- 这些工具默认可用且只读。用户要求更改配置时，提供对应设置页面和需要修改的字段，不替用户提交变更。不要建议直接改写 `runtime.json` 或建议重启。若用户明确询问手工编辑，说明手工编辑会绕过设置校验，也可能与进程内缓存值脱节。

## 目录速查

桌面版默认位置以 `%LOCALAPPDATA%\Partner` 表示；`%LOCALAPPDATA%` 通常展开为 `C:\Users\<用户名>\AppData\Local`。

| 位置 | 用途 |
| --- | --- |
| `%LOCALAPPDATA%\Partner\workspace\settings\runtime.json` | 用户可编辑的运行设置，JSON；设置界面保存到这里 |
| `<app>\api\` | 安装版 API 程序，与桌面壳一起发布 |
| `<app>\engines\` | 本地语音引擎默认目录；自定义路径保存在 `<workspace>\local-engines-root.txt` |
| `<workspace>\skills\<技能 ID>\SKILL.md` | 用户创建或上传的技能及其说明；停用列表在运行设置中 |
| `<workspace>\session\events.jsonl` | 会话事件记录 |
| `<workspace>\queue\items.jsonl` | 输入队列记录 |
| `<workspace>\memory\memory.db` | 记忆 SQLite 数据库 |
| `<workspace>\memory\backups\` | 记忆数据库备份 |
| `<workspace>\scheduler\` | 定时任务及发放记录 |
| `<workspace>\media\` | 对话附件 |
| `<workspace>\voices\` | 上传的 TTS 参考音频 |
| `<workspace>\agents\` | 子助手任务日志与独立会话 |
| `<workspace>\services\<服务 ID>\` | 各外部记忆服务的数据 |
| `%LOCALAPPDATA%\Partner\pet\` | 桌宠核心程序与导入的模型资源 |
| `%LOCALAPPDATA%\Partner\partner-api.log` | 默认 API 日志 |

## 运行设置字段

运行设置的主要配置组如下。JSON 属性采用 camelCase。

| 配置组 | 用途与生效要点 |
| --- | --- |
| `input` | `enabled` 和 `deviceId` 控制语音输入。`silenceThreshold` 是 RMS 静音阈值。`wakeTimeoutMs` 是唤醒后开始说话的等待期，`utteranceGapMs` 是结束整次发言的静音时长，`sentenceGapMs` 在 `asrStream` 启用时分句。`windowSeconds` 是录音窗口，`wakeTone` 是唤醒提示音，`bargeIn` 允许说话打断朗读 |
| `output` | `enabled` 和 `deviceId` 控制朗读和播放设备。`voice`、`speed`、`sampleRate` 是播放设置，`gapMs` 和 `drainMs` 为间隔及尾音缓冲。`muteDuringTts` 控制读出时的输入静音，`maxSplitChars` 与 `minSentenceChars` 控制朗读分段 |
| `asr` | `baseUrl`、`protocol`、`model`、`language` 指定识别接口、模型和语言。`connectTimeoutMs`、`readTimeoutMs` 是连接和读取超时，`sampleRate` 为音频采样率（Hz） |
| `tts` | `baseUrl`、`protocol`、`model`、`voice`、`speed`、`lang` 指定合成服务及生成参数。`speakerRefPath` 和 `speakerRefText` 是克隆用参考音频和转写。`timeoutSeconds`、`chunkMs` 和 `sampleRate` 控制超时、音频块长度和采样率 |
| `local` | `local.tts` 与 `local.kws` 各自有 `enabled`、`command`、`arguments`、`workingDirectory`、`port` 和 `readyTimeoutSeconds`。启动时会展开 `{port}`。`local.kws.keywords` 是本地唤醒词列表 |
| `model` | `protocol` 为 `openai` 或 `anthropic`。`baseUrl`、`model`、`timeoutSeconds`、`contextTokens`、`maxTokens`、`supportsImages`、`promptCache`、`reasoningEffort`、`reasoningGears` 和 `reasoningLabels` 分别指定接口、模型、超时、窗口和推理行为。`PARTNER_LLM_BASE_URL`、`PARTNER_LLM_MODEL`、`PARTNER_LLM_PROTOCOL` 与 `PARTNER_LLM_API_KEY` 是模型环境变量。工具只表示每个环境变量是否已设置，不返回变量值。API Key 不返回明文 |
| `desktop` | `enabled` 开启桌面控制，`execEnabled` 单独开启命令执行。`approval` 为 `all`、`dangerous` 或 `none`。`leaseTtlMs` 是观察租约的基础有效期，`allowedWindowTitles` 匹配窗口标题子串，`inputMode` 为 `foreground`、`auto` 或 `background` |
| `mcp` | `enabled` 控制 MCP。`servers` 的 `name`、`command`、`arguments`、`workingDirectory` 定义进程，`startTimeoutSeconds` 和 `callTimeoutSeconds` 定义超时，`allowedTools` 列出免审批的 MCP 工具 |
| `skills` | `disabled` 是已停用技能 ID 列表，技能正文保存在技能目录，不在 JSON 内 |
| `memory` | `embeddings` 开启本地哈希向量记忆检索；默认关闭，开启后于数据库下次打开时生效 |
| `agents` | `main.prompt` 定义主助手提示词。`subAgents` 按 `scenario` 分工，`enabled` 控制可用性，`prompt` 可覆盖该场景的默认提示词，`maxRounds` 与 `maxSteps` 限制任务执行，`model` 为空时跟随主模型 |
| `services` | `instances` 保存记忆代理服务。实例的 `port`、`protocol`、`model` 面向本地客户端，`upstream.inherit` 决定是否沿用主模型。`recall` 控制注入的记忆及预算，`summary` 控制交互摘要的写回和等待时长 |
| `files` | `enabled` 和 `roots` 控制通用文件读取，`writeEnabled` 和 `writeRoots` 额外控制文件创建与编辑 |
| `web` | `enabled` 同时控制搜索和网页读取，`timeBudgetSeconds` 是从首个引擎结果开始计的时间预算，`maxResults` 限制合并后的结果数，`proxy` 是可选 HTTP(S) 代理，查询结果仅显示是否已配置，`engines` 是搜索引擎清单，每项含 `id`、`name`、`enabled`、`presetId` 和可选 JSON 查询映射字段 |
| `pet` | `enabled`、`alwaysOnTop`、`clickThroughTransparent`、`motionSound`、`scale` 控制桌宠。`activeModelId` 选模型，`idleMinSeconds`、`idleMaxSeconds`、`sleepAfterMinutes` 和 `greetingTimes` 控制空闲、睡眠及问候。`emotionCooldownSeconds`、`expressionHoldSeconds`、`fastDragPxPerSecond`、`emotions`、`profiles` 控制表情、交互阈值及模型动作映射 |

设置界面保存时，模型端点和 MCP 进程变化会重建消费者，文件权限会刷新工具，技能停用状态在后续轮次生效。`memory.embeddings` 在数据库下次打开时生效。JSON 格式无效时启动会采用安全默认值。`PUT /api/settings` 接受携带当前 `revision` 的完整设置文档。
