# 第三方说明

Codex Token Monitor 是独立开发的非官方项目。代码与本仓库中的仪表图标、界面示意图按 [MIT 许可证](LICENSE) 提供。项目名中的 Codex 用于说明适配对象。相关产品名称与商标归各自权利人所有。

## 运行环境

监测器使用 Node.js 内置模块、Windows PowerShell、.NET Framework、WinForms 和 Windows UI Automation。Codex 桌面应用及其 CLI 由使用者另行安装。Windows 发行包内含本项目编译生成的 `CodexTokenMeter.exe`，不附带上述运行环境、第三方 npm 包或其他项目的可执行程序。

## 协议与设计参考

下列资料用于理解记录字段、交互方式和统计口径。项目自行实现日志读取、统计账本、窗口定位与侧面板。外部资料的许可条件以各自仓库为准。

| 主题 | 参考资料 | 许可说明 |
| --- | --- | --- |
| 用量与上下文 | [OpenAI Codex 协议](https://github.com/openai/codex/blob/main/codex-rs/protocol/src/protocol.rs) | [Apache-2.0](https://github.com/openai/codex/blob/main/LICENSE) |
| MCP 宿主扩展 | [OpenAI MCP Extensions](https://github.com/openai/mcp-extensions) | [Apache-2.0](https://github.com/openai/mcp-extensions/blob/main/LICENSE) |
| 侧面板交互 | [MCP Apps](https://github.com/modelcontextprotocol/ext-apps) | [上游许可说明](https://github.com/modelcontextprotocol/ext-apps/blob/main/LICENSE) |
| 输入框定位与分档显示 | [CodexStatusbar 的 ComposerDock](https://github.com/dongyue-19/codex-statusbar/blob/17f0ddd25512b9a823b56a37da325d36ca53971f/src/CodexStatusbar/ComposerDock.cs) | [MIT](https://github.com/dongyue-19/codex-statusbar/blob/17f0ddd25512b9a823b56a37da325d36ca53971f/LICENSE) |
| 会话指标展示 | [Codex Token HUD](https://github.com/drkang7/codex-token-hud) | [MIT](https://github.com/drkang7/codex-token-hud/blob/main/LICENSE) |
| 可见文字估速 | [Codex Token Speed](https://github.com/jhyjhy-cn/codex-token-speed) | [MIT](https://github.com/jhyjhy-cn/codex-token-speed/blob/main/LICENSE) |
| 轮数、步数与累计用量 | [DeepSeek Harness 会话统计定义](https://github.com/deepseek-ai/deepseek-harness/blob/master/packages/session/session-stats/src/types.ts) | [MIT](https://github.com/deepseek-ai/deepseek-harness/blob/master/LICENSE) |
| 逐请求与压缩用量 | [Codex Usage](https://github.com/SergiPantoja/codex-usage) | [MIT](https://github.com/SergiPantoja/codex-usage/blob/main/LICENSE) |

Windows 窗口辅助功能接口见 [Microsoft UI Automation 文档](https://learn.microsoft.com/en-us/dotnet/framework/ui-automation/ui-automation-overview)。
