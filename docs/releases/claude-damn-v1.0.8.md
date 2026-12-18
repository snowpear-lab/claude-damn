## 1.0.8 更新说明

- WFP 和 TCP-only 规则新增常见 Claude Code 安装路径，保留 Desktop 安装目录扫描。
- 新增 `privacy-audit` 脱敏检查，提示共享配置、回环转发、进程路径和遥测设置。检查结果不能证明是否发生上传。
- 首页增加状态提示和快捷操作。直接启动 Desktop EXE 时可设置 `CLAUDE_DAMN_MINIMAL_ENV=1` 限制继承的环境变量，MSIX 激活不适用。

升级后请刷新已启用的网络规则。使用本机 API 代理时请先核对回环策略，严格禁止回环会阻断本地转发。
