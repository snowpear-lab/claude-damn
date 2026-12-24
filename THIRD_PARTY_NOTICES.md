# 第三方组件说明

本项目采用 AGPL-3.0-only，全文见 `LICENSE`。以下项目和组件沿用各自的许可证。

## claude-switcher

- 来源项目：YOURSJEYO/claude-switcher
- 版权：© 2026 Claude Switcher Contributors
- 许可证：AGPL-3.0-only（2026 年 11 月 2 日前发布的版本为 MIT）
- 用途：参考并兼容其 Windows 命令行接口、账号槽位、共享路径白名单、Clash 置顶规则约定和 `.csnap` 快照格式。

## `@myipscan/leak-check`

- 来源项目：MyIPScan/leak-check
- 固定版本：1.0.4
- 固定提交：`ecaf7259b6d7b9b4be4106a579dd6fd840f3a0ce`
- 许可证：MIT
- 本地文件：`src/claude-damn.App/web/webrtc/leak-check.js`
- 本地调整：改为浏览器脚本形式，增加候选地址类别和地址族字段，通过 WebView2 消息返回结构化结果。

本项目只使用该组件的浏览器端 WebRTC 候选收集逻辑。检测页面不加载其余第三方脚本，不使用远程网页和统计服务。

## WPF-UI

- 来源项目：lepoco/wpfui
- 固定版本：4.3.0（NuGet 包 `WPF-UI`，含依赖 `WPF-UI.Abstractions`）
- 许可证：MIT
- 用途：主界面的窗口、导航、按钮与深浅主题。未修改其源码。

## CommunityToolkit.Mvvm

- 来源项目：CommunityToolkit/dotnet
- 固定版本：8.4.2（NuGet 包 `CommunityToolkit.Mvvm`）
- 许可证：MIT
- 用途：界面状态（`AppState`）与新界面 ViewModel 的属性通知和命令。未修改其源码。
