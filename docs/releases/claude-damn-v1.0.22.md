## 独立网关减少误阻断

- 识别同一进程内部的 TCP 回环通信，核实两端、程序路径和用户身份。未知本机连接和外部直连仍会触发阻断。
- 已就绪的网关遇到出口 IP 探测 TLS 失败时，暂停转发并重新验证一次。证书、路由、出口和 WFP 检查仍须通过。
- 桌面端查询管理员助手超时或通信中断时，尝试一次暂停复核。复核失败仍会阻断。已中断的请求不会自动重放。

## 更容易定位阻断原因

- 网关页按原因汇总异常连接，最多显示 6 条进程、PID 和目标端口明细，隐藏外部 IP。运行日志记录分类数量。
- 完整检查恢复出口 IP 稳定性、时区、IPv6、WebRTC、Clash 规则、客户端语言和 ASN 共 7 项诊断。缺少探测数据时会提示未验证或告警，这些诊断不会单独触发阻断。

## 可选接入独立安装的 Claude CLI

- 终端和 T3 Code 使用的独立 Claude CLI 现在可以接入网关。**默认关闭**，升级不会自动改变现有 CLI 的网络设置。
- 开启前请阅读[支持的安装路径和代理配置](https://github.com/snowpear-lab/claude-damn/blob/claude-damn-v1.0.22/docs/Claude独立网关.md#独立安装的-claude-cli-与-t3-code)。启用后，未设置代理的 CLI 将无法联网，本机 HTTP MCP 和本机 API 中转也会受限。
- 终端可用 `claude-damn.Cli.exe claude [参数...]` 启动。T3 Code 需要在 Claude 提供方配置代理变量并新建会话。该开关只覆盖识别到的 CLI，T3 Code 自身和其他外部工具仍使用各自的网络设置。

## 更新方式

请先保存工作并退出 Claude。在 claude-damn 中点击「检查更新」，允许重启管理员助手。更新后运行「完整检查」，确认独立网关就绪再安全启动 Claude。已有的阻断锁仍需手动复查解除。

首次安装请下载[标准版 Windows x64 压缩包](https://github.com/snowpear-lab/claude-damn/releases/tag/claude-damn-v1.0.22)，使用同页的 `SHA256SUMS-release.txt` 核对文件。旧版兼容通道会自动匹配原安装目录。
