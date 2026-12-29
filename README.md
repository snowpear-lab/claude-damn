<div align="center">

<img src="./src/claude-damn.App/Assets/claude-damn-icon.png" alt="claude-damn logo" width="168" />

<h1>claude-damn</h1>

<p><strong>Windows 上的 Claude 网络守护与多账号隔离工作台</strong></p>

<p>保护 Claude Desktop、Claude CLI 和 T3 Code 中的 Claude</p>

<p>
  独立网关 &middot; 异常时自动阻断 &middot; 24 项环境检查 &middot; 多账号切换 &middot; 自动更新
</p>

<p>
  <a href="https://github.com/snowpear-lab/claude-damn/releases"><img src="https://img.shields.io/github/v/release/snowpear-lab/claude-damn?style=flat-square&logo=github&color=D97706&label=Release" alt="Latest Release" /></a>
  <a href="https://github.com/snowpear-lab/claude-damn/actions/workflows/claude-damn-ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/snowpear-lab/claude-damn/claude-damn-ci.yml?branch=main&style=flat-square&logo=githubactions&logoColor=white&label=CI" alt="CI Status" /></a>
  <img src="https://img.shields.io/badge/Platform-Windows%20x64-0078D4?style=flat-square&logo=windows&logoColor=white" alt="Platform Windows x64" />
  <img src="https://img.shields.io/badge/.NET-8.0%20WPF-512BD4?style=flat-square&logo=dotnet&logoColor=white" alt=".NET 8 WPF" />
  <a href="https://github.com/snowpear-lab/claude-damn/stargazers"><img src="https://img.shields.io/github/stars/snowpear-lab/claude-damn?style=flat-square&logo=github&color=F59E0B" alt="GitHub Stars" /></a>
  <a href="https://github.com/snowpear-lab/claude-damn/releases"><img src="https://img.shields.io/github/downloads/snowpear-lab/claude-damn/total?style=flat-square&color=10B981" alt="Downloads" /></a>
</p>

<p>
  <a href="#交流与反馈"><img src="https://img.shields.io/badge/QQ%E7%BE%A4-1138961789-12B7F5?style=flat-square&logo=qq&logoColor=white" alt="QQ 1138961789" /></a>
  <a href="https://t.me/+kHQEGIKWLtllNTI1"><img src="https://img.shields.io/badge/Telegram-%E4%BA%A4%E6%B5%81%E7%BE%A4-26A5E4?style=flat-square&logo=telegram&logoColor=white" alt="Telegram" /></a>
</p>

<p>
  <strong>简体中文</strong> &middot;
  <a href="./README.en.md">English</a> &middot;
  <a href="./README.ja.md">日本語</a>
</p>

<p>
  <a href="#快速开始">快速开始</a> &middot;
  <a href="#主要功能">主要功能</a> &middot;
  <a href="#交流与反馈">交流与反馈</a> &middot;
  <a href="#claude-仅走-tun同时保留系统代理">仅走 TUN</a> &middot;
  <a href="#24-项环境体检矩阵">环境检查</a> &middot;
  <a href="#cli-命令行参考">命令行</a> &middot;
  <a href="#工作原理">工作原理</a> &middot;
  <a href="#开发">开发</a>
</p>

<a href="./assets/claude-damn-promo-web.mp4?raw=true"><img src="./assets/claude-damn-promo.webp" alt="claude-damn 宣传片片段：独立网关、异常阻断、遥测拦截、IP 评分和 T3 Code 配置" width="100%" /></a>

<p><sub>上面是静音片段。<a href="./assets/claude-damn-promo-web.mp4?raw=true">下载 70 秒完整版</a>（1080p，有配乐，9.9 MB）。片中界面使用模拟数据。</sub></p>

</div>

---

> [!NOTE]
> **claude-damn** 是一个 Windows 工具，用来防止 Claude 绕过代理、暴露真实 IP。它用 Windows 自带的 **WFP（Windows 筛选平台）** 限制 Claude 的连接，发现异常时立即阻断，并检查 IPv6、DNS、路由和 WebRTC 泄露。支持 Claude Desktop（传统 EXE 与 MSIX）。启用独立网关后，还可接入单独安装的 Claude CLI 和 T3 Code。本项目不是 Anthropic 官方产品。

## 工作模式

三种模式同一时间只用一种，默认是普通模式。界面支持中文和英文，默认跟随 Windows 显示语言，可在「设置」右上角切换。日志和命令行输出为中文。

