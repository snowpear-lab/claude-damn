## claude-damn 1.0.11

- HTTPS 详情分组显示核心与自定义主机、扩展服务和第三方资源。首页优先显示核心主机异常，详情解释 403、404 和 426。
- 区分回显接口不可用、请求被拒绝、TLS 失败和超时。Mihomo 线路仅标注能唯一匹配到 Claude 的 TCP 443 连接。代理连接不计入出口 IP 一致数。
- WebRTC 未验证时给出复检建议。DNS 失败、无效 STUN 响应和 ICE 错误不能作为拒绝策略已生效的依据。
- 防护设置增加桌面遥测复检入口，分别显示开关、规则核验和残留连接。Clash Verge 支持规则模式与全局模式。全局模式会检查 Mihomo DNS、Windows 解析结果和适用的本地系统代理 CONNECT 路径。

### 更新说明

已有用户请在原程序点击「检查更新」，由客户端选择对应的标准包或兼容包。首次安装请下载[标准版](https://github.com/snowpear-lab/claude-damn/releases/tag/claude-damn-v1.0.11)的 Windows x64 压缩包，并使用同页的 SHA256SUMS-release.txt 核对文件。

桌面遥测阻断默认关闭，仅覆盖已知的桌面 Sentry 接收域名。修改开关前请退出 Claude。确认应用配置后可能重启 Clash Verge，影响使用该代理的其他程序。开启后若核验失败，会阻止启动或触发急停。详情见[使用指南](https://github.com/snowpear-lab/claude-damn/blob/claude-damn-v1.0.11/docs/使用指南.md)。
