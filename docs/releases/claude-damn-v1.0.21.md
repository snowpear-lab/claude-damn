## 升级后请重新启动 Claude

独立网关改用 HTTP CONNECT 代理，让本地 Code 会话也能走网关。**升级后请完全退出 Claude，再从 claude-damn 安全启动。**

## 独立网关

- 支持 Claude Desktop 内置的 Claude Code，并将其纳入 WFP 限制。独立安装的命令行工具不在此范围内。
- 支持由 Claude 启动的 Git for Windows 通过 HTTPS 访问仓库，仅限 TCP 443。不会修改 Git 全局或仓库配置。Git 的 SSH 连接不在转发范围内。
- 内置 Code 更新后，网关会暂停转发、重建 WFP 规则并重新核验出口。通常每 5 秒检查一次，**新版本在被发现前可能尚未受 WFP 限制**。重建失败时保持阻断并稍后重试。
- 上游短暂超时或网络出错时，先暂停转发并立即复核一次，减少误报。直连策略、握手拒绝、证书错误或不合规出口不会走快速重试。
- 流量卡区分单条连接异常、网关暂停和全局阻断，并显示断开原因和活跃连接数。
- 支持移到其他磁盘的 MSIX 版 Claude。

## 启动与更新

- 移除新版 Claude 拒绝的启动参数。启动后会等待主窗口出现，进程提前退出时显示退出码。
- 下载更新包时显示进度，可随时取消。连接中断后自动续传，最多重连两次。新的下载功能从下一次更新开始生效。

## 更新方式

已有用户点击「检查更新」，允许重启管理员助手，完成后运行一次「完整检查」。首次安装请下载[标准版](https://github.com/snowpear-lab/claude-damn/releases/tag/claude-damn-v1.0.21)的 Windows x64 压缩包，并使用同页的 `SHA256SUMS-release.txt` 校验。

详细范围和限制见[独立网关说明](https://github.com/snowpear-lab/claude-damn/blob/claude-damn-v1.0.21/docs/Claude独立网关.md)。
