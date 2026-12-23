## 自动配置 T3 Code

从首页点击「接入 T3 Code」或「启动 T3 Code」时，claude-damn 会检查 Claude 提供方。缺少设置时会列出要改的内容，确认后自动完成，最后只需在 T3 Code 里登录 Claude 账号，再新建会话。使用前请先启用独立网关。

- 自动写入网关代理变量。选择「仅保护 T3 Code」时，还会准备专用程序，为每个提供方设置独立配置目录，关闭用量访问，并移除会改变账号或接口地址的变量。
- 尚未开启 CLI 防护时，默认使用「仅保护 T3 Code」，终端里的 `claude` 不受影响。
- 如果已开启全部 CLI 防护，而 Claude 用户设置的接口地址指向本机中转，确认后会改为「仅保护 T3 Code」。**终端里的 `claude` 恢复原有连接，不再受网关保护**，确认框中会说明。
- 首次使用独立配置目录时，每个 Claude 提供方都需要登录，旧会话可能无法继续。

修改前会在同一目录备份 T3 Code 的原设置。Codex 等其他提供方保持不变，程序不会读取或复制登录凭据。设置文件无法解析，或 Claude CLI 处于阻断状态时，不会修改 T3 Code。恢复方法见[使用说明](https://github.com/snowpear-lab/claude-damn/blob/claude-damn-v1.0.24/docs/Claude独立网关.md#自动配置-t3-code)。

「关闭 Claude CLI 用量统计和错误上报」开启后，也会在下次从首页启动 T3 Code 时写入 Claude 提供方。关闭该选项后，需要手动移除两个 `DISABLE_` 变量。

## 更新方式

请先保存工作并退出 Claude 和独立 CLI。在 claude-damn 中点击「检查更新」，允许重启管理员助手。更新后如果独立网关没有运行，请在首页点击「重启独立网关」，再运行「完整检查」，通过后启动 Claude。已有的阻断仍需手动复查解除。

首次安装请下载[标准版 Windows x64 压缩包](https://github.com/snowpear-lab/claude-damn/releases/tag/claude-damn-v1.0.24)，使用同页的 `SHA256SUMS-release.txt` 核对文件。旧版兼容通道会自动匹配原安装目录。
