## 从 1.0.5 升级

仓库已迁移到 `snowpear-lab/claude-damn`。原版 1.0.5 无法跟随旧地址的重定向，需要手动升级一次。1.0.6 已使用新地址检查更新。

1. 下载本页的 `ClaudeDesktopGuardian-1.0.6-windows-x64.zip` 和 `SHA256SUMS-release.txt`。在下载目录运行 `Get-FileHash .\ClaudeDesktopGuardian-1.0.6-windows-x64.zip -Algorithm SHA256`，逐位核对清单中同名文件的哈希值。如果不一致，请停止安装。
2. 先退出 Claude，再从 Guardian 托盘选择「退出并恢复时区与网络策略」。保留原程序目录备份和 `%LOCALAPPDATA%\ClaudeDesktopGuardian` 下的用户数据。
3. 使用便携版时，将 ZIP 完整解压到新目录，运行 `ClaudeDesktopGuardian.App.exe`。使用 `install.ps1` 注册过计划任务时，请下载本标签的源码，解压后在源码目录用管理员 PowerShell 执行 `.\install.ps1 -InstallDir 'D:\Apps\claude-damn'`。请替换成原来的专用安装目录，脚本会将其镜像同步到新版，需要 .NET 8 SDK。
4. 打开 Guardian，点击「检查更新」确认版本为 `1.0.6`，再执行完整检查。

## 本次更新

- 新增可选的 Claude 指定出口检查、自定义域名、分流规则预检和离线模拟。
- 网络切换、唤醒或出口证明过期后重新验证，支持查看脱敏事件历史和回退配置。
- 更新检测总览、监控筛选、窗口布局与操作状态提示。

指定出口验证需要独立网关配合。客户端测试和离线模拟无法证明真实双出口环境中没有流量泄露。部署后请按[双出口验收流程](https://github.com/snowpear-lab/claude-damn/blob/guardian-v1.0.6/docs/网络守护第二轮评测.md#j-双出口验收流程)核验。
