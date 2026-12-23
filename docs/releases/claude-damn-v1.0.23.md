## 减少 Claude 被误关

- 电脑忙时，低优先级运行的管理员助手会应答超时，正常的 Claude 因此被关闭。助手和主程序启动后改用正常优先级。
- 上游网络短暂中断时，最多等待 20 秒再决定是否阻断。期间网关暂停转发，也不能启动 Claude。直连策略、无法核验本机 Clash、握手被拒、出口不合规、规则失效和助手离线不适用这段等待。
- Claude 启动的程序互相访问本机服务时不再触发阻断。查不清来源的本机连接会先复查，仍异常才阻断。外网直连仍会立即阻断。

## Desktop 与独立 CLI 分开保护

- 首页和环境检查分别显示 Desktop 与独立 Claude CLI 的进程、连接和阻断原因。一端连接异常时只阻断那一端，恢复也分开操作。共用的出口或防护规则异常仍可能影响两端。
- 新增「仅保护 T3 Code 专用程序」，终端里的 `claude` 可以继续使用本机 API 中转。使用前请按[设置步骤](https://github.com/snowpear-lab/claude-damn/blob/claude-damn-v1.0.23/docs/Claude独立网关.md#只保护-t3-code-中的-claude-账号)准备专用程序和提供方配置。
- 首页可以直接启动 T3 Code，启动前会检查 Claude 提供方的环境变量。

## 界面

- 重新设计深色和浅色主题、首页、弹窗和桌面小窗。
- 修复首页滚动卡顿，滚轮改为平滑滚动，触控板按实际幅度移动。

## 出口与 IP 质量

- 新增出口 IP 白名单，**默认关闭**。开启后，检测到名单外的出口会阻止 Claude 联网。
- 首页综合分改为六项计分，单列未核实的分值和数据可信度。新增 Spamhaus DROP 黑名单，在本机匹配。可选开启 SANS ISC 历史报告，开启后会把出口 IP 发给该服务。计分规则见[使用指南](https://github.com/snowpear-lab/claude-damn/blob/claude-damn-v1.0.23/docs/使用指南.md#首页综合分)。
- 出口稳定性只统计 Claude 运行期间的出口，升级后重新开始统计。

## 遥测

- 独立网关可以阻断 Claude Desktop 崩溃上报，也可以单独阻断 Datadog、Segment 和 Statsig。后者可能影响功能开关和诊断。
- 可以为新启动的 Claude CLI 关闭用量统计和错误上报，可能影响远程控制。
- 首页按服务显示连接数，并分别列出两端的拦截次数。以上开关**默认关闭**。

## 更新方式

请先保存工作并退出 Claude 和独立 CLI。在 claude-damn 中点击「检查更新」，允许重启管理员助手。更新后如果独立网关没有运行，请在首页点击「重启独立网关」，再运行「完整检查」，通过后启动 Claude。已有的阻断仍需手动复查解除。

首次安装请下载[标准版 Windows x64 压缩包](https://github.com/snowpear-lab/claude-damn/releases/tag/claude-damn-v1.0.23)，使用同页的 `SHA256SUMS-release.txt` 核对文件。旧版兼容通道会自动匹配原安装目录。
