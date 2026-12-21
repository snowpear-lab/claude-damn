## claude-damn 1.0.14

- 新版「网络概览」集中显示启动条件、阻断原因、出口信息和 IP 质量。右上角可切换深浅主题，偏好会保存在本机。需要临时使用旧界面时，可用 `--legacy-ui` 启动。
- 独立网关的「流量路径」用两排灰色粒子显示上传和下载方向，同时展示实时速率、趋势、连接统计和最近的建连事件。空闲或阻断时动画停止。
- IP 质量面板增加历史趋势和来源对照。**使用默认信誉接口时，程序会把出口 IP 发送给 IPQuery、ProxyCheck 和 IPLocate**，默认缓存一小时。可在设置中关闭交叉验证，或清空信誉接口地址并保存以关闭检测。自定义接口仍单独查询。

### 可选网关

两种模式均默认关闭，升级不会自动启用。更新包内附 `install-gateway.ps1`，需要时按指南配置可信的 SOCKS5 上游。两种模式均已通过本地模拟测试，尚未完成管理员权限下的真实 Claude 联机验收。

- [Claude 独立网关](https://github.com/snowpear-lab/claude-damn/blob/claude-damn-v1.0.14/docs/Claude独立网关.md) 只转发受保护的 Claude Desktop 代理 TCP 连接，保持系统路由和 DNS 不变。直连、UDP 和 QUIC 会被阻断，部分登录回调和本地集成可能受限。
- [系统 TUN 托管网关](https://github.com/snowpear-lab/claude-damn/blob/claude-damn-v1.0.14/docs/托管网关.md) 支持 TCP、UDP 和 DNS 转发。**启用会修改系统默认路由和 DNS，影响其他应用。**

### 更新方式

已有用户点击「检查更新」，客户端会选择标准包或兼容包。首次安装请下载[标准版](https://github.com/snowpear-lab/claude-damn/releases/tag/claude-damn-v1.0.14)的 Windows x64 压缩包，并使用同页的 `SHA256SUMS-release.txt` 核对文件。
