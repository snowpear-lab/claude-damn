<div align="center">

<img src="./src/claude-damn.App/Assets/claude-damn-icon.png" alt="claude-damn logo" width="168" />

<h1>claude-damn</h1>

<p><strong>Network Protection &amp; Multi-Account Isolation for Claude on Windows</strong></p>

<p>Protects Claude Desktop, Claude CLI, and Claude in T3 Code</p>

<p>
  Native <code>.NET 8 / WPF</code> &middot; WFP <code>ALE_AUTH_CONNECT</code> Lock &middot; 24-Point Verification Matrix &middot; Atomic <code>A–D</code> Account Slots &middot; GitHub Release OTA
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
  <a href="./README.md">简体中文</a> &middot;
  <strong>English</strong> &middot;
  <a href="./README.ja.md">日本語</a>
</p>

<p>
  <a href="#operating-modes">Modes</a> &middot;
  <a href="#key-capabilities">Capabilities</a> &middot;
  <a href="#architecture">Architecture</a> &middot;
  <a href="#24-point-check-matrix">24-Point Matrix</a> &middot;
  <a href="#quick-start">Quick Start</a> &middot;
  <a href="#tun-only-mode-alongside-system-proxy">TUN-Only Mode</a> &middot;
  <a href="#cli-reference">CLI</a> &middot;
  <a href="#build--ota-updates">Build &amp; OTA</a>
</p>

<a href="./assets/claude-damn-promo-web.mp4?raw=true"><img src="./assets/claude-damn-promo.webp" alt="claude-damn promo clip: independent gateway, blocking on faults, telemetry blocking, IP scoring, and T3 Code setup" width="100%" /></a>

<p><sub>Silent preview. <a href="./assets/claude-damn-promo-web.mp4?raw=true">Download the full 70-second video</a> (Chinese captions, music, 1080p, 9.9 MB). The interface shows simulated data.</sub></p>

</div>

---

> [!NOTE]
> **claude-damn** is a Windows tool built with `.NET 8` and `WPF` that keeps Claude from bypassing your proxy and exposing your real IP. It restricts Claude's connections with native **Windows Filtering Platform (WFP)** outbound rules, blocks Claude as soon as it detects a fault, and checks for IPv6, DNS, route, and WebRTC leaks. It supports Claude Desktop (classic EXE and MSIX). With the independent gateway on, it can also protect a standalone Claude CLI and T3 Code. This is not an official Anthropic product.

## Operating Modes

Only one mode runs at a time. Normal mode is the default.

