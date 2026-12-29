<div align="center">

<img src="./src/claude-damn.App/Assets/claude-damn-icon.png" alt="claude-damn logo" width="168" />

<h1>claude-damn</h1>

<p><strong>Network Protection &amp; Multi-Account Isolation for Claude on Windows</strong></p>

<p>Protects Claude Desktop, Claude CLI, and Claude in T3 Code</p>

<p>
  Independent gateway &middot; Blocks Claude on faults &middot; 24 environment checks &middot; Multiple accounts &middot; Automatic updates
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
  <a href="#community-and-feedback"><img src="https://img.shields.io/badge/QQ%20group-1138961789-12B7F5?style=flat-square&logo=qq&logoColor=white" alt="QQ 1138961789" /></a>
  <a href="https://t.me/+kHQEGIKWLtllNTI1"><img src="https://img.shields.io/badge/Telegram-Join%20group-26A5E4?style=flat-square&logo=telegram&logoColor=white" alt="Telegram" /></a>
</p>

<p>
  <a href="./README.md">简体中文</a> &middot;
  <strong>English</strong> &middot;
  <a href="./README.ja.md">日本語</a>
</p>

<p>
  <a href="#quick-start">Quick Start</a> &middot;
  <a href="#features">Features</a> &middot;
  <a href="#community-and-feedback">Community</a> &middot;
  <a href="#tun-only-mode-alongside-system-proxy">TUN-Only Mode</a> &middot;
  <a href="#24-point-check-matrix">Checks</a> &middot;
  <a href="#cli-reference">CLI</a> &middot;
  <a href="#how-it-works">How It Works</a> &middot;
  <a href="#development">Development</a>
</p>

<a href="./assets/claude-damn-promo-web.mp4?raw=true"><img src="./assets/claude-damn-promo.webp" alt="claude-damn promo clip: independent gateway, blocking on faults, telemetry blocking, IP scoring, and T3 Code setup" width="100%" /></a>

<p><sub>Silent preview. <a href="./assets/claude-damn-promo-web.mp4?raw=true">Download the full 70-second video</a> (Chinese captions, music, 1080p, 9.9 MB). The interface shows simulated data.</sub></p>

</div>

---

> [!NOTE]
> **claude-damn** is a Windows tool that keeps Claude from bypassing your proxy and exposing your real IP. It restricts Claude's connections with the built-in **Windows Filtering Platform (WFP)**, blocks Claude as soon as it detects a fault, and checks for IPv6, DNS, route, and WebRTC leaks. It supports Claude Desktop (classic EXE and MSIX). With the independent gateway on, it can also protect a standalone Claude CLI and T3 Code. This is not an official Anthropic product.

## Operating Modes

Only one mode runs at a time. Normal mode is the default.

