## claude-damn 1.0.10

- 统一产品名称、安装目录和发布包命名。旧版更新通道保留原有程序文件名、计划任务、账号和配置目录。
- 运行时匹配 Claude 与 Mihomo 的连接。发现确认的 DIRECT 线路时拒绝启动或触发急停，无法唯一匹配时显示未核实。
- 增加脱敏遥测审计和可选的桌面端 Sentry 域名阻断。开启后请更新 Clash 置顶规则。
- 加强 STUN 响应校验，新增断线模拟及管理员助手的 WFP 回环自测。自测结果不能替代真实断线验证。

### 安装与更新

首次安装请下载 [标准版](https://github.com/snowpear-lab/claude-damn/releases/tag/claude-damn-v1.0.10) 的 `claude-damn-1.0.10-windows-x64.zip`，按同页 `SHA256SUMS-release.txt` 校验。旧版用户建议在原程序中点击「检查更新」，由更新器选择匹配的兼容包。请勿混用两个通道的压缩包或校验清单。

若要将旧版切换为标准版，先退出 Claude 和旧版程序，备份安装目录与用户数据。首次启动标准版前，用管理员 PowerShell 从本标签源码执行 `.\install.ps1 -InstallDir 'D:\Apps\claude-damn'`，路径替换为原有的专用安装目录。脚本会镜像同步该目录。新旧数据目录同时存在时将停止迁移。