| Mode | Best for | Effect on other apps | How to turn it on |
| :--- | :--- | :--- | :--- |
| [**Independent gateway**](#first-use) | Sending only Claude through a chosen proxy, or protecting Claude CLI and T3 Code | No TUN. System routes, proxy, and DNS stay unchanged | **Overview** → **Traffic path** → **Turn on gateway** |
| [**Normal mode**](#tun-only-mode-alongside-system-proxy) | Setups that already use a TUN from Clash or a similar client | System proxy stays unchanged. Timezone sync and Clash rule repair affect other apps | On by default. Turn on WFP strict mode in Settings |
| **Managed gateway** | Sending Claude's TCP, UDP, and DNS to one SOCKS5 upstream | **Changes the system default route and DNS** | Set the upstream with `install-gateway.ps1`, then run `gateway-start --system-tun` |

The app is available in English and Chinese. It follows the Windows display language, and you can change it at the top of **Settings**. Tool names and messages below use the English interface. Log files, `claude-damn.Cli.exe` output, and the linked guides are in Chinese.

## Key Capabilities

**Independent gateway** — WFP allows Claude to reach only the gateway port over TCP. UDP, QUIC, and connections that skip the proxy are blocked. The traffic card shows live upload and download rates, connections, latency, and failures.

**Direct-connection guard** — For a local upstream, the gateway needs a working Clash controller. It pauses forwarding and closes existing connections if Clash switches to direct mode, a proxy group points to DIRECT, or the state cannot be verified. In rule mode, it also pauses at any rule it cannot evaluate. For v2rayN, sing-box, and other local proxies without such a controller, tick **This is v2rayN, sing-box or another proxy. Check the exit only** under **Set upstream**. You must set an expected exit IP or country first. The gateway then keeps checking the actual exit and pauses if it does not match. If the proxy switches exits on its own, it can take about 15 seconds to notice, so this protects less than Clash mode.

**Claude CLI and T3 Code** — A standalone Claude CLI is not protected by default. To add it, click the gear on the T3 Code card on the **Overview** page and turn on **Claude CLI protection**. After that, start the CLI in a terminal with `claude-damn.Cli.exe claude`, because plain `claude` loses its connection. If your terminal `claude` must keep using a local API relay, tick **Protect only the T3 Code program** before you turn protection on. Desktop and the CLI are checked, blocked, and recovered separately. A shared exit fault can affect both. Update and restart the Helper when you upgrade.

**T3 Code setup** — When you first start T3 Code from the home page, claude-damn asks for confirmation, backs up the settings, and configures the Claude providers. If the dedicated Claude program is not signed in, it opens the official Claude sign-in. T3 Code opens after you authorize in the browser. The dedicated program does not update along with your local Claude Code. When you need a newer version, click **Update** next to **Update Claude for T3 Code** on the **Tools** page.

**Claude in your browser** — Turn on **Claude in the browser** under **Traffic path** → **Set upstream**, and browsers also reach Claude pages, sign-in, and checkout through the independent gateway. Other websites are unaffected, and neither TUN nor the system proxy is needed. It writes a Windows proxy script and is off by default. When the gateway is not running, Claude pages fail to open instead of connecting directly. The system proxy takes priority while Clash has it on.

**Dedicated Claude window** — Click **Open window** under **Traffic path**, or right-click the tray icon and choose **Open Claude window**, to open a separate window of your installed Chrome or Edge for signing in to and using Claude. Every website in it goes through the independent gateway, so a new Claude domain cannot connect directly. Its sign-ins are kept apart from your everyday browser. The window has no network access while the gateway is not running. Global mode in Clash is recommended, because some sign-in pages can be refused in rule mode.

**Telemetry blocking** — One switch in Settings covers Desktop crash reports, analytics services, and Claude CLI usage and error reporting. It is off by default and can affect Remote Control, feature flags, and diagnostics. Analytics services are blocked only in independent gateway mode, where the home page also lists each blocked service, domain, time, and count.

**Verified exit** — Optional strict exit verification adds a 25th hard check, `claude-routing`. It needs a controlled gateway attestation service that you deploy yourself. Ordinary proxy rules and IP probes cannot prove the actual public exit on their own.

### 1. Kernel-Level Dual-Layer Defense & Fail-Closed Gate

| Mechanism | Description |
| :--- | :--- |
| **WFP Kernel Outbound Lock + Firewall Kill-Switch** | Optionally enables native WFP (`fwpuclnt.dll`) `ALE_AUTH_CONNECT` TUN-only outbound whitelisting (with optional loopback passthrough for local MCP/proxies). Enabling terminates existing current-user Claude Desktop processes and verifies exit so stale sockets cannot bypass `ALE_AUTH_CONNECT`, **automatically rebinds WFP when the TUN adapter reconnects**, and avoids junction-duplicate `stale` false positives. Paired with idempotent `HNetCfg.FwPolicy2` firewall blocking, ownership-verified process-tree termination on trip, and concurrent Helper named-pipe status queries. |
| **Claude TCP-Only Mode *(Off by Default)*** | Blocks all outbound UDP across all ports, interfaces, and profiles for identified Claude EXE/MSIX binaries under the dedicated `claude-damn.<SID>.TcpOnly` group without touching proxy cores. Activation, startup recovery, and explicit repair verify old-session exit and read back rules. Once enabled, missing/stale rules or insufficient evidence block launch and cannot be downgraded by optional settings. Clean exit and uninstall remove only managed rules while preserving the toggle for next launch. *(May impact voice, video, or real-time features.)* |
| **Fail-Closed Lock & Safe Launch Gate** | Tripping a blocking fault enters a persistent locked state—neither Claude exiting nor 5-second light checks auto-unlock it, and any relaunched Claude process is forcibly terminated again. **Safe Launch Claude** (window & tray) launches EXE or MSIX only when unlocked and all hard checks pass. |
| **Dual-Path Consistency & Strict Path Gate** | When a Windows HTTP system proxy is active, probes both the proxy path and a proxy-bypassing TUN path in parallel, keeping dual evidence and blocking on country or egress mismatch. Immediately skips all external probes whenever the proxy client or VPN/TUN adapter goes offline so the real IP is never exposed directly. |
| **Multi-Client & Multi-Source Fallbacks** | Supports `auto`, `Clash Verge`, `FlClash`, `Clash Nyanpasu`, `Mihomo Party`, `v2rayN`, `sing-box`, `WireGuard`, and `other`, prioritizing `198.18.*` Fake-IP TUN adapters and `0.0.0.0/0` routes. IPv4 egress falls back through Cloudflare trace → `ipinfo.io` → `ipwho.is` → `api.ip.sb`; timezone resolves through `ipapi.co` → `ipinfo.io` → `ifconfig.co` → `ipwho.is` → ICU/country mapping. |
| **Dual Install Discovery & Single-Instance Protection** | Auto-discovers `%LOCALAPPDATA%\AnthropicClaude`, `%LOCALAPPDATA%\Programs\Claude`, and MSIX `WindowsApps\Claude_` + `Claude-Data\<PFN>`. Mutex (`Local\claude-damn.SingleInstance`) prevents duplicate instances; background async enumeration/probes keep WPF responsive with per-check timeouts and orderly tray-exit teardown. |

### 2. 24-Point Inspection Matrix & Region Auto-Adaptation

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
  - IP quality score from six items: risk score, proxy flags, hosting, blacklist, abuse or compromise, and exit stability. The worst finding caps the total: 20 for a proxy, VPN, Tor, abuse, or blacklist hit, 50 for a hosting address, and 80 when residential status is unconfirmed. The score is only a reference
  - By default, the exit IP is sent to IPQuery, ProxyCheck, and IPLocate, and the Spamhaus DROP list is downloaded and matched locally. You can use a custom HTTPS endpoint or turn the lookup off.

### 3. Multi-Account Atomic Isolation & Encrypted Snapshots

- **Isolated `A–D` Account Slots**: Gated by Fail-Closed environment checks (refuses switching while locked or unhealthy). Uses process mutex (`Local\claude-damn.AccountOp`), `.new`/`.previous` staging swaps, residual recovery, and atomic pointer commits with automatic rollback. Account data lives independently under `%LOCALAPPDATA%\claude-damn\accounts`.
- **Slot Names and Clearing**: Give each slot a name, which stays on this PC. Archives you no longer need can be cleared after a confirmation.
- **Cross-Account Shared Paths**: Supports a `keep-in-workspace.txt` whitelist that automatically rejects absolute paths, `..` traversal, and symlinks.
- **`.csnap` Encrypted Snapshot Portability**: Fully compatible with `claude-switcher`'s `CSNAP001` archive format (**PBKDF2-HMAC-SHA256** 200,000 iterations + **AES-256-CBC** + Encrypt-then-MAC **HMAC-SHA256** + per-entry Zip-Slip validation).

### 4. Maintenance Toolbox, CLI & Redacted Diagnostics

- **One-Click Environment Repair**: Executed via the elevated Helper—flushes DNS cache, syncs timezone, disables IPv6 bindings strictly on leaking non-VPN NICs, repairs Clash Verge `Script.js` by mode (auto-detects proxy groups, preserves custom `main`, restarts & verifies `/rules`, rolls back on failure), cleans legacy `Merge.yaml`, and refreshes WFP policy.
- **Read-Only Audits**: Block history (when, why, and which program), refused direct connections (what Claude tried without the independent gateway), route lookup (the Clash rule and node for a site, and whether the gateway accepts it), T3 Code check (each Claude provider item by item), Claude Code CLI audit, and standalone proxy transport diagnostics (`diagnose-proxy`, zero client logs or state mutations, exit codes `0` / `1` / `2`).
- **Ephemeral Isolated Browser**: Launches with extensions and non-proxied UDP disabled, opens the URL only after confirming that WebRTC exposes no local address, and wipes its temporary profile directory immediately upon window close. In independent gateway mode every site goes through the gateway. Normal mode first confirms that the route to the internet uses the TUN.
- **Redacted Logging & Diagnostic Bundle**: Persistent configuration in `%LOCALAPPDATA%\claude-damn\config.json`, 512 KiB rotating redacted logs (`logs\claude-damn.log`), and one-click `.zip` export stripped of IPs, API keys, and account secrets.

---

## Architecture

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

---

## 24-Point Check Matrix

The table describes normal mode. Independent gateway mode skips check 3 and uses check 4 to verify the gateway and its exit. Timezone, IPv6, exit stability, and IP reputation become advisory and do not affect launch. This mode adds `dns-leak`, which records `Warn` when Claude's own domains are looked up through Windows. Other websites opened in Claude Desktop's built-in browser are only listed. It does not affect launch either.

<details>
<summary><strong>Click to expand the complete 24-point check matrix</strong></summary>

| # | Check ID | Check | Cadence | Enforcement | Pass Condition & Failure Behavior |
| :---: | :--- | :--- | :--- | :--- | :--- |
| 1 | `claude-process` | Claude Process Tree | 5 s | Info | Current-user Claude process detected (`Warn` if stopped; non-blocking) |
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
| 20 | `ip-rep-score` | IP Risk Score | 30 min / Manual | Optional *(Pluggable)* | Risk score below the threshold (25 by default). Uses IPQuery, cross-checked with ProxyCheck and IPLocate, or a custom HTTPS endpoint |
| 21 | `ip-rep-proxy` | IP Proxy Flags | 30 min / Manual | Optional *(Pluggable)* | Public proxy, VPN, and Tor flags all false |
| 22 | `ip-rep-hosting` | IP Hosting Flag | 30 min / Manual | Optional *(Pluggable)* | Non-datacenter/hosting IP (a hit is `Warn`, non-blocking) |
| 23 | `ip-rep-blacklist` | IP Blacklist | 30 min / Manual | Optional *(Pluggable)* | No match in the Spamhaus DROP IPv4 list, checked locally (a hit is `Warn`, non-blocking). Custom endpoints must report `0` hits |
| 24 | `tcp-only-policy` | Claude TCP-Only | 5 s | **Hard** *(When On)* | Dedicated UDP-block rule group verified for current-user Claude EXE/MSIX (`Skip` when off) |

</details>

<details>
<summary><strong>Evidence Semantics, WebRTC DNS Pre-Resolution &amp; Verification Boundaries</strong></summary>

- **HTTP & Evidence Boundaries**: HTTP `2xx`/`3xx` indicates normal reachability; expected API `401` indicates transport reached the server and requires auth; `403`/`429`/other server errors show `Warn`; exceptions or missing responses show `Unknown`. None of these prove account standing or messaging availability. DNS verifies resolution/Fake-IP traits only; bound UDP endpoints do not prove transmitted traffic; claude-damn's WebRTC probe is independent of Claude's internal stack; firewall rule read-back does not substitute for packet capture; unconfigured, incomplete, or stale IP reputation sources never imply a clean IP.
- **TCP-Only Controls**: Enable via Settings (**Claude TCP-only**) or CLI (`set-check-config '{"tcpOnlyEnabled":true}'` / `tcp-only-enable`), query via `tcp-only-status`, or disable and clean up managed rules via `tcp-only-disable` (requires an online up-to-date Helper). TCP-only constrains UDP only—keep **WFP Strict Mode** enabled to restrict TCP exclusively to the TUN interface.
- **WebRTC `701` Handling & Pre-Resolution**: Prior to browser ICE probing, plain `stun:` hostnames are pre-resolved via system DNS into their IPv4/IPv6 addresses (preserving ports and transport parameters) to avoid spurious missing-family lookup errors; `stuns:` and TURN URLs remain untouched, and DNS failures preserve the original URL so real errors are still reported. If ICE gathering completes with public candidates matching the HTTP egress baseline, every native STUN probe succeeds matching the egress IP, and only `701 / STUN host lookup received error` remains for STUN hosts already verified by the native probe, WebRTC reports a non-blocking warning while preserving raw error and candidate evidence. Any unexpected public IP always fails and cannot be ignored or downgraded.

</details>

---

## Quick Start

### Prerequisites

- **OS**: Windows 10 / 11 (x64)
- **Runtime**: [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/) (for embedded WebRTC ICE probing)
- **Permissions**: Administrator PowerShell for installation, uninstallation, and the elevated Helper service
- **From Source**: [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (optional: Node.js for `leak-check.js` syntax check)

### Option 1: Prebuilt Release *(Recommended)*

1. Download `claude-damn-<version>-windows-x64.zip` and `SHA256SUMS-release.txt` from [GitHub Releases](https://github.com/snowpear-lab/claude-damn/releases).
2. Verify the archive checksum in PowerShell:
   ```powershell
   Get-FileHash .\claude-damn-*-windows-x64.zip -Algorithm SHA256
   ```
3. Extract to a folder of its own, double-click `install.cmd`, and approve the administrator prompt. It installs to `%ProgramFiles%\claude-damn\App`, registers the logon tasks, and adds a desktop shortcut. The .NET SDK is not needed. To just try it, run `claude-damn.App.exe` directly.
4. Pick a mode and finish the checks as described in [First Use](#first-use).

### Option 2: Build & Install from Source

> **Upgrading from 1.0.6–1.0.9** — **Update check** selects the compatibility package and keeps the existing executable names, tasks and user data directory. To switch to the standard package, close Claude, exit the old app from the tray and back up the installation and user data. Before starting the new app, run `install.ps1` with `-InstallDir` set to the original dedicated installation directory. The installer mirrors that directory and moves the old data to `%LOCALAPPDATA%\claude-damn`. It stops if both data directories exist. Extracting a ZIP alone does not migrate data.

Run in an **Administrator PowerShell**:

```powershell
# Build & install to the default directory (%ProgramFiles%\claude-damn\App)
.\install.ps1

# Or specify a dedicated folder (installation stops if it holds other files)
.\install.ps1 -InstallDir D:\Apps\claude-damn

# Clean uninstall (invokes Helper --cleanup-all to remove WFP/firewall rules & restore timezone; preserves user accounts)
.\install.ps1 -Uninstall
```

> [!IMPORTANT]
> The Helper starts at logon with the highest privileges. Only administrators should be able to write to a custom installation folder; otherwise another program could replace the Helper and gain administrator rights. If you installed to `D:\Apps\claude-damn` before, run `.\install.ps1` again to move to the new location, then delete the old folder once everything works.

> [!TIP]
> Clicking the window close button (`×`) minimizes **claude-damn** to the system tray. To exit, select **Exit and close all Claude** from the tray menu. This first ends Claude Desktop and every Claude Code session, so save your work. It then restores your original Windows timezone, removes managed firewall rules, and tears down the WFP outbound lock.

### First Use

To protect only Claude, use the independent gateway:

1. Quit Claude completely and keep Clash Verge or FlClash running.
2. On the **Overview** page, find **Traffic path** and click **Turn on gateway**. Confirm the upstream address and approve the administrator prompt. If detection fails, click **Set upstream** and enter your local SOCKS5 port.
3. Wait for the full check to pass, then click **Safe start** to open Claude Desktop.
4. To protect T3 Code, click **Connect T3 Code** or **Start T3 Code** on the home page and confirm.

To stay on TUN, see [TUN-Only Mode](#tun-only-mode-alongside-system-proxy).

---

## TUN-Only Mode Alongside System Proxy

This section applies to normal mode. Independent gateway mode passes `--proxy-server=http://127.0.0.1:37429` instead.

**claude-damn** lets Claude Desktop route exclusively through your VPN/TUN interface while other tools (such as Codex or browsers) continue using the Windows system proxy untouched:

- **Safe Launch & Post-Switch Auto-Launch** pass Electron's `--no-proxy-server` flag (via CLI arguments for classic EXE, and Windows app activation parameters for MSIX). Classic EXE child processes also strip inherited `HTTP_PROXY` / `HTTPS_PROXY` / `ALL_PROXY` environment variables without altering system proxy settings.
- **Strict Kernel Enforcement**: Enable **WFP Strict Mode** and keep **"Allow Local Loopback"** turned **OFF**. `--no-proxy-server` bypasses the system proxy while WFP blocks any non-TUN traffic—both layers complement each other and are not interchangeable.

> [!IMPORTANT]
> Fully close any running Claude Desktop instance before launching via claude-damn (existing instances are rejected so Electron single-instance forwarding cannot drop `--no-proxy-server`). Launching Claude directly from a desktop shortcut or Windows startup will not attach `--no-proxy-server`, and strict WFP will continue blocking loopback proxy connections. Downstream proxy node selection behind TUN remains governed by your Clash/TUN rules.

---

## CLI Reference

`claude-damn.Cli.exe` shares `claude-damn.Core` for scripting, automation, and headless verification:

| Command | Description |
| :--- | :--- |
| `check` / `checkdetail` | Run the full 24-point check (`OK`/`FAIL` summary or line-by-line detail). Strict exit mode adds `claude-routing` |
| `check-item <check-id>` | True single-item recheck with minimal dependency refresh |
| `status` / `switch <A\|B\|C\|D> [--no-launch]` | Show active slot or perform Fail-Closed atomic account switch |
| `set-region` | Re-detect exit country/timezone/locale after switching proxy nodes |
| `get-client` / `set-client <mode>` | View or set proxy client mode (`auto`, `clash-verge`, `flclash`, `clash-nyanpasu`, `mihomo-party`, `v2rayn`, `sing-box`, `wireguard`, `other`) |
| `get-flclash-controller` / `set-flclash-controller <port\|127.0.0.1:port\|auto>` | Configure FlClash local controller discovery |
| `get-clash-folder` / `set-clash-folder <folder\|auto>` | View or set the Clash config folder. Needed for portable versions |
| `tcp-only-enable` / `tcp-only-status` / `tcp-only-disable` | Manage and inspect dedicated Claude outbound UDP block rules |
| `rules-status` / `cli-info` | Inspect Clash pinned rules, or list every local Claude Code with its version and the protected processes |
| `route <domain or URL>` | Show the Clash rule and node for a site, and whether the independent gateway accepts it. Exits with `1` when something is wrong with the route |
| `open-safe <http(s)://url>` | Open a URL in an ephemeral WebRTC-hardened browser profile, through the gateway in independent gateway mode |
| `diagnose-proxy [--proxy <url> \| --config <file.json>]` | Zero-side-effect standalone proxy transport test (exit codes `0`/`1`/`2`) |
| `gateway-start --claude-only` / `gateway-start --system-tun` | Start the independent gateway, or the managed gateway (changes system routes and DNS) |
| `gateway-status` / `gateway-flow` | Show gateway status or traffic data |
| `gateway-stop` / `gateway-disable` | Stop forwarding but keep blocking, or turn the gateway off and return to normal mode |
| `gateway-cli [on\|t3\|off\|status]` | Protect every standalone Claude CLI, protect only the T3 Code copy, turn protection off, or show status |
| `t3-check` | Check the dedicated program, Claude provider settings, and sign-in of T3 Code item by item. Exits with `1` when something needs attention |
| `gateway-browser [on\|off\|status]` | Send browser visits to Claude sites through the independent gateway, turn it off, or show status |
| `browser [https://url]` | Open the dedicated Claude window, where every website goes through the independent gateway |
| `claude [args...]` | Start the standalone Claude CLI once the independent gateway is ready, and return its exit code |
| `live-audit [--t3]` | Audit live routes and telemetry. `--t3` checks only the TCP connections of the T3 Code copy |
| `privacy-audit` / `domain-audit` | Check local telemetry and privacy settings, or test each Claude domain for reachability and exit |
| `disconnect-test` / `wfp-loopback-test` | Simulate disconnect decisions offline, or self-test WFP blocking with temporary rules |
| `routing-preview [json]` / `routing-scope` | Preview strict exit settings, or show the protected scope and exit proof status |
| `routing-simulate <current.json> [proposed.json]` / `routing-acceptance <records.json>` | Compare routing rules offline, or check redacted acceptance records |
| `network-history [1\|7\|30]` | Read structured network event history |
| `block-history [1\|7\|30]` | List when and why Claude was blocked, by which program, and when the block was lifted. Defaults to 7 days |
| `direct-attempts` | List the connections Claude tried without the independent gateway in this gateway session. All of them were refused |
| `snapshot-export <A\|B\|C\|D> <file.csnap>` | Export encrypted `CSNAP001` snapshot *(password via stdin)* |
| `snapshot-import <file.csnap> <A\|B\|C\|D>` | Import encrypted `CSNAP001` snapshot *(password via stdin)* |
| `get-check-config` / `set-check-config '<json>'` | Read or patch check configuration (`tcpOnlyEnabled`, `disabled`, `webrtcPolicy`, `ipReputation`, etc.) |
| `export-diagnostics <file.zip>` | Export redacted diagnostic archive stripped of IPs and secrets |

---

## Build & OTA Updates

### Local Build

```powershell
# Build individual projects
dotnet build src\claude-damn.Core\claude-damn.Core.csproj -c Release
dotnet build src\claude-damn.Helper\claude-damn.Helper.csproj -c Release
dotnet build src\claude-damn.App\claude-damn.App.csproj -c Release
dotnet build src\claude-damn.Cli\claude-damn.Cli.csproj -c Release

# Verify embedded WebRTC script syntax
node --check src\claude-damn.App\web\webrtc\leak-check.js
```

Run the full release pipeline (builds, JS syntax check, PowerShell UTF-8 BOM/AST validation, and shared-runtime publish to `publish\win-x64` at ~180 MB):

```powershell
.\build.ps1
```

For local development, launch the elevated Helper before starting the WPF app:

```powershell
dotnet run --project src\claude-damn.Helper\claude-damn.Helper.csproj
dotnet run --project src\claude-damn.App\claude-damn.App.csproj
```

### GitHub Release OTA Updates

- claude-damn performs a read-only check against GitHub Releases on startup (or manually via **Update check**).
- Before installing, it downloads the shared-runtime package, verifies its **SHA-256** checksum against `SHA256SUMS-release.txt`, requests UAC elevation, restores timezone and network policies, and atomically swaps binaries.
- Failed updates roll back automatically; previous binaries are preserved under `.rollback.<tx>`, and a successful update keeps only the latest copy. User account slots, configuration, and runtime state in `%LOCALAPPDATA%\claude-damn` are untouched by OTA updates.
- Pushing a `claude-damn-vMAJOR.MINOR.PATCH` tag triggers [`.github/workflows/claude-damn-release.yml`](./.github/workflows/claude-damn-release.yml) to build and publish the Windows x64 zip and SHA-256 manifest.

> [!WARNING]
> If upgrading from an older version stuck during a check, the single-instance mutex will focus the hung process instead of launching the new binary. Terminate the old instance first before launching the updated build.

---

## Project Structure

```text
claude-damn/
├── src/
│   ├── claude-damn.App/      # WPF UI, tray integration, WebView2 ICE probe & app icon
│   ├── claude-damn.Core/     # 24-point check engine, WFP/route/probe logic, A–D slots, CSNAP001, OTA
│   ├── claude-damn.Helper/   # Elevated named-pipe service (WFP, Firewall COM, TCP-only, repairs)
│   └── claude-damn.Cli/      # Headless CLI reusing Core
├── assets/                             # Promo video & preview used by the README
├── .github/workflows/                  # CI (claude-damn-ci.yml) & tag-driven Release (claude-damn-release.yml)
├── build.ps1                           # Full validation & shared-runtime publish script
├── build-ota.ps1                       # Packages standard & legacy-compatible releases
├── install.ps1                         # Elevated installer / clean uninstaller
├── install-gateway.ps1                 # Gateway upstream setup & managed gateway installer
├── prepare-t3-code.ps1                 # Prepares the dedicated Claude copy for T3 Code
├── apply-update.ps1                    # Verified OTA swap & rollback script (UTF-8 BOM)
├── LICENSE                             # Full AGPL-3.0 license text
└── THIRD_PARTY_NOTICES.md              # Third-party component attributions
```

---

## Documentation, References & Acknowledgments

### Project Documentation
- **Release Notes (Chinese)**: [GitHub Releases](https://github.com/snowpear-lab/claude-damn/releases)
- **Third-Party Notices**: [`THIRD_PARTY_NOTICES.md`](./THIRD_PARTY_NOTICES.md)

### Reference Projects & Acknowledgments
- [**YOURSJEYO/claude-switcher**](https://github.com/YOURSJEYO/claude-switcher) — Primary upstream reference and design inspiration for `claude-damn`'s Windows CLI command surface, `A–D` multi-account isolation slots, `keep-in-workspace.txt` shared-path whitelist, Clash pinned-rule conventions, and binary-compatible `.csnap` (`CSNAP001`) encrypted snapshots.
- [**MyIPScan/leak-check**](https://github.com/MyIPScan/leak-check) (`@myipscan/leak-check` `1.0.4`, MIT) — Browser-side WebRTC ICE candidate collection logic adapted for the embedded WebView2 probe; see [`THIRD_PARTY_NOTICES.md`](./THIRD_PARTY_NOTICES.md) for details.

## License

© 2026 claude-damn contributors. Licensed under the [GNU Affero General Public License v3.0 only (AGPL-3.0-only)](./LICENSE). You may use, modify, and distribute this project. If you distribute it or a modified version, or let others use a modified version over a network, you must provide the corresponding source code under the same license. Third-party components keep their own licenses; see [`THIRD_PARTY_NOTICES.md`](./THIRD_PARTY_NOTICES.md).
