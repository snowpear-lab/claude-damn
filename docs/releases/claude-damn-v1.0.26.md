## 启动 T3 Code 时检测登录并打开官方登录

使用「仅保护 T3 Code」时，从首页点一次「配置并启动」或「启动 T3 Code」，就能依次完成配置、网关检查、Claude 登录和打开 T3 Code。

- 启动前检查每个已启用的 Claude 提供方是否登录。未登录时打开 Claude 官方登录窗口和浏览器，在网页中授权后自动完成，再次通过网关检查后打开 T3 Code。
- 网页要求粘贴授权码时，请把完整内容粘贴到登录窗口。格式不对时窗口会说明原因，可以重新输入。
- 选择「暂不登录」或登录没有完成时，仍会打开 T3 Code，方便使用其他提供方。首页会显示「未登录」和「登录并启动」。
- 登录流量经过独立网关，并使用该提供方的独立配置目录。claude-damn 只读取是否已登录，不读取授权码和登录凭据。
- 遥测和 UDP 防护的状态文案改为「遥测拦截已核验」「网关已限制 UDP」等说法，避免与 Claude CLI 被阻断混淆。

在 T3 Code 中开启 Usage access（用量访问）后，首页会回到「待配置」。下次从首页启动时，确认后会重新关闭它，不影响已登录的账号。详见[自动配置 T3 Code](https://github.com/snowpear-lab/claude-damn/blob/claude-damn-v1.0.26/docs/Claude独立网关.md#自动配置-t3-code)。

## 更新方式

请先保存工作并退出 Claude 和独立 CLI，在 claude-damn 中点击「检查更新」，允许重启管理员助手。更新后如果独立网关没有运行，请在首页点击「重启独立网关」，再运行「完整检查」。已有的阻断仍需手动复查解除。

首次安装请下载[标准版 Windows x64 压缩包](https://github.com/snowpear-lab/claude-damn/releases/tag/claude-damn-v1.0.26)，使用同页的 `SHA256SUMS-release.txt` 核对文件。旧版兼容通道会自动匹配原安装目录。