| 模式 | 适合 | 对其他应用的影响 | 开启方式 |
| :--- | :--- | :--- | :--- |
| [**独立网关**](#首次使用) | 只让 Claude 走指定代理，或需要保护 Claude CLI、T3 Code | 不建 TUN，不改系统路由、代理和 DNS。默认同步整机时区 | 「网络概览 → 流量路径」点击「启用独立网关」 |
| [**普通模式**](#claude-仅走-tun同时保留系统代理) | 已在使用 Clash 等客户端的 TUN | 不改系统代理。时区同步和 Clash 规则修复会影响其他应用 | 默认模式，建议在「设置」开启 WFP 严格模式 |
| **托管网关** | 需要把 Claude 的 TCP、UDP 和 DNS 都交给 SOCKS5 上游 | **更改系统默认路由和 DNS** | 用 `install-gateway.ps1` 设置上游，再执行 `gateway-start --system-tun` |

独立网关默认开启「设置 → 出口与地区 → 独立网关自动同步时区」。启动、切换出口或重连时，程序通过网关上游向 ipinfo.io 或 ipwho.is 查询时区。只有服务返回的 IP、国家与已核验的出口一致时才调整 Windows 时区。查询失败会保留当前时区，不影响启动。关闭开关并保存或从托盘退出时，程序会恢复原时区。已停用「时区一致性」检查的用户不会自动同步。

## 快速开始

### 系统要求

- Windows 10 或 11（x64），安装和卸载需要管理员权限
- [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/)，用于 WebRTC 检查
- 一个正在运行的代理。独立网关需要它提供本机 SOCKS5 端口，普通模式需要它开启 TUN

### 安装

1. 从 [GitHub Releases](https://github.com/snowpear-lab/claude-damn/releases/latest) 下载 `claude-damn-<version>-windows-x64.zip` 和 `SHA256SUMS-release.txt`。
2. 在 PowerShell 中计算压缩包的 SHA-256，与 `SHA256SUMS-release.txt` 中的值核对：
   ```powershell
   Get-FileHash .\claude-damn-*-windows-x64.zip -Algorithm SHA256
   ```
3. 解压到单独的文件夹，双击 `install.cmd`，同意管理员授权。

程序会安装到 `%ProgramFiles%\claude-damn\App`，登录 Windows 时自动启动，并在桌面创建快捷方式。只想临时试用时，可以直接运行 `claude-damn.App.exe`。

<details>
<summary><strong>安装到其他目录</strong></summary>

在解压后的文件夹中运行：

```powershell
.\install.cmd -InstallDir D:\Apps\claude-damn
```

请使用专用目录，目录中有其他文件时会停止安装。

> [!IMPORTANT]
> 管理员助手登录时以最高权限启动。自定义安装目录应只允许管理员写入，否则其他程序可能替换助手并取得管理员权限。

</details>

### 首次使用

只想接管 Claude 时，推荐独立网关：

1. 完全退出 Claude，保持 Clash Verge 或 FlClash 运行。
2. 在「网络概览 → 流量路径」点击「启用独立网关」，核对上游地址，批准管理员授权。识别失败时点击「配置上游」填写本机 SOCKS5 端口。
3. 等待完整检查通过，点击「安全启动」打开 Claude Desktop。
4. 需要保护 T3 Code 时，在首页点击「接入 T3 Code」或「启动 T3 Code」，按提示确认。

使用 v2rayN、sing-box 等代理时，先看[代理核验方式](#网络保护)。继续使用 TUN 时，见[Claude 仅走 TUN](#claude-仅走-tun同时保留系统代理)。

**可选：更换 Clash Verge 混合端口**

1. 在「流量路径 → 配置上游 → 自定义 Clash Verge 混合端口」输入端口，或点击「推荐空闲端口」。推荐只填入候选值，不会改动代理或网关。
2. 完全退出 Claude 和 Clash Verge。点击「写入 Clash Verge」，核对配置目录并确认。程序在原目录为改动的文件保留一份带有 .bak 后缀的备份。端口变更影响所有使用该代理的程序，手动指定端口的 Git 等工具需另行更新。
3. 重新启动 Clash Verge，确认实际监听端口。使用独立网关时，在「配置上游」点击「自动识别」，核对端口后再点「保存并启用」。要恢复原端口，可重复以上步骤填回旧值。

更换端口不会关闭客户端的设备检查。

### 更新

claude-damn 启动后会检查 GitHub 上的新版本，运行期间每 6 小时再检查一次，连接失败时 15 分钟后重试。发现新版本后，主窗口顶部会显示提示，系统托盘也会弹出通知，点击「查看并更新」会先列出更新内容，确认后才下载安装。跳过了几个版本时，这几个版本的说明会一起列出。也可以随时点击「检查更新」。

- 安装更新会先关闭所有 Claude，包括 Claude Code 会话。请先保存工作。
- 更新包通过 SHA-256 校验并经管理员确认后才会安装，失败时自动回滚。旧版本只保留最近一份。
- 账号存档和设置在 `%LOCALAPPDATA%\claude-damn`，更新不会改动。
- 更新后会自动恢复已启用的独立网关，出口核验通过后才转发。如果仍没有运行，在首页点击「重启独立网关」，再运行「完整检查」。

<details>
<summary><strong>从旧版本升级</strong></summary>

- **安装在 `D:\Apps\claude-damn`**：「检查更新」会继续使用原目录。想改用新的默认目录时，下载新版压缩包并运行 `install.cmd`，确认正常后手动删除旧目录。
- **程序文件名以 `ClaudeDesktop` 开头的旧版**：已停止更新，「检查更新」不会再收到新版本。请先关闭 Claude，从托盘退出旧版，备份程序目录和用户数据，再下载新版压缩包，运行 `install.cmd -InstallDir <旧版的专用安装目录>`。脚本会镜像同步该目录，把旧版用户数据迁移到 `%LOCALAPPDATA%\claude-damn`，并更新本用户的托管规则和启动任务。新旧数据目录同时存在时会暂停，避免覆盖。只解压 ZIP 不会迁移数据。
- **旧版卡在检查且没有响应**：重复打开只会唤起同一个旧进程。请先结束旧进程，再启动新版。

</details>

### 退出与卸载

点击窗口右上角的关闭按钮只会隐藏到系统托盘。要退出程序，请在托盘菜单选择「退出并关闭所有 Claude」。程序会先结束 Claude Desktop 和所有 Claude Code 会话，再恢复原来的 Windows 时区，清理防火墙规则并移除 WFP 出站锁。如果退出时仍处于阻断状态，阻断会保留，重新打开 claude-damn 并通过检查之前，Claude 无法联网。

卸载时，在解压后的文件夹中运行：

```powershell
.\install.cmd -Uninstall
```

它会清理网络规则、启动任务和快捷方式，移除写入 Claude Code 用户设置的遥测开关，恢复时区，并删除程序目录。目录中有其他文件时，会保留整个目录。账号存档和设置仍留在 `%LOCALAPPDATA%\claude-damn`。

## 主要功能

### 网络保护

- **独立网关**：WFP（Windows 筛选平台）只放行 Claude 到网关专用端口的 TCP 连接。UDP、QUIC 和不使用代理的连接会被阻断，其他应用保持原有路由和 DNS。首页实时显示双向速率、连接、耗时和失败事件。
- **异常时阻断**：发现异常后立即断网并结束 Claude，独立网关同时断开并拒绝它的连接。阻断不会自动解除，期间重新打开的 Claude 也会被关闭。退出 claude-damn 后阻断仍然有效，重新打开并通过检查后才能手动解除。「安全启动」只在未阻断且必需的检查全部通过时打开 Claude。
- **新出口先确认**：独立网关第一次通过检查时，会记下当时的出口 IP。以后出口变成别的 IP，Claude 保持断网，在首页点击「确认新出口」后才恢复。确认过的出口不再询问。不需要时，可在「设置 → 出口与地区」关闭出口 IP 白名单。
- **环境检查**：[24 项检查](#24-项环境体检矩阵)覆盖代理、路由、出口、IPv6、DNS、WebRTC、时区和 IP 质量。IP 质量只在点击「检测 IP 质量」时查询，结果仅作提示，不会阻断 Claude。查询时默认会把出口 IP 发送给 IPQuery、ProxyCheck 和 IPLocate，可以改用自己的接口或关闭。
- **遥测拦截**：「设置」中的一个开关管理桌面版的使用事件和崩溃上报、设备连接、分析服务和 Claude Code 上报（包括桌面版里的会话），默认关闭。开启后远程控制、手机和云端会话使用本机以及部分新功能会不可用，诊断也可能受影响。独立网关模式下，可在首页查看被拦截的服务、域名、时间和次数，并区分来自桌面版、桌面版里的 Claude Code 还是独立 CLI。各模式的范围见[线路、遥测与断线验证](#线路遥测与断线验证)。
- **指定出口验证**：可选。在 24 项检查之外增加 `claude-routing` 硬检查，可先在「设置」点击「预检当前设置」查看结果。通过严格检查需要自行部署受控网关证明服务，普通代理规则和通用 IP 探针无法单独证明实际公网出口。

独立网关使用本机代理时，核验方式取决于代理客户端：

| 本机代理 | 核验方式 | 注意 |
| :--- | :--- | :--- |
| 提供实时控制器的 Clash 客户端 | 读取当前模式、规则和节点。切换节点或模式、切到直连、代理组指向 DIRECT 或无法核验 `claude.ai` 的线路时，约 1 秒内暂停转发并关闭旧连接，新出口核验通过后恢复 | 建议使用全局模式并选择单个代理节点，不支持负载均衡组。规则模式下，某个网站会直连、规则无法判定，或 Claude 域名走了与已核验出口不同的节点时，只拒绝该网站的连接。服务商更换同一节点的出口 IP 时，约 10 秒后才会发现 |
| v2rayN、sing-box 等 | 只核验出口。在「配置上游」勾选「这是 v2rayN、sing-box 等其他代理，只核验出口」，并先设置预期出口 IP 或国家 | 代理自己中途切换出口时，最多约 15 秒后才会发现，防护弱于 Clash |

### Claude CLI 与 T3 Code

终端或 T3 Code 里另装的 Claude CLI 默认不受保护。需要时，在「网络概览」点击 T3 Code 卡片的齿轮，打开「Claude CLI 防护」。

- 接入后，终端要用 `claude-damn.Cli.exe claude` 启动，直接运行 `claude` 会断网。
- 在 T3 Code 用 Claude 账号登录，同时要保留终端的本机 API 中转时，先勾选「仅保护 T3 Code 专用程序」，再打开防护。
- 首次从首页启动 T3 Code 时，确认后会自动配置 Claude 提供方的代理和相关设置。使用专用程序且账号未登录时，会打开 Claude 官方登录，在浏览器中授权后自动打开 T3 Code。
- 专用程序不会随本机的 Claude Code 自动更新。需要新版本时，在「诊断工具 → 修复与维护」点击「更新 T3 Code 专用 Claude」。
- Desktop 和接入的 CLI 分别检查、阻断和恢复。共用的出口异常可能影响两端。

### Claude 启动的 ssh

**可选的工具严格模式**。默认关闭。在「设置 → 出站防护 → 工具严格模式」每行填一个完整路径，支持本机固定磁盘上的 `python.exe`、`python3.exe`、`pythonw.exe` 和 `ssh.exe`，最多 16 条。先退出 Claude 和受保护的 CLI，保存时核对清单。清空后保存即可关闭。仅独立网关使用这些规则。

- WFP 按路径限制所有实例，包括其他用户和普通终端。它们不能直连、使用 UDP 或访问其他本机端口。只有经网关核验、属于 Claude 进程树的工具可以走网关。ssh 仍需下方的代理配置。网关意外退出时，持久阻断可能保留到恢复或正式停用网关。
- 只覆盖列出的程序。其他解释器、不同路径的工具和工具再启动的程序不会自动继承 WFP 限制。巡检只能发现采样时已建立的异常 TCP 连接，可能错过短连接。使用虚拟环境时，要核对实际联网的解释器路径。
- 命令行可用 `gateway-tools set "C:\Windows\System32\OpenSSH\ssh.exe"` 预览。末尾加 `--confirm-shared` 保存并替换整个清单，多条路径用空格分隔。用 `gateway-tools status` 核验当前规则，`gateway-tools off` 取消。若提示未通过核验，请勿假定规则已切换。

ssh 不读取代理环境变量，在 Claude 里运行时会直接连接服务器，独立网关模式下因此会触发阻断。启用独立网关后，claude-damn 会询问一次是否让它也走独立网关。同意后，会在 `~/.ssh/config` 末尾加入几行，并在换安装文件夹、停用独立网关或卸载时自动更新或删除。之后可在首页「配置上游」的「Claude 里的 ssh」中更改，也可以执行 `claude-damn.Cli.exe gateway-ssh on` 或 `off`。

- 只有 Claude 启动的 ssh 走网关。普通终端里的 ssh 保留原有配置，但如果把同一路径加入工具严格模式，直连也会被拦截。已有的 `ProxyJump` 继续有效，跳板机也经网关连接。已写了 `ProxyCommand` 的主机保留原设置，不会自动改走网关。
- 网关未运行、Claude 被阻断或节点不放行 ssh 端口时，连接直接失败，不会改走直连。网关重新核验出口时，正在使用的 ssh 也会断开。
- 只改动自己加入的几行，原有内容不变，修改前备份为 `config.claude-damn.bak`。不能安全修改时保持原样，并说明原因。
- 自己终端里的 ssh 每次启动大约慢半秒，因为要先判断是不是 Claude 启动的。
- 想手动添加时，用 `claude-damn.Cli.exe ssh-config` 输出这几行，放到文件末尾。

### 在浏览器中使用 Claude

两种方式都走独立网关。网关未运行时无法打开 Claude，不会改走直连。Claude 桌面版被阻断时，这两种方式也一并断开，解除阻断后恢复。

| | 浏览器访问 Claude | Claude 专用窗口 |
| :--- | :--- | :--- |
| 适合 | 继续使用平时的浏览器 | 单独登录和使用 Claude |
| 走网关的网站 | Claude 网页、登录页和付款页，其他网站照常访问 | 窗口里的所有网站，Claude 启用新域名也不会直连 |
| 打开方式 | 「流量路径 → 配置上游」中打开，默认关闭 | 「流量路径」点击「打开窗口」，或在托盘菜单选择「打开 Claude 专用窗口」 |
| 登录状态 | 与平时的浏览器相同 | 单独保存 |
| 注意 | 会写入一个 Windows 代理脚本。Clash 开启系统代理后，以系统代理为准 | 使用已安装的 Chrome 或 Edge。建议把 Clash 切换到全局模式，规则模式下部分登录页可能被拒绝 |

### 多账号

- **A–D 四个槽位**：各自保存登录和数据，可以取名，名称只存在本机。阻断期间或环境检查异常时不能切换。切换失败会自动回滚，中途断电也能恢复。
- **清空存档**：不用的存档可以在确认后清空，清空后无法恢复。
- **共享文件**：在 `keep-in-workspace.txt` 中列出的路径由各账号共用。绝对路径、`..` 越界和符号链接会被拒绝。
- **加密快照**：用密码把账号备份为 `.csnap` 文件，正在使用的账号也可以备份。快照能导入任意空槽位，与 `claude-switcher` 的格式兼容。

### 诊断工具

| 分区 | 可以做什么 |
|---|---|
| 体检与记录 | 查看阻断与直连拦截记录，检查 CLI 和 T3 Code，导出脱敏诊断包 |
| 线路测试 | 查询域名线路，打开隔离浏览器，测试代理连接 |
| 隐私保护 | 核对 Desktop 和 Claude Code 隐私设置，扫描本地会话，切换实时监控模式 |
| 插件管理 | 查看已有插件，按需启用或停用 |
| 修复与维护 | 重连助手、适配地区、更新 T3 专用程序，维护 Clash 规则和 WFP 锁 |

只显示当前防护模式可用的工具。切换分区会保留各自最近一次输出，重新进入插件管理时会刷新列表。

每次启动 claude-damn，首次网络检查结束后，程序会在后台检查 Desktop、Claude Code 隐私设置和已有插件配置。打开「诊断工具 → 隐私保护」可查看带时间的启动报告。发现代理可能冲突、遥测设置不一致或插件配置读取异常时，会通过托盘提醒。已有网络阻断时优先提示阻断。检查不影响启动放行，不运行插件、不扫描会话内容，也不会改写设置或保存基准。

<details>
<summary><strong>体检与记录</strong></summary>

- **阻断记录和直连拦截记录**：查看每次阻断的时间、原因和相关程序，以及 Claude 没走独立网关、已被拦下的连接。
- **体检**：逐项核对 T3 Code 的 Claude 提供方，检查本机每一份 Claude Code。
- **脱敏诊断包**：导出的 ZIP 不含 IP、API Key 和账号敏感信息。

</details>

<details>
<summary><strong>线路测试</strong></summary>

- **线路查询**：查看一个网站命中的 Clash 规则和节点，以及独立网关会不会拒绝。
- **一次性隔离浏览器**：禁用扩展和非代理 UDP，确认网页无法通过 WebRTC 看到本机地址后才打开网址，关闭后自动删除临时数据。独立网关模式下所有网站都走网关，普通模式会先确认外网路由经过 TUN。
- **独立代理传输诊断**。输入代理地址或选择含 `proxy_url` 的配置文件，测试该代理能否连接 Claude。

</details>

<details>
<summary><strong>隐私保护</strong></summary>

#### Desktop 隐私检查

在「诊断工具 → 隐私保护 → Desktop 隐私检查」点击「检查」，可查看 Umber Finch 组件、本地标记、普通使用事件日志和按设置划分的保护范围。遥测域名拦截核验不包含设备检查。

- 检查读取 Desktop 版本、资源文件元数据或 `app.asar` 目录索引、当前数据目录 `config.json` 中的已知标记是否存在，以及 `main.log` 末尾最多 1 MiB 中最近一次启动的普通使用事件状态。发现多个安装路径时选择版本最高的一份。检查不会加载组件、解密请求或主动联网。
- 同时核对 Claude Code 用户隐私开关、代理变量和 `%APPDATA%\LiteLoaderCC\settings.json` 中的代理配置。使用独立网关时会提示潜在冲突。不会修改这些代理，也不会将配置存在视为实际连接证据。无需安装 LiteLoaderCC。
- 组件存在或留有标记不能证明已执行或上传。未发现已知组件也不能证明没有其他设备检查。普通使用事件日志只说明该会话的上报设置，不能证明哪些请求已送达。
- 点击「保存对比基准」并确认后，程序会在本机配置目录写入 `desktop-privacy-baseline.json`，替换旧基准。再次检查可对比版本、组件是否出现、大小、索引摘要、标记、普通使用事件、隐私开关和是否配置了其他代理。旧基准缺少的项目不参与比较。检查不会自动覆盖基准。删除该文件即可清除基准。
- 「导出隐私报告」只保存本次检查的脱敏文本，不含路径、用户名、账号、原始日志、配置值或索引摘要。完整的 `privacy-audit` 还包含本机路径，分享前请检查。

#### Claude Code 隐私

在「诊断工具 → 隐私保护 → Claude Code 隐私」点击「查看」，可核对用量统计、错误上报、满意度调查、反馈命令和非必要联网。查看不会修改配置，只检查当前用户的 `~/.claude/settings.json`（优先使用 `CLAUDE_CONFIG_DIR`），不合并项目、进程、托管设置或其他账号的配置。

- 用量统计和错误上报仍由「设置 → 拦截遥测和错误上报」管理。检查也识别 `DO_NOT_TRACK` 和非必要联网总开关。
- 在结果下方可单独关闭调查、反馈命令或非必要联网。**关闭非必要联网也会停用自动更新和远程控制**，默认不修改。关闭反馈会影响 `/feedback`、`/bug` 和 `/share`。详见 [Claude Code 环境变量说明](https://code.claude.com/docs/en/env-vars)。
- 修改前会提示影响。已有选项保持原值，其他开关已经覆盖的选项不会重复添加。重新查看时可撤回本程序增加且值仍为 `"1"` 的选项。卸载时也会尝试撤回。调整后请重启 Claude Code 会话。

#### 会话审计与实时监控

- **本地隐私审计**。在「诊断工具 → 隐私保护」点击「扫描」，只读检查最近 24 小时的 Claude Code 会话。范围包括当前用户的 `~/.claude/projects` 和 claude-damn 的 T3 专用配置目录下的项目及子代理记录。扫描器不会联网、拦截操作或另存报告。原会话仍由 Claude Code 管理。
  - 按类别查看工具调用、工具返回和本地请求快照，例如语音库、在线配音、语言与时区、代理、用户路径或疑似凭据。返回数包含错误返回。快照数仅统计本机请求中首次匹配到引用的工具返回快照，每份快照每类计一次。三列可能描述同一次操作，不能相加推算上传次数。
  - 报告只展示时间、目录类型、阶段、类别和计数。每类每阶段列出最近 3 条。匹配可能遇到示例代码或遗漏真实操作；快照无法证明请求送达。没有本地记录、缺少快照、使用其他配置目录或记录格式不兼容时，结果可能不全。
  - 每次按文件修改时间从新到旧最多读取 1 GiB，单行上限 4 MiB。跳过链接、离线文件或无法读取的记录时会提示。若提示可能含有凭据，请在本机核实，避免转发原始会话。
- **实时隐私监控**。默认关闭。在「诊断工具 → 隐私保护 → 实时隐私监控」选择模式，点击「应用模式」并确认后写入默认目录和现有 T3 专用目录的 Claude Code 用户设置。使用支持 [命令钩子](https://code.claude.com/docs/en/hooks) 的新版客户端，执行前失败阻断需要 2.1.295 或更高版本。重启会话，在 `/hooks` 核对 `PreToolUse`、`PostToolUse` 和 `PostToolUseFailure`。新增配置目录后请重新应用。切换安装目录前先关闭。
  - **仅提醒**保留原权限流程。**逐次确认**请求 Claude Code 先询问，实际交互取决于权限模式和宿主。**直接拦截**在执行前请求拒绝匹配的调用。后两种模式也会在执行前检查失败时请求阻断。普通用户路径只提醒。配置状态不代表客户端接受了钩子。
  - 检查 Bash、PowerShell、Read、WebFetch、Grep、Glob 和部分 MCP 参数，识别凭据、语音库、在线配音、语言时区、设备、代理、网络地址和本机服务。文本规则可能误报或漏报，无法监视脚本内部行为、所有子进程或普通桌面聊天。输入超过 4 百万字符左右可能无法检查。
  - 逐次确认和直接拦截模式下，若成功结果疑似含凭据，尝试用固定提示替换兼容的 Bash、PowerShell 和 MCP 返回。错误返回及其他格式仅提醒。工具已产生的网络请求或文件变更无法撤销，替换也不能阻止其他钩子或遥测读取原始结果。
  - 客户端收到提醒时，运行中的托盘程序也会尝试接收类别和动作编号。「配置与最近提醒」仅在内存保留最近 32 条，通知可能合并或丢失。监控器不另存命令、路径或返回正文。退出托盘不会移除钩子。关闭后重启会话，原有其他钩子保留。

</details>

<details>
<summary><strong>插件管理</strong></summary>

打开「诊断工具 → 插件管理」，可按来源核对插件标识、版本（如有）和开关。查看时仅读取配置，不运行插件。点击「启用插件」或「停用插件」并确认后，程序会更新所选开关，保留其他插件设置。仅启用你信任的插件。

- **Claude Code** 显示当前用户 `settings.json` 中已有的 [enabledPlugins](https://code.claude.com/docs/en/settings-reference#enabledplugins) 布尔开关。优先使用 `CLAUDE_CONFIG_DIR`。修改后请重启会话。项目或组织设置可能覆盖用户选择。
- **LiteLoaderCC** 仅在已有插件时显示。按 `CLAUDE_PLUGIN_HOME`、LiteLoaderCC 的 `pluginHome`、`%APPDATA%\LiteLoaderCC\plugins` 的顺序确定目录。完全退出 Claude Desktop 后可修改 [插件开关](https://github.com/snowpear-lab/LiteloaderCC/blob/main/loader/plugin-host/README.md)，下次启动生效。主页插件和重复标识只读。

列表仅反映保存的偏好，无法确认插件是否已加载。此功能不会安装加载器、下载插件或修改 Claude Desktop 程序文件。

</details>

<details>
<summary><strong>修复与维护</strong></summary>

- **一键修复环境**（普通模式）：刷新 DNS 缓存和 WFP 策略，同步时区，关闭泄漏网卡的 IPv6，修复 Clash Verge 规则。规则修复失败时自动回滚。
- 助手离线时可重新连接。切换出口地区、修复 Clash 规则和管理 WFP 锁仅在普通模式下可用。使用 T3 专用程序时可在这里更新。

</details>

## 交流与反馈

<div align="center">

<img src="./assets/qq-group.webp" alt="claude-damn QQ 交流群二维码，群号 1138961789" width="260" />

<p>QQ 交流群：<strong>1138961789</strong> &middot; Telegram 交流群：<a href="https://t.me/+kHQEGIKWLtllNTI1"><strong>点击加入</strong></a></p>

</div>

- **使用交流**：用手机 QQ 扫描上方二维码，或搜索群号加入。也可以加入上方的 Telegram 群。
- **错误和建议**：提交 [Issue](https://github.com/snowpear-lab/claude-damn/issues)，写明程序版本、工作模式和代理客户端。
- **附带日志**：在「诊断工具 → 体检与记录」点击「导出脱敏诊断包」。请不要在群里或 Issue 中发送账号信息、API Key 和代理订阅地址。

## Claude 仅走 TUN，同时保留系统代理

本节适用于普通模式。独立网关模式改传 `--proxy-server=http://127.0.0.1:37429`。

claude-damn 的「安全启动 Claude」及切换账号后的自动启动会传入 Electron 支持的 `--no-proxy-server`，使 Claude 绕过 Windows 系统代理并由 TUN 接管连接，Codex 等其他应用仍可继续正常使用系统代理：

- **双安装态参数注入**：传统 EXE 使用独立进程启动参数，MSIX 使用 Windows 应用激活接口传参；传统 EXE 子进程还会移除继承的 `HTTP_PROXY` / `HTTPS_PROXY` / `WS_PROXY` / `WSS_PROXY` / `ALL_PROXY` 环境变量，不修改系统代理或其他应用环境。
- **WFP 内核硬约束协同**：要求严格限定虚拟网卡时，启用 **WFP 严格模式** 并保持 **「允许本机回环」关闭**。启动参数负责绕过代理，WFP 负责拦截非指定 TUN 连接，两者不可相互替代。

> [!IMPORTANT]
> 启动前须先完全退出 Claude（已有实例会拒绝启动，防止单实例转发导致 `--no-proxy-server` 失效）。请始终通过 claude-damn 启动；从原快捷方式或开机自启进入的 Claude 不会获得该参数，严格 WFP 会继续阻止它连接本机代理。TUN 之后的代理节点选择仍由 Clash 规则决定。验证时可保留系统代理开启，确认 Claude 主进程含 `--no-proxy-server`、WFP 拦截直连与回环，并在界面验证加载与消息发送。

## 24 项环境体检矩阵

下表以普通模式为准。独立网关模式不检查第 3 项，第 4 项改为核验网关和出口证据。时区默认自动同步，时区、IPv6 和出口稳定性检查不影响启动。第 20–23 项在任何模式下都只作提示，手动查询前显示「未检测」，独立网关模式的 ASN 也随之查询。该模式另有 `dns-leak`（DNS 泄露），发现 Claude 自己的域名由 Windows 查询时记 `Warn`，内置浏览器打开的其他网站只列出，同样不影响启动。

<details>
<summary><strong>点击展开完整 24 项环境体检矩阵</strong></summary>

| # | Check ID | 检查名称 | 频率 | 级别 | 通过条件与失败动作 |
| :---: | :--- | :--- | :--- | :--- | :--- |
| 1 | `claude-process` | Claude 进程树 | 5 秒 | 提示 | 识别到当前用户 Claude 进程（未运行属正常，记 `Ok`） |
| 2 | `proxy-client` | 代理客户端 | 5 秒 | **硬检查** | 目标或自动识别客户端在线；失败阻断并跳过全部外网探针 |
| 3 | `vpn-adapter` | VPN/TUN 网卡 | 5 秒 | **硬检查** | 虚拟网卡 `Up` 且有非 APIPA IPv4；失败阻断并跳过外网探针 |
| 4 | `default-route` | 目标最佳路由 | 5 秒 | **硬检查** | 探测目标及 Claude 活动连接最佳路由均经 TUN（兼容拆分默认路由）；旁路或读取失败阻断 |
| 5 | `egress-ip` | 出口 IP | ≤ 60 秒 / 变化 | **硬检查** | 非 `CN`、匹配目标国家、固定 IP 及已启用的出口 IP 白名单，且系统代理与直连 TUN 路径出口一致 |
| 6 | `ip-consistency` | 出口 IP 稳定性 | 运行期间采样 | 可选 | 切换出口或 48 小时内出现至少 3 个出口时提醒。启用白名单后，名单内切换免提醒 |
| 7 | `timezone` | 时区一致性 | 启动 / 30 分钟 | 可选 | Windows 时区匹配出口 IANA 映射，退出/卸载自动恢复原时区 |
| 8 | `locale` | 系统地区 Locale | 30 分钟 / 手动 | 可选 | 当前用户的区域格式与目标 Locale 一致（不一致记 `Warn`，可在「设置 → 出口与地区」同步） |
| 9 | `dns` | DNS 解析 | 30 分钟 / 变化 | 可选 | 成功采集有效解析，Fake-IP TUN 匹配 `198.18.*`（空/失败记 `Unknown`） |
| 10 | `ipv6` | IPv6 出口 | 30 分钟 / 手动 | **硬检查** | 非 VPN 网卡无 `::/0`、`2000::/3`、`64:ff9b::/96` 路由；公网 IPv6 与 IPv4 同国 |
| 11 | `webrtc` | WebRTC 泄露 | 启动 / 30 分钟 | 可关闭 *(泄露永硬)* | 原生 STUN 与 WebView2 ICE 无非 VPN 公网候选；确认泄露**永不降级**。独立网关模式核验 WFP 的 UDP 阻断规则 |
| 12 | `active-connections` | 活动连接 | 5 秒 | 策略项 | 成功读取双栈 TCP/UDP；已建立 TCP 仅访问 `443` 或本机回环 |
| 13 | `helper-service` | 管理员助手 | 5 秒 | **硬检查** | 受限命名管道在线且返回有效状态 |
| 14 | `wfp-policy` | WFP 内核出站锁 | 5 秒 | **硬检查** *(严格)* | 严格模式开启时状态为 `active`（`off`/`stale`/`unavailable` 阻断） |
| 15 | `firewall-readiness` | 防火墙保护 | 5 秒 | **硬检查** | `BFE`/`MpsSvc` 正常、活动配置启用、本地策略有效且规则可读 |
| 16 | `clash-rules` | Clash 置顶路由 | 30 分钟 / 手动 | 可选 | 按合并后的域名清单与 3 个 UDP STUN 端口核对内核置顶规则 |
| 17 | `client-language` | 客户端语言 | 30 分钟 / 手动 | 可选 | Claude `config.json` 的 `locale` 前缀匹配目标（不匹配记 `Warn`） |
| 18 | `asn` | ASN 网络类型 | 30 分钟 / 手动 | 可选 | `ipinfo.io` + `PeeringDB` 确认为 `Cable/DSL/ISP`（其他记 `Warn`） |
| 19 | `claude-domains` | Claude HTTPS | 30 分钟 / 变化 | 可选 | 完整数字响应（`2xx`/`3xx` 正常，预期 API `401` 需认证，`403`/`429` 记 `Warn`） |
| 20 | `ip-rep-score` | IP 纯净度 | 手动 | 仅提示 *(可插拔)* | 风险分低于阈值（默认 25，达到时记 `Warn`）。默认查询 IPQuery，由 ProxyCheck 和 IPLocate 交叉验证，可改用自定义 HTTPS 接口 |
| 21 | `ip-rep-proxy` | IP 代理标记 | 手动 | 仅提示 *(可插拔)* | 公开代理 / VPN / Tor 三项均为否（命中记 `Warn`） |
| 22 | `ip-rep-hosting` | IP 机房属性 | 手动 | 仅提示 *(可插拔)* | 非机房/数据中心地址（命中记 `Warn`） |
| 23 | `ip-rep-blacklist` | IP 黑名单 | 手动 | 仅提示 *(可插拔)* | 默认在本机匹配 Spamhaus DROP IPv4 名单（命中记 `Warn`）。自定义接口要求命中数为 `0` |
| 24 | `tcp-only-policy` | Claude TCP-only | 5 秒 | **硬检查** *(开启)* | 专用组覆盖当前用户 Claude EXE/MSIX 的全出站 UDP 阻断（关闭时 `Skip`） |

</details>

<details>
<summary><strong>检测语义、WebRTC DNS 预解析与证据边界说明</strong></summary>

- **证据边界**：HTTP `2xx`/`3xx` 表示正常响应，预期 API `401` 表示传输到达但需要认证；`403`/`429`/其他服务错误显示警告，异常字符串与缺失响应显示未验证，它们均不证明账号或消息可用。DNS 只验证解析/Fake-IP 特征；UDP 绑定端点不证明已发送；claude-damn WebRTC 探针不等于 Claude 内部测试；规则读回不替代抓包；ASN 判断保留现状；信誉源未配置、缺字段或过期不表示 IP 干净。
- **TCP-only 开关与协同**：在设置中打开「Claude TCP-only」，或通过 CLI 执行 `set-check-config '{"tcpOnlyEnabled":true}'` / `tcp-only-enable` 启用；`tcp-only-status` 只读查询，`tcp-only-disable` 保存关闭并清理本组托管规则（修改策略需已连接新版管理员助手）。启用 TCP-only 只约束 UDP；需要限制 TCP 仅经虚拟网卡时仍应启用并核验 **WFP 严格模式**。
- **WebRTC `701` 告警与 DNS 预解析**：浏览器探测前，普通 `stun:` 域名先通过系统 DNS 解析为地址列表，保留所有返回的 IPv4/IPv6 地址、端口与传输参数，避免浏览器对缺失地址族重复报告解析错误；`stuns:` 与 TURN URL 保持原样；DNS 失败或无结果时保留原始 URL 并继续报告真实错误，不跳过检测。当浏览器 ICE 收集完成、存在匹配 HTTP 出口基准的公网候选、原生 STUN 每项均成功且地址全部匹配出口，且仅剩已由原生探针验证成功的 `701 / STUN host lookup received error` 时，WebRTC 显示非阻断警告「出口一致，存在部分 ICE 解析告警」并保留原始证据；发现非预期公网地址始终判 `Fail`，不能通过忽略或非关键降级放行。

</details>

<details>
<summary><strong>检查规则与数据来源</strong></summary>

- **核心硬检查 *(普通模式下不可跳过或降级)***：代理客户端、VPN/TUN 网卡、目标最佳路由（`default-route`）、出口 IP、IPv6 活动路由表（`::/0`、`2000::/3`、`64:ff9b::/96`）+ 强制 IPv6 出口探针、管理员助手、防火墙保护、WFP 严格模式策略，以及开启后的 TCP-only 策略。独立网关模式不检查 VPN/TUN 网卡，改为核验网关和出口证据，IPv6 结果只作提示。
- **目标最佳路由与证据时效**：用具体探测目标及活动连接的 Windows 最佳路由识别拆分默认路由与更具体的物理旁路（自动排除回环/私网/链路本地连接并保留 `198.18.*` 与公网目标，TUN 仅配 ULA IPv6 时不误判阻断），HTTP 直连探针在建连前验证路径。网络上下文变化触发完整检查；相同网卡的出口基线最多 **60 秒** 刷新。每项 `Evidence` 标明实际观测时间 `observed_at`、缓存状态 `cached` 与采集错误 `collection_error`，采集失败或空表不再冒充通过。
- **策略与可选检查 *(支持真单项复检、按项关闭为 `Skip`、可选失败降级为 `Warn`)***：
  - Claude 进程树与活动双栈连接端口策略（放行 TCP `443` 与本机回环，非 443 远端端口告警）
  - 仅在 Claude 运行时统计过去 48 小时的出口 IP（`claude-usage-ips.log`）
  - 真实 `claude.ai` DNS 解析与 Fake-IP 隧道核验
  - 独立网关模式下监听 Windows DNS 事件，列出 Claude 绕过网关查询的域名和 DNS 服务器（`dns-leak`）
  - 原生 STUN UDP（`stun.cloudflare.com`、`stun.l.google.com`、`stun.miwifi.com`、`stun.chat.bilibili.com`）+ 内置 WebView2 浏览器 ICE 双层 WebRTC 检测（支持 `proxy` / `reject` 策略；确认非 VPN 公网泄露**永不降级**）
  - 出口时区自动同步与退出恢复 + 系统 Locale + Claude 客户端 `config.json` 语言检查
  - **一键重新适配出口地区（`set-region`）**：切换国家节点后一键重新探测出口国家、时区与期望 Locale（拒绝 `CN` 出口）并同步系统时区
  - Clash Verge / FlClash 运行模式与置顶规则审计。标准模式保留默认 16 条。指定出口模式默认 16 个后缀、8 个共享资源精确主机、3 个 UDP STUN 端口。补充域名后动态计数。手动修复共享配置会影响其他应用访问同一域名时的分流
  - 出口 ASN 网络类型审计（`ipinfo.io` + `PeeringDB`）与 Claude HTTPS 生态可达性
  - IP 质量为手动查询，在首页点击「检测 IP 质量」后，结果显示在「环境检查」页，包括风险分、代理、机房和黑名单，以及各来源读数和数据可信度。结果仅作提示，不影响防护和启动。查询时默认将出口 IP 发送至 IPQuery、ProxyCheck 和 IPLocate，下载 DROP 名单在本机匹配。可选启用 SANS ISC 历史报告。

</details>

## 线路、遥测与断线验证

首页「流量路径 → 遥测连接」显示当前连接，点击「复检遥测」重新采样。命令行对应 `claude-damn.Cli.exe live-audit`。

### 遥测拦截范围

「设置」中的「拦截遥测和错误上报」默认关闭。开启后各模式的范围如下：

| 对象 | 普通模式 | 独立网关 |
| :--- | :--- | :--- |
| 桌面崩溃上报（Sentry） | 由 Clash 拦截，对同一 Mihomo 实例的所有应用生效 | 由管理员助手拒绝，不改动 Clash |
| 分析服务（Datadog、Segment、Statsig） | 不拦截 | 对 Desktop 和 CLI 拒绝已知域名，可能影响功能开关和诊断 |
| Claude Code 用量统计和错误上报 | 由 Claude Code 自身关闭，包括桌面版里的会话 | 同左 |
| 桌面版发往 `claude.ai` 的使用事件和崩溃报告 | 仅传统安装版，由桌面版自身停止发送 | 从 claude-damn 启动时，由桌面版自身停止发送 |
| 设备连接（登记电脑名，供手机和云端会话使用本机） | 不拦截 | 由管理员助手拒绝 |
| 网页部分发往 `claude.ai` 的性能数据，登录时的设备检查信息 | 无法拦截 | 无法拦截 |

- **Claude Code 用量统计和错误上报**通过 `DISABLE_TELEMETRY` 和 `DISABLE_ERROR_REPORTING` 两个环境变量关闭。保存设置和启动 claude-damn 时，会把缺少的变量写入 Claude Code 用户设置（`~/.claude/settings.json`，或 `CLAUDE_CONFIG_DIR` 指向的目录），对之后新建的会话生效，桌面版里的会话也包括在内。关闭开关或卸载时，只移除由 claude-damn 写入的变量。`claude-damn.Cli.exe claude` 也会为新进程设置它们。T3 Code 会在下次从首页启动时更新 Claude 提供方。
- **桌面版使用事件和崩溃报告**与聊天走同一域名，网关无法区分，因此由 claude-damn 在启动 Claude Desktop 时设置环境变量 `CI=false`。桌面版发现 `CI` 有值就不再发送它们。这是桌面版的内部行为，没有公开文档，更新后可能失效，可用 `claude-damn.Cli.exe privacy-audit` 按桌面版自己的日志核对。原来已设置 `CI` 时保留原值。普通模式下，MSIX 版由系统启动，无法传入该变量。
- **副作用**：`DISABLE_TELEMETRY` 会让 Claude Code 停止获取功能开关，远程控制和部分新功能会不可用。拒绝设备连接后，手机和云端会话无法使用这台电脑，Claude in Chrome 可能不可用。Claude 启动的终端和工具也会看到 `CI=false`，多数工具视为非 CI 环境，只判断变量是否存在的脚本（如部分 Playwright 配置）会按 CI 环境运行。
- **无法拦截的部分**：账号和组织标识、出口 IP、对话和文件内容、随对话发送的系统版本、路径和 Git 信息，以及网页部分的性能数据和登录时的设备检查信息。它们与正常使用走同一域名，网关不解密 HTTPS，无法区分。不用时退出 Claude 可以避免后台上报。
- **普通模式**下先退出 Claude，切换开关，点击「保存并重新检查」。确认后程序会更新扩展脚本，可能重启 Clash Verge，保留当前代理模式。
- **独立网关**下更新并重启管理员助手后，保存设置即可。
- 开启后若拦截未通过核验，会阻止 Claude 启动。普通模式下仍有上报连接时，也会终止已有会话。
- 拦截只针对已知域名。服务端可能更换域名，直接使用 IP 的请求和业务域名内的事件无法识别。连接计数不能证明上传了什么。

<details>
<summary><strong>遥测拦截的实现细节</strong></summary>

- **分析服务域名**：`datadoghq.com`、`segment.io`、`statsig.com`、`statsigcdn.com` 及其子域名，各地区的 `browser-intake-*datadoghq.com` 等性能上报域名，以及 `cdn.segment.com` 和 `a-api.anthropic.com`。
- **独立网关**：助手直接拒绝发往 `o1158394.ingest.us.sentry.io` 和 `bridge.claudeusercontent.com`（设备连接）的 HTTP CONNECT 和 SOCKS5 域名请求，断开它们的旧连接。Claude 会每隔约 30 秒重试设备连接，拦截次数会持续增加。检查页显示当前连接分类和本次网关会话的拦截次数。首页按服务显示连接数，并分别列出 Desktop、Desktop 内的 Claude Code 和独立 CLI 的活跃连接与会话拦截次数。点击「遥测拦截次数」下的「查看详情」，可按这三个来源查看被拦截的服务、域名、时间和次数。来源按发起连接的程序判断。横线表示未取得数据。
- **Clash Verge 全局模式**：使用内核 hosts 将 `o1158394.ingest.us.sentry.io` 定向到 IPv6 丢弃地址 `100::c1a:de`，同时让内核解析器拒绝该域名的查询。程序分别检查控制器 A/AAAA 响应和 Windows 实际解析结果，并检查代理中是否仍有该域名未重定向的连接。需要启用全局扩展脚本、Mihomo DNS 和 `use-hosts`，系统 DNS 查询需由该内核接管。不会修改 Windows hosts 文件。
- **规则模式**：要求首条有效规则为 `DOMAIN,o1158394.ingest.us.sentry.io,REJECT`。FlClash 需手动添加或移除该规则。切换模式后若未核验，请使用「诊断工具 → 修复与维护 → 修复 Clash 置顶规则」后复检。
- 命令行修改开关只保存配置。启用日志后，独立网关的线路审计将未采集的连接数写为 `unknown`。`tcp-established` 表示巡检时已建立的异常 TCP 连接数，`wfp-drop`、`cli-wfp-drop`、`tool-wfp-drop` 表示 Windows 拒绝事件。出口探测的首次结果、地址变化和批准状态变化单独记为 `gateway-exit`，不写入地址。被拒绝的出口不计入正常使用历史。这些记录不证明请求实际使用了哪个出口。助手在内存中保留最近 64 条审计事件，桌面端巡检时写入日志。溢出会记录 `gateway-audit` 的 `gap` 状态，助手被关闭时尚未读取的事件可能丢失。

</details>

<details>
<summary><strong>线路核验与断线验证</strong></summary>

- **线路核验**：检测详情列出「实时线路与遥测」或「独立网关遥测」。普通模式每轮从本机 Mihomo 读取模式、规则、节点和当前连接，按受保护进程的非回环 TCP 端点匹配。Fake-IP 缺少目标地址时要求源地址、源端口和目标端口唯一匹配。无法归属的连接显示未核实。`live-audit` 只有在存在可核验的连接、全部匹配且检查通过时才返回 0。
- **直连处理**：检测到 DIRECT、直连别名或目标策略可回退到直连时，拒绝安全启动，运行中触发急停。WFP 严格模式下已识别的 Mihomo 控制器失联也会阻断。指定出口模式还要求线路核验完整。轮询可能漏掉短连接，也无法追回采样前发出的请求。请保持 WFP 严格模式、关闭回环，并按需启用 TCP-only。
- **断线验证**：只有命令行入口。`disconnect-test` 离线验证六种故障下的启动、急停和保持阻断决策。`wfp-loopback-test` 需要新版管理员助手，通过仅针对助手程序的临时 WFP 规则，验证 IPv4 和 IPv6 回环连接先成功、再被拒绝、最后恢复。两项均不关闭代理，也无法证明真实物理网卡断线时零泄露。
- **WebRTC**：分别展示原生 STUN 和 WebView2 ICE。探针验证响应来源、事务 ID 和消息格式，核对同一服务器返回的多个映射地址及 ICE 关联地址。超时或结果不完整时保留未验证状态。Claude 的 UDP 防火墙规则单独核验。独立网关模式不运行 STUN 和 ICE 探测，改为按 WFP 规则判断，规则有效时显示「已由网关阻断」。
- **TCP-only 刷新**：启用 TCP-only 后，桌面巡检遇到过期规则会请求管理员助手自动刷新。已有桌面会话时暂缓，失败后至少间隔 30 秒再试。刷新须通过回读，原有启动和急停保护仍然生效。

</details>

<details>
<summary><strong>Claude 域名检查</strong></summary>

首页「Claude HTTPS」的定时完整检查和单项复检共用同一份清单，包含 Desktop、CLI、第三方依赖、自定义域名和 Mihomo 当前可见的匹配子域名。通配规则检测根域及当前匹配项，无法枚举未出现的子域名。检查会先核对网络保护条件，再通过 TUN 分别请求 HTTPS 主路径和 `/cdn-cgi/trace`，不跟随重定向，也不携带账号凭据。

可达数统计收到 HTTP 响应的主机，包括 403 和 404。核心检查仍按预期状态码判断。出口优先对比配置的预期 IP，否则使用本轮 IPv4 出口。没有有效回显时显示未验证，不计入出口异常。探测结果不证明 Claude 进程实际使用相同出口。

`claude-damn.Cli.exe domain-audit` 复用完整检查，逐项输出结果，只有所有主机状态正常且出口一致才返回 0。

</details>

<details>
<summary><strong>本机隐私检查与规则覆盖范围</strong></summary>

- **隐私检查**：运行 `claude-damn.Cli.exe privacy-audit` 可查看脱敏的本机检查结果，桌面工具里的 CLI 体检也包含此报告。它检查 Desktop 活跃目录的两个 JSON 配置、Crashpad 目录、CLI 用户设置、当前工作目录和进程路径，不调用外部 CLI。报告会按桌面版日志说明最近一次启动是否上报了使用事件，说明 Claude Code 的遥测开关是否已关闭，并列出 `~/.claude/telemetry` 中没有发送成功的使用事件文件数、大小和最近时间，不读取其内容。CLI 体检遇到其他方式安装的 Claude Code 时会运行一次 `claude --version`。字段缺失不能证明遥测已关闭。报告不读取对话或转储正文，也不验证转发服务的最终出口。
- **规则覆盖范围**：除 Desktop 安装目录外，规则还覆盖桌面内置版本，以及用官方脚本、npm、pnpm、Yarn、Bun、Volta、nvm、fnm、Scoop 或 WinGet 安装的 Claude Code EXE。其他位置的 Claude Code 不受保护，启用 CLI 防护和运行 CLI 体检时会列出它的路径。共享 Node 解释器、外部代理和任意工具进程不自动加入。候选路径数量不代表已生效的规则数量。
- **升级后**：请刷新 WFP 和已启用的 TCP-only 规则。严格模式禁止回环时，本机 API 转发可能无法使用。
- **精简环境变量**：启动 claude-damn 前设置环境变量 `CLAUDE_DAMN_MINIMAL_ENV=1`，可让直接启动的 Desktop EXE 仅继承基本 Windows 环境变量。此选项可能影响依赖自定义环境的工具，默认关闭，不适用于 MSIX 系统激活或独立 CLI。账号切换不会隔离整个 Windows 用户配置。

</details>

## CLI 命令行参考

`claude-damn.Cli.exe` 在程序安装目录中，与主界面共用同一套核心，适合脚本和无界面巡检。

**检查**

| 命令 | 说明 |
| :--- | :--- |
| `check` / `checkdetail` | 执行完整 24 项检测，启用严格出口时增加 `claude-routing` 第 25 项 |
| `check-item <check-id>` | 真单项复检并按最小依赖刷新关联项 |
| `set-region` | 切换节点后重新探测出口国家、时区与期望 Locale |
| `live-audit [--t3]` | 核对实时线路与遥测。`--t3` 只核对 T3 Code 专用程序的 TCP 连接，仅 Desktop 在线时不通过 |
| `privacy-audit` / `domain-audit` | 检查本机遥测与隐私设置，或逐个检查 Claude 域名的可达性和出口 |
| `desktop-privacy [--save-baseline]` | 输出脱敏报告并对比本地基准。仅指定参数时保存或替换基准。返回 0 表示版本和组件状态可读，1 表示无法完整判断，2 表示参数或操作错误。 |
| `disconnect-test` / `wfp-loopback-test` | 离线模拟断线决策，或用临时规则自测 WFP 阻断 |

**独立网关与浏览器**

| 命令 | 说明 |
| :--- | :--- |
| `gateway-start --claude-only` / `gateway-start --system-tun` | 启用独立网关，或启用托管网关（影响系统路由和 DNS） |
| `gateway-status` / `gateway-flow` | 查看网关状态或流量数据 |
| `gateway-stop` / `gateway-disable` | 停止转发并保留阻断，或停用网关并恢复普通模式 |
| `gateway-browser [on\|off\|status]` | 让浏览器访问 Claude 相关域名时走独立网关、关闭或查看状态 |
| `browser [url]` | 打开 Claude 专用窗口，窗口内的所有网站都走独立网关。支持 `https://` 网址和 `http://localhost` 等本机网页 |
| `route <域名或网址>` | 查询 Clash 命中的规则、所走的节点，以及独立网关会不会拒绝。线路异常时退出码为 `1` |
| `direct-attempts` | 查看 WFP 拒绝记录，区分建立连接前、发送时、重新授权时和阶段未知。共享程序的记录可能来自其他会话 |
| `gateway-tools status` / `set` / `off` | 核验、指定或清空工具严格模式的路径 |
| `open-safe <http(s)://url>` | 启动禁用扩展与非代理 UDP 的一次性安全隔离浏览器，独立网关模式下走网关 |

**Claude CLI 与 T3 Code**

| 命令 | 说明 |
| :--- | :--- |
| `claude [参数...]` | 在独立网关就绪时启动独立安装的 Claude CLI，返回它的退出码 |
| `gateway-cli [on\|t3\|off\|status]` | 接入全部独立 CLI、只接入 T3 Code 专用程序、关闭或查看状态 |
| `gateway-ssh [on\|off\|status]` | 让 Claude 启动的 ssh 走独立网关、关闭或查看状态，自动维护 `~/.ssh/config` 末尾的几行 |
| `ssh-config` | 只输出这几行，供手动添加 |
| `t3-check` | 逐项检查 T3 Code 的专用程序、Claude 提供方设置和登录状态，有问题时退出码为 `1` |

**诊断与记录**

| 命令 | 说明 |
| :--- | :--- |
| `rules-status` / `cli-info` | 审计 Clash 置顶规则，或查看本机每份 Claude Code 的版本和受保护的进程 |
| `diagnose-proxy [--proxy <url> \| --config <file.json>]` | 独立代理传输诊断（零状态副作用，退出码 `0`/`1`/`2`） |
| `block-history [1\|7\|30]` | 列出每次阻断的时间、原因、相关程序和解除时间，默认 7 天 |
| `session-audit [1\|7\|30]` | 只读扫描近 1、7 或 30 天的本地工具记录，默认 24 小时。扫描不完整或参数错误时返回 2 |
| `privacy-guard status\|monitor\|ask\|block\|off` | 查看配置、仅提醒、逐次确认、直接拦截、关闭。命令行切换会直接修改设置 |
| `network-history [1\|7\|30]` | 读取结构化网络事件历史 |
| `export-diagnostics <file.zip>` | 导出剔除 IP、API Key 与账号敏感信息的脱敏诊断包 |

**账号**

| 命令 | 说明 |
| :--- | :--- |
| `status` / `switch <A\|B\|C\|D> [--no-launch]` | 查询当前槽位或执行 Fail-Closed 原子账号切换 |
| `snapshot-export <A\|B\|C\|D> <file.csnap>` | 导出 `CSNAP001` 加密快照 *（密码经 stdin 传入）* |
| `snapshot-import <file.csnap> <A\|B\|C\|D>` | 导入 `CSNAP001` 加密快照 *（密码经 stdin 传入）* |

**设置**

| 命令 | 说明 |
| :--- | :--- |
| `get-client` / `set-client <mode>` | 查看或设置代理客户端模式（`auto` / `clash-verge` / `flclash` / `clash-nyanpasu` / `mihomo-party` / `v2rayn` / `sing-box` / `wireguard` / `other`） |
| `get-flclash-controller` / `set-flclash-controller <port\|127.0.0.1:port\|auto>` | 查看或配置 FlClash 本机控制端口 |
| `get-clash-folder` / `set-clash-folder <文件夹\|auto>` | 查看或设置 Clash 配置文件夹，便携版需要设置 |
| `tcp-only-enable` / `tcp-only-status` / `tcp-only-disable` | 启用、查询或关闭 Claude 专用出站 UDP 阻断规则 |
| `get-check-config` / `set-check-config '<json>'` | 读取或更新检查策略配置（`tcpOnlyEnabled`、`disabled`、`webrtcPolicy`、`ipReputation` 等） |

**指定出口验证**

| 命令 | 说明 |
| :--- | :--- |
| `routing-preview [json]` | 只读预检已保存配置或 JSON 草稿 |
| `routing-scope` | 输出 Claude 保护范围、进程、规则和出口证明状态 |
| `routing-simulate <current.json> [proposed.json]` | 离线比较分流规则，不修改配置或阻断状态 |
| `routing-acceptance <records.json>` | 检查脱敏双出口验收记录，退出码 `0`/`1`/`2` |

## 工作原理

主界面和命令行以普通权限运行。需要管理员权限的操作都交给管理员助手，两者通过受限的命名管道通信。

```mermaid
flowchart TB
    subgraph UI["用户态入口（普通权限）"]
        App["claude-damn.App（WPF 主界面 / 托盘 / WebView2 ICE）"]
        Cli["claude-damn.Cli（无界面命令行入口）"]
    end

    subgraph Core["claude-damn.Core（共享核心）"]
        Engine["24 项检测引擎 & Fail-Closed 策略评估"]
        Accounts["A–D 原子账号隔离 & CSNAP001 加密快照"]
        Updater["GitHub Release OTA 校验器（SHA-256）"]
    end

    subgraph Helper["claude-damn.Helper（提权管理员助手）"]
        Pipe["ACL 受限命名管道（pipe.token 鉴权）"]
        WFP["WFP 内核出站锁（fwpuclnt.dll / ALE_AUTH_CONNECT）"]
        FW["Windows 防火墙 COM（急停阻断 & TCP-only UDP 阻断）"]
        Repair["进程树急停 / 时区恢复 / IPv6 治理 / Clash 规则修复"]
        Gateway["独立网关（127.0.0.1:37429）"]
    end

    subgraph Target["受保护目标"]
        Claude["Claude Desktop（EXE / MSIX）"]
        ClaudeCli["Claude CLI / T3 Code（可选接入）"]
    end

    subgraph Exit["出口（按工作模式选择）"]
        TUN["VPN / TUN 虚拟网卡（Fake-IP / 拆分路由）"]
        Upstream["SOCKS5 上游（如本机 Clash）"]
    end

    App --> Engine
    App --> Accounts
    App --> Updater
    Cli --> Engine
    Cli --> Accounts

    Engine -->|"鉴权 IPC"| Pipe
    App -->|"鉴权 IPC"| Pipe
    Pipe --> WFP
    Pipe --> FW
    Pipe --> Repair
    Pipe --> Gateway

    WFP -.->|"仅放行 TUN 网卡或网关端口"| Claude
    WFP -.-> ClaudeCli
    FW -.->|"急停 / UDP 阻断"| Claude
    Claude -->|"普通模式"| TUN
    Claude -->|"独立网关模式"| Gateway
    ClaudeCli -->|"独立网关模式"| Gateway
    Gateway --> Upstream
```

图中未画出可选的托管网关。

<details>
<summary><strong>防护、账号和数据的实现细节</strong></summary>

| 防护机制 | 核心说明 |
| :--- | :--- |
| **WFP 内核出站锁 + 防火墙急停双层协同** | 可选启用原生 WFP (`fwpuclnt.dll`) `ALE_AUTH_CONNECT` TUN-only 出站白名单（支持可选放行本机回环以兼容本地 MCP/代理；启用时会主动结束当前用户既有 Claude Desktop 进程并复核退出，避免旧连接绕过内核过滤），支持 **TUN 网卡断开重连后自动重绑 WFP** 并修复 junction 路径重复导致的 `stale` 误报；同时保留异常触发时的幂等 `HNetCfg.FwPolicy2` 防火墙阻断 + 归属校验进程树急停，以及高并发 Helper 命名管道查询。 |
| **Claude TCP-only *(独立设置，默认关闭)*** | 在专用规则组 `claude-damn.<SID>.TcpOnly` 下阻断已识别 Claude EXE/MSIX 的全部出站 UDP（所有端口、接口与配置），不包含代理内核。启用、启动恢复与显式修复均验证旧会话退出并读回规则；开启后规则缺失、过期或证据不足均阻止启动，不可被可选检查降级。正常退出与卸载仅清理本用户托管规则，保留开关以便下次启动重建。*（可能影响语音、视频或其他实时功能。）* |
| **Fail-Closed 阻断锁定与安全启动门禁** | 异常触发阻断后持续锁定状态，Claude 退出、claude-damn 退出或更新、管理员助手重启和 5 秒轻量巡检都不会自动解封；阻断期间若 Claude 重新启动会再次强制终止。提供「安全启动 Claude」按钮与托盘入口，仅在未阻断且硬性环境检查全部通过时放行启动（兼容 EXE 与 MSIX）。 |
| **系统代理与 TUN 双路径一致性 & 严格路径门禁** | 检测到系统 HTTP 代理启用时并行探测代理路径与绕过代理的 TUN 路径，面板保留两类证据并在国家或出口分歧时阻断。代理客户端或 VPN/TUN 网卡离线时立即跳过所有外网探针，杜绝真实 IP 直连暴露。 |
| **多代理客户端识别与多源出口兜底** | 支持 `auto` / `Clash Verge` / `FlClash` / `Clash Nyanpasu` / `Mihomo Party` / `v2rayN` / `sing-box` / `WireGuard` / `other`，优先识别 `198.18.*` Fake-IP TUN 与 `0.0.0.0/0` 默认路由。IPv4 出口按 Cloudflare trace → `ipinfo.io` → `ipwho.is` → `api.ip.sb` 兜底。普通模式、独立网关和手动地区适配均通过 `ipinfo.io` 或 `ipwho.is` 获取实际出口的 IANA 时区。仅当公网 IPv4、国家代码均与探测结果一致且 Windows 支持该时区时才同步。无法核实时保留当前时区，不按国家推测。 |
| **双安装态兼容 & 单实例异步防卡死** | 自动发现 `%LOCALAPPDATA%\AnthropicClaude`、`%LOCALAPPDATA%\Programs\Claude` 与 MSIX `WindowsApps\Claude_` 及其 `Claude-Data\<PFN>` 数据目录。互斥锁（`Local\claude-damn.SingleInstance`）防双开并唤起已有窗口；后台异步巡检 + 超时保护 + 托盘有序退出，避免检查与退出互相干扰。 |
| **账号切换** | 切换前先通过环境门禁，阻断锁定或环境检查异常时拒绝切换。采用进程互斥锁（`Local\claude-damn.AccountOp`）、`.new`/`.previous` 暂存换位、残留恢复保护和原子指针提交，失败自动回滚。数据独立存储在 `%LOCALAPPDATA%\claude-damn\accounts`。 |
| **`.csnap` 加密快照** | 完整兼容 `claude-switcher` 的 `CSNAP001` 格式：**PBKDF2-HMAC-SHA256** 200,000 次迭代 + **AES-256-CBC** + **HMAC-SHA256** 先加密后认证，解压时逐项校验，防止 Zip-Slip。 |
| **环境修复** | 由已提权的管理员助手执行。只对泄漏的非 VPN 网卡禁用 IPv6 绑定。按 Clash 模式修复 Clash Verge `Script.js`：自动识别代理组，保留已有 `main`，重启并校验 `/rules`，失败自动回滚。同时清理旧 `Merge.yaml`。 |
| **日志与诊断包** | 结构化网络历史含时间和事件类型，阻断事件另记原因，不含地址、PID 和路径。诊断 ZIP 中的 `network-events.log` 只有时间和事件类型。本机回退快照 `config.json.previous` 去除了 IP 信誉 API Key，仍含目标 IP 和域名，不随诊断包导出。 |

</details>

## 开发

### 从源码构建

需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)。Node.js 可选，用于检查 `leak-check.js` 的语法。

```powershell
# 完整构建：检查脚本，生成自带运行时的程序，输出到 publish\win-x64（约 180 MB）
.\build.ps1

# 构建并安装（管理员 PowerShell）
.\install.ps1
```

开发时先启动管理员助手，再启动主程序：

```powershell
dotnet run --project src\claude-damn.Helper\claude-damn.Helper.csproj
dotnet run --project src\claude-damn.App\claude-damn.App.csproj
```

### 发布新版本

推送 `claude-damn-vMAJOR.MINOR.PATCH` 标签后，[发布工作流](./.github/workflows/claude-damn-release.yml)会生成 Windows x64 压缩包和 SHA-256 清单。标签必须带说明，说明会成为发布页的正文，也会显示在用户的更新提示里。第一个二级标题（`## `）用作提示中的摘要，「更新方式」一节只留在发布页：

```powershell
git tag -a claude-damn-v1.2.3 --cleanup=verbatim -F notes.md
git push origin claude-damn-v1.2.3
```

要修改已发布版本的说明，用同样的方法推送 `release-notes-v1.2.3` 标签。安装包不会改动。

### 目录结构

```text
claude-damn/
├── src/
│   ├── claude-damn.App/     # WPF 主程序、系统托盘、WebView2 ICE 探测与程序图标
│   ├── claude-damn.Core/    # 24 项检测引擎、WFP/路由/网络探测、A–D 账号、CSNAP001、OTA
│   ├── claude-damn.Helper/  # 提权命名管道助手（WFP、防火墙 COM、TCP-only、一键修复）
│   └── claude-damn.Cli/     # 复用核心库的命令行工具
├── assets/                  # README 使用的宣传片、动图和群二维码
├── .github/workflows/       # 构建检查、标签发布和发布说明更新
├── build.ps1                # 完整验证与共享运行时发布脚本
├── build-ota.ps1            # 发布打包脚本
├── install.ps1              # 管理员安装与清理卸载脚本
├── install.cmd              # 双击安装，参数与 install.ps1 相同
├── install-gateway.ps1      # 网关上游配置与托管网关安装脚本
├── prepare-t3-code.ps1      # T3 Code 专用 Claude 程序准备脚本
├── apply-update.ps1         # SHA-256 校验 OTA 替换与回滚脚本（UTF-8 BOM）
├── LICENSE                  # AGPL-3.0 许可证全文
└── THIRD_PARTY_NOTICES.md   # 第三方开源组件说明
```

## 参考项目与致谢

- [**YOURSJEYO/claude-switcher**](https://github.com/YOURSJEYO/claude-switcher) — 本项目的上游灵感与核心设计参考来源，参考并兼容了其 Windows CLI 命令接口、`A–D` 多账号隔离槽位、`keep-in-workspace.txt` 共享白名单、Clash 置顶规则约定以及 `.csnap`（`CSNAP001`）加密快照二进制格式。
- [**MyIPScan/leak-check**](https://github.com/MyIPScan/leak-check)（`@myipscan/leak-check` `1.0.4`，MIT）— 本项目内置 WebView2 浏览器端 WebRTC 候选地址收集逻辑基于该开源项目调整实现，详情见 [`THIRD_PARTY_NOTICES.md`](./THIRD_PARTY_NOTICES.md)。

## 许可证

© 2026 claude-damn 贡献者。本项目采用 [GNU Affero 通用公共许可证第 3 版（AGPL-3.0-only）](./LICENSE)。你可以使用、修改和分发本项目。分发程序或修改版，或让他人通过网络使用修改版时，须按同一许可证提供对应的源代码。第三方组件沿用各自的许可证，见 [`THIRD_PARTY_NOTICES.md`](./THIRD_PARTY_NOTICES.md)。