| Mode | Best for | Effect on other apps | How to turn it on |
| :--- | :--- | :--- | :--- |
| [**Independent gateway**](#first-use) | Sending only Claude through a chosen proxy, or protecting Claude CLI and T3 Code | No TUN. System routes, proxy, and DNS stay unchanged | **Overview** → **Traffic path** → **Turn on gateway** |
| [**Normal mode**](#tun-only-mode-alongside-system-proxy) | Setups that already use a TUN from Clash or a similar client | System proxy stays unchanged. Timezone sync and Clash rule repair affect other apps | On by default. Turn on WFP strict mode in Settings |
| **Managed gateway** | Sending Claude's TCP, UDP, and DNS to one SOCKS5 upstream | **Changes the system default route and DNS** | Set the upstream with `install-gateway.ps1`, then run `gateway-start --system-tun` |

The app is available in English and Chinese. It follows the Windows display language, and you can change it at the top of **Settings**. Tool names and messages below use the English interface. Log files, `claude-damn.Cli.exe` output, and the release notes are in Chinese.

The independent gateway syncs the Windows time zone for all apps by default. On startup, exit changes and reconnection, it queries ipinfo.io or ipwho.is through the gateway upstream. It changes the time zone only if the reported IP and country match the verified exit. A failed lookup leaves the time zone unchanged and does not block launch. Turn off **Sync Windows time zone with the independent gateway** under **Settings → Exit and region** and save, or exit from the tray, to restore the original time zone. Disabling the **Time zone match** check also disables sync.

## Quick Start

### Requirements

- Windows 10 or 11 (x64). Installing and uninstalling need administrator rights
- [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/), used for the WebRTC check
- A running proxy. The independent gateway needs its local SOCKS5 port. Normal mode needs its TUN turned on

### Install

1. Download `claude-damn-<version>-windows-x64.zip` and `SHA256SUMS-release.txt` from [GitHub Releases](https://github.com/snowpear-lab/claude-damn/releases/latest).
2. Compute the SHA-256 of the archive in PowerShell and compare it with the value in `SHA256SUMS-release.txt`:
   ```powershell
   Get-FileHash .\claude-damn-*-windows-x64.zip -Algorithm SHA256
   ```
3. Extract to a folder of its own, double-click `install.cmd`, and approve the administrator prompt.

The app is installed to `%ProgramFiles%\claude-damn\App`, starts when you sign in to Windows, and gets a desktop shortcut. To just try it, run `claude-damn.App.exe` directly.

<details>
<summary><strong>Install to another folder</strong></summary>

Run this in the extracted folder:

```powershell
.\install.cmd -InstallDir D:\Apps\claude-damn
```

Use a dedicated folder. Installation stops if it holds other files.

> [!IMPORTANT]
> The Helper starts at logon with the highest privileges. Only administrators should be able to write to a custom installation folder. Otherwise another program could replace the Helper and gain administrator rights.

</details>

### First Use

To protect only Claude, use the independent gateway:

1. Quit Claude completely and keep Clash Verge or FlClash running.
2. On the **Overview** page, find **Traffic path** and click **Turn on gateway**. Confirm the upstream address and approve the administrator prompt. If detection fails, click **Set upstream** and enter your local SOCKS5 port.
3. Wait for the full check to pass, then click **Safe start** to open Claude Desktop.
4. To protect T3 Code, click **Connect T3 Code** or **Start T3 Code** on the home page and confirm.

If you use v2rayN, sing-box, or a similar proxy, read [how each proxy is verified](#network-protection) first. To stay on TUN, see [TUN-Only Mode](#tun-only-mode-alongside-system-proxy).

**Optional Clash Verge mixed port**

Under **Traffic path → Set upstream → Customize the Clash Verge mixed port**, enter a port or select **Suggest a free port**. Suggestions do not change any settings. Quit Claude and Clash Verge, click **Save to Clash Verge**, and confirm the folder. Each changed file gets a .bak backup in the same folder. Restart Clash Verge and check the active port. For the independent gateway, click **Detect** and then **Save and turn on**. Update apps with a fixed proxy port, such as Git, separately. To revert, repeat with the old port. Changing ports does not disable device checks.

### Updates

claude-damn looks for a new version on GitHub when it starts and every 6 hours while it runs. If GitHub cannot be reached, it tries again after 15 minutes. When there is a new version, a notice appears at the top of the main window and in the system tray; click **See what's new** to read the changes, then confirm to download and install. If you skipped versions, their notes are listed too. The notes are in Chinese. You can also click **Update check** at any time.

- Installing an update first closes all Claude programs, including Claude Code sessions. Save your work before you start.
- An update is installed only after its SHA-256 checksum matches and you approve the administrator prompt. A failed update rolls back automatically. Only the latest previous version is kept.
- Account data and settings are in `%LOCALAPPDATA%\claude-damn`. Updates do not change them.
- An enabled independent gateway starts again by itself after an update and forwards traffic only once the exit check passes. If it is still not running, click **Restart gateway** on the home page, then run **Full check**.

<details>
<summary><strong>Upgrade from an older version</strong></summary>

- **Installed in `D:\Apps\claude-damn`**: **Update check** keeps using that folder. To move to the new default location, download the new release and run `install.cmd`, then delete the old folder once everything works.
- **Older installations whose program names start with `ClaudeDesktop`**: These no longer receive updates, and **Update check** finds nothing new. Close Claude, exit the old app from the tray, and back up the installation and user data. Then download the new release and run `install.cmd -InstallDir <the old dedicated installation folder>`. The installer mirrors that folder, moves the old data to `%LOCALAPPDATA%\claude-damn`, and updates your managed rules and startup tasks. It stops if both data directories exist. Extracting a ZIP alone does not migrate data.
- **The old version hangs during a check**: Opening the app again only brings up the same process. End the old process first, then start the new version.

</details>

### Exit and Uninstall

The window close button only hides claude-damn in the system tray. To exit, choose **Exit and close all Claude** from the tray menu. This first ends Claude Desktop and every Claude Code session. It then restores your original Windows timezone, removes the firewall rules, and lifts the WFP outbound lock. If Claude is blocked when you exit, the block stays: Claude is offline until you open claude-damn again and the check passes.

To uninstall, run this in the extracted folder:

```powershell
.\install.cmd -Uninstall
```

This removes the network rules, startup tasks, shortcut, and the telemetry variables it added to the Claude Code settings, restores the timezone, and deletes the program folder. If the folder holds other files, the whole folder is kept. Account data and settings stay in `%LOCALAPPDATA%\claude-damn`.

## Features

### Network Protection

- **Independent gateway**: WFP (Windows Filtering Platform) allows Claude to reach only the gateway port over TCP. UDP, QUIC, and connections that skip the proxy are blocked. Other apps keep their routes and DNS. The home page shows live upload and download rates, connections, latency, and failures.
- **Blocking on faults**: When a fault is detected, Claude loses its connection and is closed at once, and the independent gateway drops and refuses its connections. The block does not lift by itself, and Claude is closed again if it is reopened in the meantime. The block also stays after claude-damn exits. Open it again and pass the check, then you can unblock. **Safe start** opens Claude only when nothing is blocked and every required check passes.
- **New exits need your confirmation**: The independent gateway records the exit IP in use at its first passed check. If the exit later changes to another IP, Claude stays offline until you click **Confirm the new exit** on the home page. A confirmed exit is not asked about again. If you do not want this, turn off the exit IP allowlist under **Settings** → **Exit and region**.
- **Environment checks**: [24 checks](#24-point-check-matrix) cover the proxy, routes, exit, IPv6, DNS, WebRTC, timezone, and IP quality. IP quality is looked up only when you click “Check IP quality”. The result is advisory and never blocks Claude. By default, the lookup sends your exit IP to IPQuery, ProxyCheck, and IPLocate. You can use your own endpoint or turn it off.
- **Telemetry blocking**: One switch in **Settings** covers Desktop usage events and crash reports, the device link, analytics services, and Claude Code usage and error reporting, including sessions inside the desktop app. For Claude Code it adds `DISABLE_TELEMETRY` and `DISABLE_ERROR_REPORTING` to the user settings and removes them when you turn it off. It is off by default. While it is on, Remote Control and some new features do not work, and diagnostics can be affected. Desktop sends its usage events and crash reports to `claude.ai`, the same address as the chat, so claude-damn starts Desktop with `CI=false`, which makes Desktop hold them back. This is undocumented and can stop working after an update; `claude-damn.Cli.exe privacy-audit` checks it in the Desktop log. Programs that Claude starts see the variable too, and the few that only test whether `CI` exists will act as in CI. In normal mode this does not reach the MSIX version. Your account, exit IP, chats, and the system details sent with them cannot be blocked, nor can performance data from the claude.ai page. The device link (`bridge.claudeusercontent.com`) registers your computer name so that phone and cloud sessions can use this PC; with it blocked they cannot, and Claude in Chrome may not work. The device link and analytics services are blocked only in independent gateway mode, where the home page also lists each blocked service, domain, time, and count, separately for Desktop, the Claude Code inside Desktop, and the standalone CLI.
- **Verified exit**: Optional. It adds the hard check `claude-routing` to the 24 checks. Click **Preview these settings** in **Settings** to see the result first. Passing the strict check needs a controlled gateway attestation service that you deploy yourself. Ordinary proxy rules and IP probes cannot prove the actual public exit on their own.

When the independent gateway uses a local proxy, how it is verified depends on the proxy client:

| Local proxy | How it is verified | Notes |
| :--- | :--- | :--- |
| Clash clients with a live controller | Reads the current mode, rules, and node. Within about 1 second, pauses forwarding and closes existing connections if the node or mode changes, Clash switches to direct mode, a proxy group points to DIRECT, or the route of `claude.ai` cannot be verified. Forwarding resumes once the new exit is verified | Global mode with a single proxy node selected is recommended. Load-balance groups are not supported. In rule mode, only the affected site is refused if it would connect directly, if its rule cannot be evaluated, or if a Claude domain uses a different node than the verified exit. If the provider changes the exit IP of the same node, it takes about 10 seconds to notice |
| v2rayN, sing-box, and others | Checks the exit only. Under **Set upstream**, tick **This is v2rayN, sing-box or another proxy. Check the exit only**, and set an expected exit IP or country first | If the proxy switches exits on its own, it can take about 15 seconds to notice, so this protects less than Clash |

### Claude CLI and T3 Code

A standalone Claude CLI in your terminal or in T3 Code is not protected by default. To add it, click the gear on the T3 Code card on the **Overview** page and turn on **Claude CLI protection**.

- After that, start the CLI in a terminal with `claude-damn.Cli.exe claude`. Plain `claude` loses its connection.
- If T3 Code signs in with a Claude account while your terminal `claude` must keep using a local API relay, tick **Protect only the T3 Code program** before you turn protection on.
- When you first start T3 Code from the home page, claude-damn asks for confirmation and configures the proxy and related settings of the Claude providers. If the dedicated Claude program is not signed in, it opens the official Claude sign-in. T3 Code opens after you authorize in the browser.
- The dedicated program does not update along with your local Claude Code. When you need a newer version, use **Update Claude for T3 Code** on the **Tools** page.
- Desktop and the connected CLI are checked, blocked, and recovered separately. A fault in a shared exit can affect both.

### ssh Started by Claude

ssh does not read the proxy environment variables. When Claude runs it, it connects to the server directly, which gets Claude blocked in independent gateway mode. Once the independent gateway is on, claude-damn asks one time whether ssh should use the gateway too. If you agree, it adds a few lines to the end of `~/.ssh/config`. It updates them when the installation folder changes, and removes them when you turn off the gateway or uninstall. You can change this later under "Set upstream" on the status page, or with `claude-damn.Cli.exe gateway-ssh on` or `off`.

- Only ssh started by Claude uses the gateway. Your terminal keeps its ssh configuration, but strict mode also blocks direct connections from your terminal if you list the same executable path. An existing `ProxyJump` still works, and the jump host is reached through the gateway too. Hosts that already have a `ProxyCommand` keep it and do not automatically use the gateway.
- If the gateway is not running, Claude is blocked, or the node does not allow the ssh port, the connection fails and never falls back to a direct one. Open ssh sessions also end when the gateway has to verify the exit again.
- Only its own lines are changed. The rest of the file stays as it is, and a backup is kept as `config.claude-damn.bak`. If a change would not be safe, the file is left alone and you are told why.
- ssh in your own terminal takes about half a second longer to start, because it first checks whether Claude started it.
- To add the lines by hand, print them with `claude-damn.Cli.exe ssh-config` and put them at the end of the file.

### Claude in Your Browser

Both options go through the independent gateway. When the gateway is not running, Claude does not open and never falls back to a direct connection. While Claude Desktop is blocked, both options are cut as well and return after you unblock.

| | Claude in the browser | Claude window |
| :--- | :--- | :--- |
| Best for | Keeping your everyday browser | Signing in to and using Claude separately |
| Sites sent through the gateway | Claude pages, sign-in, and checkout. Other sites are unaffected | Every site in the window, so a new Claude domain cannot connect directly |
| How to open it | Turn it on under **Traffic path** → **Set upstream**. Off by default | Click **Open window** under **Traffic path**, or choose **Open Claude window** from the tray menu |
| Sign-ins | Same as your everyday browser | Kept separately |
| Notes | Writes a Windows proxy script. The system proxy takes priority while Clash has it on | Uses your installed Chrome or Edge. Global mode in Clash is recommended, because some sign-in pages can be refused in rule mode |

### Multiple Accounts

- **Four slots, A–D**: Each slot keeps its own sign-in and data. You can name the slots, and the names stay on this PC. Switching is refused while Claude is blocked or the environment check fails. A failed switch rolls back, and one cut short by a power loss is recovered.
- **Clearing an archive**: Archives you no longer need can be cleared after a confirmation. This cannot be undone.
- **Shared files**: Paths listed in `keep-in-workspace.txt` are shared by all accounts. Absolute paths, `..` traversal, and symlinks are rejected.
- **Encrypted snapshots**: Back up any account, including the one in use, to a password-protected `.csnap` file, and import it into any empty slot. The format is compatible with `claude-switcher`.

### Tools

Select **Checks & logs**, **Route test**, **Privacy**, **Plugins** or **Maintenance**. Each section keeps its last result during this session. The plugin list refreshes when you return.

After the first network check at startup, the app checks Desktop and Claude Code privacy settings and existing plugin preferences in the background. See **Tools → Privacy** for the timestamped report. A tray notification flags possible proxy conflicts, telemetry mismatches or unreadable plugin settings. Network blocks take priority. This check does not affect launch decisions, run plugins, scan conversations, change settings or save a baseline.

Open **Tools → Plugins** to review and toggle existing Claude Code user preferences and LiteLoaderCC plugins. Quit Claude Desktop before changing LiteLoaderCC switches. The list shows saved preferences. Project or managed settings can override them. Viewing the list runs no plugins. The tool does not install a loader or modify the Desktop application.

Open **Tools → Privacy → Claude Code privacy** to check usage statistics, errors, surveys, feedback commands and nonessential traffic in the current user settings. You can disable surveys, feedback or nonessential traffic after confirmation. **Disabling nonessential traffic also disables automatic updates and Remote Control.** Existing settings are preserved. Undo removes only options added here that still have the value `"1"`. Restart Claude Code sessions after a change.

**Tools → Privacy → Desktop privacy check** also flags potential proxy conflicts with the independent gateway. It reads the Claude Code user settings and the optional LiteLoaderCC proxy setting without loading plugins or saving proxy addresses. The report describes configuration and local evidence. It cannot confirm what reached a server.

- **One-click repair** (normal mode): Flushes the DNS cache, refreshes the WFP policy, syncs the timezone, disables IPv6 on leaking adapters, and repairs the Clash Verge rules. A failed rule repair rolls back.
- **Block history** and **Direct connections blocked**: See when, why, and by which program Claude was blocked, and which connections Claude tried without the independent gateway.
- **Live privacy monitoring** is off by default. Under **Tools → Privacy**, choose **Alert only**, **Ask each time** or **Block matches**, then select **Apply mode**. Changes apply to the default and existing dedicated T3 Claude Code profiles. Restart sessions and check the three tool events in `/hooks`. Reapply for new profiles. Use a recent [Claude Code hooks](https://code.claude.com/docs/en/hooks) implementation. Blocking on hook failure requires 2.1.295 or later.
  - Checks selected shell, file, URL and MCP arguments. Ordinary user paths only trigger alerts. Asking depends on the host and permission mode. Ask and block modes request denial on failed prechecks and request replacement of possible credentials in supported successful shell and MCP results. Other results and errors only trigger alerts. Matching can miss scripts or cause false alarms. It cannot undo execution, network requests or telemetry.
  - View up to 32 sanitized alerts in memory under **Configuration and recent alerts**. Tray delivery is best effort. Closing the tray leaves hooks installed. Turn monitoring off before moving the installation and restart sessions.
- **Local privacy audit**. Select **Scan** in diagnostics to check the last 24 hours of Claude Code sessions and subagent records under `~/.claude/projects` and dedicated T3 profiles. The scanner runs on demand, makes no network requests, blocks no actions and saves no report. It leaves the original transcripts in place.
  - Review tool calls, results (including errors) and local request snapshots for signs of voice and locale queries, online speech synthesis, proxy settings, user paths and possible credentials. A snapshot counts once per category when first referenced by a local request. The columns can overlap. None establishes delivery to a server.
  - Only counts and the three latest times per category and stage appear, with profile type and fixed labels. Text matches can be wrong. Other profiles, missing records and unsupported formats can leave gaps. Each scan reads up to 1 GiB, newest files first, with a 4 MiB limit per line. Skipped links, offline files and unreadable records are reported.
- **Route lookup**: Shows the Clash rule and node for a site, and whether the independent gateway accepts it.
- **Audits**: Check each Claude provider in T3 Code item by item, inspect every Claude Code on this PC, and diagnose the proxy transport.
- **Temporary isolated browser**: Turns off extensions and non-proxied UDP, opens the URL only after confirming that WebRTC exposes no local address, and deletes its temporary data when closed. In independent gateway mode every site goes through the gateway. Normal mode first confirms that the route to the internet uses the TUN.
- **Redacted diagnostics**: The exported ZIP leaves out IPs, API keys, and account secrets.

## Community and Feedback

- **Telegram group**: [Join here](https://t.me/+kHQEGIKWLtllNTI1).
- **QQ group**: **1138961789**. Scan the code below with QQ on your phone, or search for the number.
- **Bugs and ideas**: Open an [issue](https://github.com/snowpear-lab/claude-damn/issues) with your app version, operating mode, and proxy client.
- **Attaching logs**: Use **Export redacted diagnostics** on the **Tools** page. Do not post account details, API keys, or proxy subscription links in the groups or in issues.

<div align="center">

<img src="./assets/qq-group.webp" alt="QR code of the claude-damn QQ group, number 1138961789" width="260" />

</div>

## TUN-Only Mode Alongside System Proxy

This section applies to normal mode. Independent gateway mode passes `--proxy-server=http://127.0.0.1:37429` instead.

**claude-damn** lets Claude Desktop route exclusively through your VPN/TUN interface while other tools (such as Codex or browsers) continue using the Windows system proxy untouched:

- **Safe Launch & Post-Switch Auto-Launch** pass Electron's `--no-proxy-server` flag (via CLI arguments for classic EXE, and Windows app activation parameters for MSIX). Classic EXE child processes also strip inherited `HTTP_PROXY` / `HTTPS_PROXY` / `WS_PROXY` / `WSS_PROXY` / `ALL_PROXY` environment variables without altering system proxy settings.
- **Strict Kernel Enforcement**: Enable **WFP Strict Mode** and keep **"Allow loopback"** turned **OFF**. `--no-proxy-server` bypasses the system proxy while WFP blocks any non-TUN traffic—both layers complement each other and are not interchangeable.

> [!IMPORTANT]
> Fully close any running Claude Desktop instance before launching via claude-damn (existing instances are rejected so Electron single-instance forwarding cannot drop `--no-proxy-server`). Launching Claude directly from a desktop shortcut or Windows startup will not attach `--no-proxy-server`, and strict WFP will continue blocking loopback proxy connections. Downstream proxy node selection behind TUN remains governed by your Clash/TUN rules.

## 24-Point Check Matrix

The table describes normal mode. Independent gateway mode skips check 3 and uses check 4 to verify the gateway and its exit. Time zone sync is on by default. Time zone, IPv6, and exit stability checks do not affect launch. Checks 20–23 are advisory in every mode and show **Not checked** until you run the lookup. In gateway mode, the ASN check uses the same lookup. This mode adds `dns-leak`, which records `Warn` when Claude's own domains are looked up through Windows. Other websites opened in Claude Desktop's built-in browser are only listed. It does not affect launch either.

<details>
<summary><strong>Click to expand the complete 24-point check matrix</strong></summary>

| # | Check ID | Check | Cadence | Enforcement | Pass Condition & Failure Behavior |
| :---: | :--- | :--- | :--- | :--- | :--- |
| 1 | `claude-process` | Claude Process Tree | 5 s | Info | Current-user Claude process detected (not running is normal and records `Ok`) |
| 2 | `proxy-client` | Proxy Client | 5 s | **Hard** | Target or auto-detected proxy client/service online; failure blocks & skips external probes |
| 3 | `vpn-adapter` | VPN/TUN Adapter | 5 s | **Hard** | Virtual adapter `Up` with non-APIPA IPv4; failure blocks & skips external probes |
| 4 | `default-route` | Target Best Route | 5 s | **Hard** | Best route for probe targets & active Claude destinations uses TUN (split-route aware); bypass/read error blocks |
| 5 | `egress-ip` | Egress IP | ≤ 60 s / Context | **Hard** | Non-`CN`, matches country, fixed IP and optional IPv4 allowlist rules, and agrees between system proxy and direct TUN paths |
| 6 | `ip-consistency` | IP Stability | While running | Optional | Warns on a change or 3+ exits in 48 hours. Switching between allowed IPs is exempt. |
| 7 | `timezone` | Timezone Sync | Startup / 30 min | Optional | Windows timezone matches exit IANA mapping; auto-synced & restored on exit/uninstall |
| 8 | `locale` | System Locale | 30 min / Manual | Optional | The user's region format matches the expected region (`Warn`). Sync it under **Settings** → **Exit and region** |
| 9 | `dns` | DNS Resolution | 30 min / Context | Optional | Valid resolution collected; Fake-IP TUN matches `198.18.*` (`Unknown` on empty/error) |
| 10 | `ipv6` | IPv6 Egress | 30 min / Manual | **Hard** | No `::/0`, `2000::/3`, or `64:ff9b::/96` on non-VPN NICs; public IPv6 matches IPv4 country |
| 11 | `webrtc` | WebRTC Leak | Startup / 30 min | Toggleable *(Leak = Hard)* | Native STUN + WebView2 ICE show no non-VPN public IP; confirmed leaks **never** downgrade. Independent gateway mode verifies the WFP rules that block UDP instead |
| 12 | `active-connections` | Active Connections | 5 s | Policy | Dual-stack TCP/UDP read succeeds; established TCP uses `443` or loopback only |
| 13 | `helper-service` | Elevated Helper | 5 s | **Hard** | ACL-restricted named pipe responds with valid status |
| 14 | `wfp-policy` | WFP Outbound Lock | 5 s | **Hard** *(Strict)* | `active` when WFP strict mode is enabled (`off`/`stale`/`unavailable` blocks) |
| 15 | `firewall-readiness` | Firewall Readiness | 5 s | **Hard** | `BFE`/`MpsSvc` healthy, active profile enabled, local policy effective, rules readable |
| 16 | `clash-rules` | Clash Pinned Rules | 30 min / Manual | Optional | Pinned kernel rules match the merged domain list + 3 UDP STUN ports |
| 17 | `client-language` | Client Language | 30 min / Manual | Optional | Claude `config.json` `locale` prefix matches target (`Warn`) |
| 18 | `asn` | ASN Network Type | 30 min / Manual | Optional | `ipinfo.io` + `PeeringDB` classify exit as `Cable/DSL/ISP` (`Warn` otherwise) |
| 19 | `claude-domains` | Claude HTTPS | 30 min / Context | Optional | Valid HTTP numeric response (`2xx`/`3xx` normal; expected API `401` auth-required; `403`/`429` `Warn`) |
| 20 | `ip-rep-score` | IP Risk Score | Manual | Advisory *(Pluggable)* | Risk score below the threshold (25 by default; `Warn` at or above it). Uses IPQuery, cross-checked with ProxyCheck and IPLocate, or a custom HTTPS endpoint |
| 21 | `ip-rep-proxy` | IP Proxy Flags | Manual | Advisory *(Pluggable)* | Public proxy, VPN, and Tor flags all false (a hit is `Warn`) |
| 22 | `ip-rep-hosting` | IP Hosting Flag | Manual | Advisory *(Pluggable)* | Non-datacenter/hosting IP (a hit is `Warn`) |
| 23 | `ip-rep-blacklist` | IP Blacklist | Manual | Advisory *(Pluggable)* | No match in the Spamhaus DROP IPv4 list, checked locally (a hit is `Warn`). Custom endpoints must report `0` hits |
| 24 | `tcp-only-policy` | Claude TCP-Only | 5 s | **Hard** *(When On)* | Dedicated UDP-block rule group verified for current-user Claude EXE/MSIX (`Skip` when off) |

</details>

<details>
<summary><strong>Evidence Semantics, WebRTC DNS Pre-Resolution &amp; Verification Boundaries</strong></summary>

- **HTTP & Evidence Boundaries**: HTTP `2xx`/`3xx` indicates normal reachability; expected API `401` indicates transport reached the server and requires auth; `403`/`429`/other server errors show `Warn`; exceptions or missing responses show `Unknown`. None of these prove account standing or messaging availability. DNS verifies resolution/Fake-IP traits only; bound UDP endpoints do not prove transmitted traffic; claude-damn's WebRTC probe is independent of Claude's internal stack; firewall rule read-back does not substitute for packet capture; unconfigured, incomplete, or stale IP reputation sources never imply a clean IP.
- **TCP-Only Controls**: Enable via Settings (**Claude TCP-only**) or CLI (`set-check-config '{"tcpOnlyEnabled":true}'` / `tcp-only-enable`), query via `tcp-only-status`, or disable and clean up managed rules via `tcp-only-disable` (requires an online up-to-date Helper). TCP-only constrains UDP only—keep **WFP Strict Mode** enabled to restrict TCP exclusively to the TUN interface.
- **WebRTC `701` Handling & Pre-Resolution**: Prior to browser ICE probing, plain `stun:` hostnames are pre-resolved via system DNS into their IPv4/IPv6 addresses (preserving ports and transport parameters) to avoid spurious missing-family lookup errors; `stuns:` and TURN URLs remain untouched, and DNS failures preserve the original URL so real errors are still reported. If ICE gathering completes with public candidates matching the HTTP egress baseline, every native STUN probe succeeds matching the egress IP, and only `701 / STUN host lookup received error` remains for STUN hosts already verified by the native probe, WebRTC reports a non-blocking warning while preserving raw error and candidate evidence. Any unexpected public IP always fails and cannot be ignored or downgraded.

</details>

<details>
<summary><strong>Check rules and data sources</strong></summary>

- **Hard Checks *(Never Skippable or Downgradable in Normal Mode)***: Proxy client, VPN/TUN adapter, per-target Windows best route (`default-route`), egress IP, IPv6 active routing table (`::/0`, `2000::/3`, `64:ff9b::/96`) + forced IPv6 egress probe, elevated Helper service, firewall policy readiness, WFP strict mode, and TCP-only policy (when enabled). Independent gateway mode skips the VPN/TUN adapter check, verifies the gateway and its exit instead, and treats IPv6 results as advisory.
- **Route Verification & Evidence Freshness**: Resolves exact Windows best routes for specific probe targets and active Claude connections to catch split default routes and more-specific physical bypasses (excluding loopback/private/link-local connections while enforcing `198.18.*` and public destinations, and avoiding false positives on ULA-only IPv6 TUNs); direct TUN HTTP probes verify the egress interface prior to connecting. Network context changes trigger full re-checks; same-adapter egress baselines refresh at most every **60 s**. Every `Evidence` payload records `observed_at`, `cached`, `collection_state`, and `collection_error`—collection failures or empty readouts never fake green.
- **Policy & Optional Checks *(True Single-Item Recheck, Per-Item `Skip`, Optional `Warn` Downgrade)***:
  - Claude process tree & active dual-stack connections (allows TCP `443` and loopback; flags non-443 remote ports)
  - 48-hour egress IP history while Claude is running (`claude-usage-ips.log`)
  - Real `claude.ai` DNS resolution & Fake-IP tunnel verification
  - In independent gateway mode, listens to Windows DNS events and lists the names Claude looked up outside the gateway, with the DNS servers used (`dns-leak`)
  - Dual-layer WebRTC leak detection: native UDP STUN (`stun.cloudflare.com`, `stun.l.google.com`, `stun.miwifi.com`, `stun.chat.bilibili.com`) + embedded WebView2 browser ICE (`proxy` / `reject` policies; confirmed non-VPN public IP leaks are **never** downgraded)
  - Automatic exit timezone sync & restore on exit + system locale + Claude `config.json` language audit
  - **One-Click Region Re-Adaptation (`set-region`)**: Re-detects egress country, timezone, and expected locale after switching proxy nodes (rejects `CN` exits) and syncs the Windows timezone
  - Clash Verge / FlClash runtime mode & pinned kernel rules audit. Standard mode uses 16 rules (13 domain suffixes + 3 UDP-only STUN ports). Strict exit mode uses 27 (16 suffixes + 8 hosts + 3 STUN ports). Custom domains add to the count. FlClash controller ports are discovered automatically
  - Egress ASN network classification (`ipinfo.io` + `PeeringDB`) & Claude HTTPS ecosystem reachability
  - Manual IP quality lookup. Click “Check IP quality” on the home page to see the risk score, proxy flags, hosting, blacklist, and per-source readings on the Checks page. The result is advisory and does not affect protection or launch
  - By default, the lookup sends the exit IP to IPQuery, ProxyCheck, and IPLocate, then downloads the Spamhaus DROP list and matches it locally. You can use a custom HTTPS endpoint or turn the lookup off.

</details>

## CLI Reference

`claude-damn.Cli.exe` is in the installation folder. It shares its core with the app and suits scripts and headless checks.

**Checks**

| Command | Description |
| :--- | :--- |
| `check` / `checkdetail` | Run the full 24-point check (`OK`/`FAIL` summary or line-by-line detail). Strict exit mode adds `claude-routing` |
| `check-item <check-id>` | True single-item recheck with minimal dependency refresh |
| `set-region` | Re-detect exit country/timezone/locale after switching proxy nodes |
| `live-audit [--t3]` | Audit live routes and telemetry. `--t3` checks only the TCP connections of the T3 Code copy |
| `privacy-audit` / `domain-audit` | Check local telemetry and privacy settings, or test each Claude domain for reachability and exit |
| `desktop-privacy [--save-baseline]` | Check Desktop metadata, local markers, usage events, Claude Code privacy settings and possible proxy conflicts with LiteLoaderCC or Claude Code. Only the optional flag replaces the baseline. No proxy addresses are saved. |
| `disconnect-test` / `wfp-loopback-test` | Simulate disconnect decisions offline, or self-test WFP blocking with temporary rules |

**Independent gateway and browser**

| Command | Description |
| :--- | :--- |
| `gateway-start --claude-only` / `gateway-start --system-tun` | Start the independent gateway, or the managed gateway (changes system routes and DNS) |
| `gateway-status` / `gateway-flow` | Show gateway status or traffic data |
| `gateway-stop` / `gateway-disable` | Stop forwarding but keep blocking, or turn the gateway off and return to normal mode |
| `gateway-browser [on\|off\|status]` | Send browser visits to Claude sites through the independent gateway, turn it off, or show status |
| `browser [url]` | Open the dedicated Claude window, where every website goes through the independent gateway. Accepts `https://` links and pages on this PC such as `http://localhost` |
| `route <domain or URL>` | Show the Clash rule and node for a site, and whether the independent gateway accepts it. Exits with `1` when something is wrong with the route |
| `direct-attempts` | Show WFP denials and their stage. Established connections found during checks appear in block history. Shared tool denials may come from other sessions. |
| `gateway-tools status` / `set` / `off` | Optional strict tool protection. Preview with `set` and full paths to python.exe, python3.exe, pythonw.exe or ssh.exe. Append `--confirm-shared` to replace the list. WFP restricts all instances at those paths, including other users and terminals, while the independent gateway is enabled. Only tools running under Claude can use it. Other paths have no inherited protection. |
| `open-safe <http(s)://url>` | Open a URL in an ephemeral WebRTC-hardened browser profile, through the gateway in independent gateway mode |

**Claude CLI and T3 Code**

| Command | Description |
| :--- | :--- |
| `claude [args...]` | Start the standalone Claude CLI once the independent gateway is ready, and return its exit code |
| `gateway-cli [on\|t3\|off\|status]` | Protect every standalone Claude CLI, protect only the T3 Code copy, turn protection off, or show status |
| `gateway-ssh [on\|off\|status]` | Send ssh started by Claude through the independent gateway, turn it off, or show status. Maintains the lines at the end of `~/.ssh/config` |
| `ssh-config` | Only print these lines, to add them by hand |
| `t3-check` | Check the dedicated program, Claude provider settings, and sign-in of T3 Code item by item. Exits with `1` when something needs attention |

**Diagnostics and history**

| Command | Description |
| :--- | :--- |
| `rules-status` / `cli-info` | Inspect Clash pinned rules, or list every local Claude Code with its version and the protected processes |
| `diagnose-proxy [--proxy <url> \| --config <file.json>]` | Zero-side-effect standalone proxy transport test (exit codes `0`/`1`/`2`) |
| `block-history [1\|7\|30]` | List when and why Claude was blocked, by which program, and when the block was lifted. Defaults to 7 days |
| `session-audit [1\|7\|30]` | Check local tool records for the last 1, 7 or 30 days. Defaults to 24 hours. Returns 2 for incomplete scans or invalid arguments |
| `privacy-guard status\|monitor\|ask\|block\|off` | Check or directly change live privacy hook settings |
| `network-history [1\|7\|30]` | Read structured network event history |
| `export-diagnostics <file.zip>` | Export redacted diagnostic archive stripped of IPs and secrets |

**Accounts**

| Command | Description |
| :--- | :--- |
| `status` / `switch <A\|B\|C\|D> [--no-launch]` | Show active slot or perform Fail-Closed atomic account switch |
| `snapshot-export <A\|B\|C\|D> <file.csnap>` | Export encrypted `CSNAP001` snapshot *(password via stdin)* |
| `snapshot-import <file.csnap> <A\|B\|C\|D>` | Import encrypted `CSNAP001` snapshot *(password via stdin)* |

**Settings**

| Command | Description |
| :--- | :--- |
| `get-client` / `set-client <mode>` | View or set proxy client mode (`auto`, `clash-verge`, `flclash`, `clash-nyanpasu`, `mihomo-party`, `v2rayn`, `sing-box`, `wireguard`, `other`) |
| `get-flclash-controller` / `set-flclash-controller <port\|127.0.0.1:port\|auto>` | Configure FlClash local controller discovery |
| `get-clash-folder` / `set-clash-folder <folder\|auto>` | View or set the Clash config folder. Needed for portable versions |
| `tcp-only-enable` / `tcp-only-status` / `tcp-only-disable` | Manage and inspect dedicated Claude outbound UDP block rules |
| `get-check-config` / `set-check-config '<json>'` | Read or patch check configuration (`tcpOnlyEnabled`, `disabled`, `webrtcPolicy`, `ipReputation`, etc.) |

**Verified exit**

| Command | Description |
| :--- | :--- |
| `routing-preview [json]` / `routing-scope` | Preview strict exit settings, or show the protected scope and exit proof status |
| `routing-simulate <current.json> [proposed.json]` / `routing-acceptance <records.json>` | Compare routing rules offline, or check redacted acceptance records |

## How It Works

The app and the command line run with standard privileges. Anything that needs administrator rights is done by the elevated Helper, which they reach over an access-controlled named pipe.

```mermaid
flowchart TB
    subgraph UI["User Layer (Standard Privileges)"]
        App["claude-damn.App (WPF + Tray + WebView2 ICE)"]
        Cli["claude-damn.Cli (Headless CLI)"]
    end

    subgraph Core["claude-damn.Core"]
        Engine["24-Point Check Engine & Fail-Closed Evaluator"]
        Accounts["A–D Atomic Account Manager & CSNAP001 Crypto"]
        Updater["GitHub Release OTA Verifier (SHA-256)"]
    end

    subgraph Helper["claude-damn.Helper (Elevated Service)"]
        Pipe["ACL-Protected Named Pipe (pipe.token)"]
        WFP["WFP Outbound Lock (fwpuclnt.dll / ALE_AUTH_CONNECT)"]
        FW["Windows Firewall COM (Emergency Block & TCP-Only)"]
        Repair["Process Tree Kill / Timezone / IPv6 / Clash Repair"]
        Gateway["Independent Gateway (127.0.0.1:37429)"]
    end

    subgraph Target["Protected Targets"]
        Claude["Claude Desktop (EXE / MSIX)"]
        ClaudeCli["Claude CLI / T3 Code (Optional)"]
    end

    subgraph Exit["Egress (Depends on Mode)"]
        TUN["VPN / TUN Interface (Fake-IP / Split Route)"]
        Upstream["SOCKS5 Upstream (e.g. Local Clash)"]
    end

    App --> Engine
    App --> Accounts
    App --> Updater
    Cli --> Engine
    Cli --> Accounts

    Engine -->|"Authenticated IPC"| Pipe
    App -->|"Authenticated IPC"| Pipe
    Pipe --> WFP
    Pipe --> FW
    Pipe --> Repair
    Pipe --> Gateway

    WFP -.->|"Allow TUN or gateway port only"| Claude
    WFP -.-> ClaudeCli
    FW -.->|"Emergency / UDP Block"| Claude
    Claude -->|"Normal mode"| TUN
    Claude -->|"Independent gateway mode"| Gateway
    ClaudeCli -->|"Independent gateway mode"| Gateway
    Gateway --> Upstream
```

The optional managed gateway is not shown.

<details>
<summary><strong>Implementation details: protection, accounts, and data</strong></summary>

| Mechanism | Description |
| :--- | :--- |
| **WFP Kernel Outbound Lock + Firewall Kill-Switch** | Optionally enables native WFP (`fwpuclnt.dll`) `ALE_AUTH_CONNECT` TUN-only outbound whitelisting (with optional loopback passthrough for local MCP/proxies). Enabling terminates existing current-user Claude Desktop processes and verifies exit so stale sockets cannot bypass `ALE_AUTH_CONNECT`, **automatically rebinds WFP when the TUN adapter reconnects**, and avoids junction-duplicate `stale` false positives. Paired with idempotent `HNetCfg.FwPolicy2` firewall blocking, ownership-verified process-tree termination on trip, and concurrent Helper named-pipe status queries. |
| **Claude TCP-Only Mode *(Off by Default)*** | Blocks all outbound UDP across all ports, interfaces, and profiles for identified Claude EXE/MSIX binaries under the dedicated `claude-damn.<SID>.TcpOnly` group without touching proxy cores. Activation, startup recovery, and explicit repair verify old-session exit and read back rules. Once enabled, missing/stale rules or insufficient evidence block launch and cannot be downgraded by optional settings. Clean exit and uninstall remove only managed rules while preserving the toggle for next launch. *(May impact voice, video, or real-time features.)* |
| **Fail-Closed Lock & Safe Launch Gate** | Tripping a blocking fault enters a persistent locked state—it is not lifted by Claude exiting, by claude-damn exiting or updating, by a restart of the admin helper, or by the 5-second light checks, and any relaunched Claude process is forcibly terminated again. **Safe Launch Claude** (window & tray) launches EXE or MSIX only when unlocked and all hard checks pass. |
| **Dual-Path Consistency & Strict Path Gate** | When a Windows HTTP system proxy is active, probes both the proxy path and a proxy-bypassing TUN path in parallel, keeping dual evidence and blocking on country or egress mismatch. Immediately skips all external probes whenever the proxy client or VPN/TUN adapter goes offline so the real IP is never exposed directly. |
| **Multi-Client & Multi-Source Fallbacks** | Supports `auto`, `Clash Verge`, `FlClash`, `Clash Nyanpasu`, `Mihomo Party`, `v2rayN`, `sing-box`, `WireGuard`, and `other`, prioritizing `198.18.*` Fake-IP TUN adapters and `0.0.0.0/0` routes. IPv4 egress falls back through Cloudflare trace → `ipinfo.io` → `ipwho.is` → `api.ip.sb`. Normal mode, independent gateway mode and manual region adaptation use `ipinfo.io` or `ipwho.is` for the exit's IANA time zone. Sync requires a matching public IPv4 address and country code, plus a supported Windows time zone. An unverified result leaves the current time zone unchanged. |
| **Dual Install Discovery & Single-Instance Protection** | Auto-discovers `%LOCALAPPDATA%\AnthropicClaude`, `%LOCALAPPDATA%\Programs\Claude`, and MSIX `WindowsApps\Claude_` + `Claude-Data\<PFN>`. Mutex (`Local\claude-damn.SingleInstance`) prevents duplicate instances; background async enumeration/probes keep WPF responsive with per-check timeouts and orderly tray-exit teardown. |
| **Account Switching** | Gated by the environment check: refused while locked or unhealthy. Uses a process mutex (`Local\claude-damn.AccountOp`), `.new`/`.previous` staging swaps, residual recovery, and atomic pointer commits with automatic rollback. Data lives independently under `%LOCALAPPDATA%\claude-damn\accounts`. |
| **`.csnap` Encrypted Snapshots** | Fully compatible with the `CSNAP001` format of `claude-switcher`: **PBKDF2-HMAC-SHA256** with 200,000 iterations + **AES-256-CBC** + Encrypt-then-MAC **HMAC-SHA256**, with every entry checked against Zip-Slip on extraction. |
| **Environment Repair** | Executed by the elevated Helper. Disables IPv6 bindings only on leaking non-VPN NICs. Repairs Clash Verge `Script.js` by mode: detects proxy groups, preserves a custom `main`, restarts and verifies `/rules`, and rolls back on failure. Also cleans the legacy `Merge.yaml`. |
| **Logs and Diagnostics** | Configuration is stored in `%LOCALAPPDATA%\claude-damn\config.json`. Redacted logs (`logs\claude-damn.log`) rotate at 512 KiB. The structured network history holds times and event types, plus the reason for each block, without addresses, PIDs, or paths. The local fallback copy `config.json.previous` leaves out the IP reputation API key but still holds target IPs and domains. It is not exported with the diagnostics. |

</details>

## Development

### Build from Source

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0). Node.js is optional and checks the syntax of `leak-check.js`.

```powershell
# Full build: checks the scripts and publishes the app with its runtime to publish\win-x64 (about 180 MB)
.\build.ps1

# Build and install (administrator PowerShell)
.\install.ps1
```

For local development, start the elevated Helper before the app:

```powershell
dotnet run --project src\claude-damn.Helper\claude-damn.Helper.csproj
dotnet run --project src\claude-damn.App\claude-damn.App.csproj
```

### Publish a Release

Pushing a `claude-damn-vMAJOR.MINOR.PATCH` tag runs the [release workflow](./.github/workflows/claude-damn-release.yml), which builds the Windows x64 archive and the SHA-256 manifest. The tag needs a message. It becomes the release notes and is shown in the app when it offers the update. The first `## ` heading is used as the summary, and the `## 更新方式` section stays on the release page only:

```powershell
git tag -a claude-damn-v1.2.3 --cleanup=verbatim -F notes.md
git push origin claude-damn-v1.2.3
```

To change the notes of a published version, push a `release-notes-v1.2.3` tag in the same way. The packages stay as they are.

### Project Structure

```text
claude-damn/
├── src/
│   ├── claude-damn.App/     # WPF UI, tray integration, WebView2 ICE probe & app icon
│   ├── claude-damn.Core/    # 24-point check engine, WFP/route/probe logic, A–D slots, CSNAP001, OTA
│   ├── claude-damn.Helper/  # Elevated named-pipe service (WFP, Firewall COM, TCP-only, repairs)
│   └── claude-damn.Cli/     # Headless CLI reusing Core
├── assets/                  # Promo video, preview & group QR code used by the README
├── .github/workflows/       # Build checks, tag-driven releases & release notes updates
├── build.ps1                # Full validation & shared-runtime publish script
├── build-ota.ps1            # Release packaging script
├── install.ps1              # Elevated installer / clean uninstaller
├── install.cmd              # Double-click installer, takes the same options as install.ps1
├── install-gateway.ps1      # Gateway upstream setup & managed gateway installer
├── prepare-t3-code.ps1      # Prepares the dedicated Claude copy for T3 Code
├── apply-update.ps1         # Verified OTA swap & rollback script (UTF-8 BOM)
├── LICENSE                  # Full AGPL-3.0 license text
└── THIRD_PARTY_NOTICES.md   # Third-party component attributions
```

## References and Acknowledgments

- [**YOURSJEYO/claude-switcher**](https://github.com/YOURSJEYO/claude-switcher) — Primary upstream reference and design inspiration for `claude-damn`'s Windows CLI command surface, `A–D` multi-account isolation slots, `keep-in-workspace.txt` shared-path whitelist, Clash pinned-rule conventions, and binary-compatible `.csnap` (`CSNAP001`) encrypted snapshots.
- [**MyIPScan/leak-check**](https://github.com/MyIPScan/leak-check) (`@myipscan/leak-check` `1.0.4`, MIT) — Browser-side WebRTC ICE candidate collection logic adapted for the embedded WebView2 probe; see [`THIRD_PARTY_NOTICES.md`](./THIRD_PARTY_NOTICES.md) for details.

## License

© 2026 claude-damn contributors. Licensed under the [GNU Affero General Public License v3.0 only (AGPL-3.0-only)](./LICENSE). You may use, modify, and distribute this project. If you distribute it or a modified version, or let others use a modified version over a network, you must provide the corresponding source code under the same license. Third-party components keep their own licenses; see [`THIRD_PARTY_NOTICES.md`](./THIRD_PARTY_NOTICES.md).
