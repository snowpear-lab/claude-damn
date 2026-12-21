# Claude Desktop 独立网关

适合需要用单独上游访问 Claude Desktop、同时保持其他应用网络设置不变的 Windows 用户。独立模式不创建 TUN，不改系统默认路由、系统代理和 DNS，也不要求安装 sing-box。现有的[系统 TUN 模式](托管网关.md)仍可单独选择。

## 流量范围

安全启动会给 EXE 或 MSIX 传入 Chromium 的 SOCKS5 参数。受支持的 TCP 连接经过 `Claude Desktop → 127.0.0.1:37429 → 管理员指定的 SOCKS5 上游`。上游接收原始域名，网关不解密 HTTPS。外部浏览器、另装的 Claude Code、未纳入 Desktop 身份的工具和系统服务不在该转发范围内。

- WFP 对识别到的 Desktop 安装路径和 MSIX 包设置持久的 IPv4、IPv6 出站阻断。Helper 独占监听端口，动态会话仅放行到该端口的 IPv4 TCP。每次接入还会核对进程树、安装路径、当前用户和已建立 TCP 端点。关闭动态会话后，通用阻断仍保留。
- 独立模式使用应用代理和 WFP 访问限制，**未安装透明重定向驱动**。客户端忽略代理参数时，该连接会失败。UDP、QUIC、其他本机回环和直连均不放行。语音、视频、回调登录、本地 MCP 等功能可能受限。显式 IPv6 目标需要上游支持并在安装时使用 `-ForwardIpv6`。域名最终使用的地址族取决于上游解析。
- 不提供对 Windows DNS Client 代发查询的独立归属保证。仅检查客户端的代理路径，不承诺上游使用固定公网 IP。独立模式与指定出口签名证明、Clash 遥测阻断、系统 TUN 托管模式互斥。原有 TCP-only 额外防火墙策略若启用仍会检查。
- 独立模式使用专用检查。检查会核对 Helper、WFP、Windows 防火墙、已建立的端点、上游出口 IPv4 和配置的目标国家或 IP。出口由 Helper 通过同一个 SOCKS5 上游访问 Cloudflare trace 取得，轻量检查可复用同一网关会话 45 秒内的结果。该探测不计入流量卡。系统默认路由、全局 DNS、浏览器 ICE、TUN 分流、IP 质量等普通体检结果不代表这条路径，因此独立模式不运行整套 TUN 体检。

## 首次启用

1. 更新到同一版本的 App、Helper 和 CLI，完全退出 Claude。若之前启用了系统 TUN 托管模式，先执行 `gateway-disable`。不要指向网关自身或使用不受信任的代理端口。
2. 在更新包解压目录或仓库根目录用管理员 64 位 PowerShell 配置上游。示例假设本机有免认证 SOCKS5 服务监听 7890，请按实际地址替换。仅支持 `127.0.0.1` 或可信私网 IPv4。SOCKS5 本身不提供链路加密或服务端身份验证。

```powershell
.\install-gateway.ps1 -ClaudeOnly -Server 127.0.0.1 -Port 7890
```

3. 在「网络概览 → 流量路径」点击「启用独立网关」，确认后等待体检，再用「安全启动 Claude」。安装脚本只写入 `%ProgramFiles%\claude-damn\Gateway\gateway.json`，两种模式共用上游配置。请保持目录仅管理员可写。也可在安装目录执行以下命令。

```powershell
.\claude-damn.Cli.exe gateway-start --claude-only
.\claude-damn.Cli.exe gateway-status
.\claude-damn.Cli.exe checkdetail
.\claude-damn.Cli.exe gateway-flow
```

## 读懂流量路径

「网络概览」可见时每秒取样。上排灰点向右流动表示连接建立或上传，下排灰点向左流动表示下载。系统关闭动画时保留速率、方向箭头和静态圆点。趋势图显示最近 30 次有效采样，连接中断或切换会话时清空。

面板显示本次会话的尝试、活跃、成功、失败、累计上行和下行，传输字节不含 SOCKS 握手。连接成功后发生传输异常时，成功和失败均会增加。一个 HTTPS 连接可能承载多个请求。耗时为最近一次完成建连的时间，不代表模型响应延迟。

展开后查看最近 8 条事件。记录只保留在内存中，显示时间、连接编号、目标类型、端口、阶段及耗时，不保存域名、目标 IP、请求正文或账号。未取得样本时显示横线，切换会话后重新计算速率。普通模式仅显示最近体检的端点和路由统计。

## 停止与恢复

- 先退出 Claude。`gateway-stop` 保留双栈阻断，可在「网络概览」点击「重启独立网关」。Helper 重启后也需重新启用。
- 「停用独立网关」或 `gateway-disable` 会移除托管 WFP 锁。网关未连接时，停用按钮在展开区域。严格 WFP 配置仍然开启。恢复普通模式后请按原设置重新绑定 VPN/TUN，再检查和启动。
- 失败时会保留独立模式的启动门禁。若 Helper 离线、首次 WFP 写入失败或无法确认策略，勿从其他快捷方式直接启动。已有阻断需要手动复查并恢复。

## 验收

`dotnet run --project tests` 使用本机模拟上游和注入的进程授权结果，不安装驱动或修改网络。上机验收需在隔离 Windows 环境用实际 Helper 与 Claude Desktop 检查 EXE/MSIX 参数、WFP 读回、代理端口归属和登录对话。对比启停前后其他应用的出口、路由及 DNS。在有流量时断开上游、关闭 Helper，确认旧连接断开且 Claude 不直连。再验证停用后可重新绑定原 VPN。
