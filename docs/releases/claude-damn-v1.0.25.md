## 减少打开文档和调试网页时的误阻断

- 从 Claude 打开 WPS、浏览器或编辑器后，这些窗口程序的联网活动不再计入 Claude 的连接检查。阻断 Claude 或切换账号时，claude-damn 也不会连带关闭这些程序。
- 用本机浏览器访问 Claude 启动的测试网页，或让 Claude 连接它打开的浏览器调试端口时，独立网关会识别这类本机通信。判断入站连接时会核对监听进程、地址和端口，避免把其他进程的出站连接误判为入站。
- 在编辑器终端里启动的独立 Claude CLI 按所选 CLI 防护范围处理。切换账号前，程序会再次核对待关闭进程的 Windows 会话、用户和程序路径。

Claude 直接启动的命令行工具、Git 和已识别的后台脚本宿主仍会接受检查。此次更新不改变 WFP 放行范围。详见[连接检查与异常详情](https://github.com/snowpear-lab/claude-damn/blob/claude-damn-v1.0.25/docs/Claude独立网关.md#连接检查与异常详情)。

## 更新方式

请先保存工作并退出 Claude 和独立 CLI，在 claude-damn 中点击「检查更新」，允许重启管理员助手。更新后如果独立网关没有运行，请在首页点击「重启独立网关」，再运行「完整检查」。已有的阻断仍需手动复查解除。

首次安装请下载[标准版 Windows x64 压缩包](https://github.com/snowpear-lab/claude-damn/releases/tag/claude-damn-v1.0.25)，使用同页的 `SHA256SUMS-release.txt` 核对文件。旧版兼容通道会自动匹配原安装目录。
