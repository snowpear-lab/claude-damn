<div align="center">

<img src="./src/claude-damn.App/Assets/claude-damn-icon.png" alt="claude-damn logo" width="168" />

<h1>claude-damn</h1>

<p><strong>Windows 向け Claude ネットワークガード &amp; マルチアカウント隔離ワークベンチ</strong></p>

<p>Claude Desktop、Claude CLI、T3 Code の Claude を保護</p>

<p>
  ネイティブ <code>.NET 8 / WPF</code> &middot; WFP <code>ALE_AUTH_CONNECT</code> ロック &middot; 24 項目リアルタイム診断 &middot; <code>A–D</code> アトミックアカウント隔離 &middot; GitHub Release OTA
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
  <a href="./README.en.md">English</a> &middot;
  <strong>日本語</strong>
</p>

<p>
  <a href="#動作モード">動作モード</a> &middot;
  <a href="#主な機能">主な機能</a> &middot;
  <a href="#アーキテクチャ">アーキテクチャ</a> &middot;
  <a href="#24-項目チェックマトリクス">24 項目マトリクス</a> &middot;
  <a href="#クイックスタート">クイックスタート</a> &middot;
  <a href="#システムプロキシ併用-tun-専用モード">TUN 専用モード</a> &middot;
  <a href="#cli-リファレンス">CLI</a> &middot;
  <a href="#ビルドと-ota-アップデート">ビルド・OTA</a>
</p>

<a href="./assets/claude-damn-promo-web.mp4?raw=true"><img src="./assets/claude-damn-promo.webp" alt="claude-damn 紹介動画の抜粋：独立ゲートウェイ、異常時の遮断、テレメトリ遮断、IP スコア、T3 Code の設定" width="100%" /></a>

<p><sub>音声なしの抜粋です。<a href="./assets/claude-damn-promo-web.mp4?raw=true">70 秒の完全版をダウンロード</a>（中国語字幕、音楽付き、1080p、9.9 MB）。画面のデータはサンプルです。</sub></p>

</div>

---

> [!NOTE]
> **claude-damn** は `.NET 8 / WPF` で作られた Windows 用ツールです。Claude がプロキシを通らずに実 IP を公開してしまう事態を防ぎます。ネイティブ **Windows Filtering Platform (WFP)** で Claude の通信先を制限し、異常を検知するとすぐに遮断します。IPv6・DNS・ルート・WebRTC のリークも検査します。Claude Desktop（通常 EXE / MSIX）に対応し、独立ゲートウェイを有効にすると、別途インストールした Claude CLI と T3 Code も保護できます。Anthropic の公式製品ではありません。

## 動作モード

同時に使えるモードは 1 つです。初期状態は通常モードです。

| モード | 向いている用途 | 他のアプリへの影響 | 有効にする方法 |
| :--- | :--- | :--- | :--- |
| [**独立ゲートウェイ**](#初回の使い方) | Claude だけを指定のプロキシに通す。Claude CLI や T3 Code も保護する | TUN を作成せず、システムのルート・プロキシ・DNS を変更しない | 「Overview → Traffic path」で「Turn on gateway」をクリック |
| [**通常モード**](#システムプロキシ併用-tun-専用モード) | Clash などの TUN をすでに使っている | システムプロキシは変更しない。タイムゾーン同期と Clash ルールの修復は他のアプリにも影響する | 初期モード。設定で WFP 厳格モードを有効にすることを推奨 |
| **マネージドゲートウェイ** | Claude の TCP・UDP・DNS をまとめて SOCKS5 上流に送る | **システムの既定ルートと DNS を変更する** | `install-gateway.ps1` で上流を設定し、`gateway-start --system-tun` を実行 |

アプリの画面は英語と中国語に対応しています。Windows の表示言語が中国語のときは中国語、それ以外は英語で表示され、「Settings」の右上で変更できます。以下の画面の項目名は英語表示のものです。ログ、`claude-damn.Cli.exe` の出力、リンク先のガイドは中国語です。

## 主な機能

**独立ゲートウェイ**　WFP は Claude からゲートウェイ専用ポートへの TCP 接続だけを許可します。UDP、QUIC、プロキシを使わない接続は遮断します。通信カードには、上り・下りの速度、接続、遅延、失敗がリアルタイムで表示されます。

**直接接続の防止**　ローカルの上流を使う場合は、Clash のコントローラーが必要です。直接接続への切り替え、DIRECT を指すプロキシグループ、確認できない状態を検出すると、転送を止めて既存の接続を閉じます。ルールモードでは、判定できないルールがある場合も転送を止めます。v2rayN や sing-box など、このコントローラーがないローカルプロキシでは、「Set upstream」で「This is v2rayN, sing-box or another proxy. Check the exit only」を選べます。先に想定する出口 IP または国を設定する必要があります。ゲートウェイは実際の出口を確認し続け、一致しなければ転送を止めます。プロキシ側で出口が切り替わった場合、検出まで最大 15 秒ほどかかるため、Clash より保護は弱くなります。

**Claude CLI と T3 Code**　別途インストールした Claude CLI は、初期状態では保護されません。「Overview」で T3 Code カードの歯車をクリックし、「Claude CLI protection」をオンにすると接続できます。その後、端末では `claude-damn.Cli.exe claude` で起動してください。`claude` を直接実行すると通信できません。端末の `claude` でローカル API 中継を使い続ける場合は、先に「Protect only the T3 Code program」（T3 Code だけを保護）にチェックを入れてからオンにしてください。Desktop と CLI は、検査・遮断・復旧を個別に行います。共通の出口に異常があると両方に影響する場合があります。更新時はヘルパーも更新して再起動してください。

**T3 Code の自動設定**　ホームから初めて T3 Code を起動すると、確認後に元の設定をバックアップし、Claude プロバイダーを自動設定します。専用の Claude プログラムが未ログインの場合は Claude の公式ログインを開き、ブラウザーでの認可後に T3 Code を開きます。専用プログラムはローカルの Claude Code と一緒には更新されません。新しいバージョンが必要なときは「Tools」の「Update Claude for T3 Code」で「Update」をクリックします。

**ブラウザからの Claude 利用**　「Traffic path → Set upstream」で「Claude in the browser」をオンにすると、ブラウザで開く Claude のページ、ログイン、支払いページも独立ゲートウェイを経由します。他のサイトには影響せず、TUN やシステムプロキシも不要です。Windows のプロキシスクリプトを書き込む機能で、初期設定はオフです。ゲートウェイが停止しているときは直接接続に切り替わらず、Claude のページは開けません。Clash のシステムプロキシがオンの間は、そちらが優先されます。

**Claude 専用ウィンドウ**　「Traffic path」の「Open window」をクリックするか、トレイアイコンを右クリックして「Open Claude window」を選ぶと、インストール済みの Chrome または Edge で、Claude のログインと利用のための別ウィンドウが開きます。このウィンドウで開くサイトはすべて独立ゲートウェイを経由するため、Claude が新しいドメインを使い始めても直接接続にはなりません。ログイン状態は普段のブラウザとは別に保存されます。ゲートウェイが停止している間は、このウィンドウから通信できません。ルールモードでは一部のログインページが拒否される場合があるため、Clash はグローバルモードを推奨します。

**テレメトリの遮断**　設定の 1 つのスイッチで、Desktop のクラッシュ報告、分析サービス、Claude CLI の利用統計とエラー報告をまとめて管理します。初期状態はオフです。リモートコントロール、機能フラグ、診断に影響する場合があります。分析サービスの遮断は独立ゲートウェイモードだけが対象です。このモードでは、遮断したサービス、ドメイン、時刻、回数をホームで確認できます。

**指定出口の検証**　任意の厳格な出口検証を有効にすると、25 項目めの必須チェック `claude-routing` が加わります。自分で用意したゲートウェイ証明サービスが必要です。通常のプロキシルールや IP プローブだけでは、実際の出口を証明できません。

### 1. カーネル級 2 層防御と Fail-Closed ゲート

| 防御レイヤー | 概要 |
| :--- | :--- |
| **WFP カーネルロック + ファイアウォール緊急停止** | ネイティブ WFP (`fwpuclnt.dll`) の `ALE_AUTH_CONNECT` により TUN インターフェース専用アウトバウンド許可を設定可能（ローカル MCP/プロキシ向けループバック許可は選択式）。有効化時に現行ユーザーの既存 Claude プロセスを終了・確認し、既存接続のバイパスを防止。**TUN 再接続時の WFP 自動再バインド**およびジャンクション重複による `stale` 誤検知修正、高並列ヘルパー名前付きパイプに対応。異常検知時は冪等な `HNetCfg.FwPolicy2` 遮断とプロセスツリー強制終了を連動実行します。 |
| **Claude TCP-only *(独立設定・初期値オフ)*** | 専用グループ `claude-damn.<SID>.TcpOnly` で検出済み Claude EXE/MSIX の全アウトバウンド UDP（全ポート・全インターフェース・全プロファイル）を遮断（プロキシコアは対象外）。有効化・起動復元・修復時に既存セッション終了とルール再読込を検証。有効時にルール欠損・失効・証拠不足があれば起動を阻止し、任意チェックによる格下げ不可。正常終了・アンインストール時は管理ルールのみ清掃し設定を保持します。*（音声・映像等のリアルタイム機能に影響する場合があります。）* |
| **Fail-Closed ロックと安全起動ゲート** | 遮断レベル異常を検知するとロック状態を永続化。Claude 終了や 5 秒軽量巡回では自動解除されず、ロック中に再起動された Claude も再終了します。「安全起動」ボタン／トレイメニューからは未ロックかつ全必須チェック合格時のみ起動を許可します。 |
| **システムプロキシ / TUN 二重経路検証 & 厳格ゲート** | Windows HTTP プロキシ有効時は、プロキシ経由とプロキシ回避 TUN 直結の双方を並列計測し、国または出口 IP の乖離で遮断。プロキシクライアントや VPN/TUN アダプタがオフラインの場合は即座に外部プローブをスキップし、実 IP の直接露出を防ぎます。 |
| **マルチクライアント対応 & 多段フォールバック** | `auto` / `Clash Verge` / `FlClash` / `Clash Nyanpasu` / `Mihomo Party` / `v2rayN` / `sing-box` / `WireGuard` / `other` に対応し、`198.18.*` Fake-IP TUN と `0.0.0.0/0` ルートを優先認識。IPv4 出口は Cloudflare trace → `ipinfo.io` → `ipwho.is` → `api.ip.sb`、タイムゾーンは `ipapi.co` → `ipinfo.io` → `ifconfig.co` → `ipwho.is` → ICU マッピングで多段解決します。 |
| **EXE / MSIX 両対応 & 単一インスタンス保護** | `%LOCALAPPDATA%\AnthropicClaude`、`%LOCALAPPDATA%\Programs\Claude`、MSIX `WindowsApps\Claude_` および `Claude-Data\<PFN>` を自動検出。ミューテックス (`Local\claude-damn.SingleInstance`) で多重起動を防ぎ、非同期バックグラウンド巡回・タイムアウト保護・トレイ安全終了を備えます。 |

### 2. 24 項目環境診断マトリクスと地域自動適応

- **必須ハードチェック *(通常モードではスキップ・格下げ不可)***：プロキシクライアント、VPN/TUN アダプタ、宛先別最適ルート (`default-route`)、出口 IP、IPv6 ルーティングテーブル (`::/0`・`2000::/3`・`64:ff9b::/96`) + 強制 IPv6 出口プローブ、管理者ヘルパー、ファイアウォール有効性、WFP 厳格モード、有効時の TCP-only ポリシー。独立ゲートウェイモードでは VPN/TUN アダプタを検査せず、ゲートウェイと出口を確認します。IPv6 の結果は参考表示です。
- **最適ルート検証と証跡鮮度**：具体的な宛先ごとに Windows 最適ルートを取得し、分割デフォルトルートやより具体的な物理バイパスを検出（ループバック・プライベート・リンクローカル接続を除外しつつ `198.18.*` とパブリック宛先を検査し、ULA IPv6 のみの TUN による誤遮断を防止）。直結 TUN プローブは接続前にインターフェースを検証します。ネットワーク変化時はフル再検証し、同一アダプタの出口基準は最大 **60 秒** で更新。全 `Evidence` に `observed_at`・`cached`・`collection_state`・`collection_error` を記録し、取得失敗を正常扱いしません。
- **ポリシー・任意チェック *(単項目再検証・項目別 `Skip`・`Warn` 格下げ対応)***：
  - Claude プロセスツリーとアクティブ接続監査（TCP `443` とループバックのみ許可）
  - Claude 実行中の出口 IP の 48 時間履歴 (`claude-usage-ips.log`)
  - `claude.ai` DNS 解決および Fake-IP トンネル検証
  - 独立ゲートウェイモードでは Windows の DNS イベントを監視し、Claude がゲートウェイを通さずに問い合わせたドメインと DNS サーバーを一覧表示（`dns-leak`）
  - ネイティブ UDP STUN + 内蔵 WebView2 ICE による 2 層 WebRTC リーク検査（`proxy` / `reject` ポリシー対応、確定した非 VPN グローバル IP リークは**格下げ不可**）
  - 出口タイムゾーン自動同期・終了時復元 + システム Locale + Claude `config.json` 言語検証
  - **ワンクリック地域再適応 (`set-region`)**：ノード切替後に出口国・タイムゾーン・Locale を再取得（`CN` 出口は拒否）しシステム時刻を同期
  - Clash Verge / FlClash 動作モードおよびカーネル先頭の固定ルール監査。標準モードは 16 件（13 ドメイン + 3 UDP 専用 STUN ポート）、指定出口モードは 27 件（16 ドメイン + 8 ホスト + 3 STUN ポート）。カスタムドメインの分だけ増加。FlClash のローカルポートは自動検出
  - ASN ネットワーク種別監査 (`ipinfo.io` + `PeeringDB`) と Claude HTTPS 到達性検査
  - IP 品質スコア。リスクスコア、プロキシ判定、データセンター判定、ブラックリスト、不正利用・侵害、出口の安定性の 6 項目で採点し、最も深刻な問題で上限を決定。プロキシ・VPN・Tor・不正利用・ブラックリストに該当すると最高 20 点、データセンターは最高 50 点、住宅回線と確認できない場合は最高 80 点。スコアは参考値
  - 初期設定では出口 IP を IPQuery、ProxyCheck、IPLocate に送信し、Spamhaus DROP リストはダウンロードしてローカルで照合。独自の HTTPS エンドポイントへの変更や無効化も可能

### 3. マルチアカウントのトランザクション隔離と暗号化スナップショット

- **`A–D` 独立アカウントスロット**：Fail-Closed 環境ゲート下でのみ切替を許可。プロセス間ミューテックス (`Local\claude-damn.AccountOp`)、`.new`/`.previous` ステージング入替、残存復旧、アトミックポインタ確定と自動ロールバックを採用。データは `%LOCALAPPDATA%\claude-damn\accounts` に独立保存されます。
- **スロット名と消去**：各スロットに名前を付けられます。名前はこの PC にのみ保存されます。不要になったアーカイブは確認後に消去できます。
- **アカウント間共有ホワイトリスト**：`keep-in-workspace.txt` に対応（絶対パス、`..` 越境、シンボリックリンクを自動拒否）。
- **`.csnap` 暗号化スナップショット**：`claude-switcher` の `CSNAP001` 形式と完全互換（**PBKDF2-HMAC-SHA256** 200,000 回 + **AES-256-CBC** + Encrypt-then-MAC **HMAC-SHA256** + Zip-Slip 検証付き展開）。

### 4. メンテナンスツール・CLI・マスク済み診断

- **ワンクリック環境修復**：管理者ヘルパー経由で DNS キャッシュクリア、タイムゾーン同期、リークしている非 VPN NIC のみ IPv6 無効化、Clash Verge `Script.js` のモード別修復（プロキシグループ自動検出・既存 `main` 保持・再起動後 `/rules` 検証・失敗時自動ロールバック）、旧 `Merge.yaml` 削除、WFP ポリシー再適用を実行。
- **読み取り専用診断ツール**：遮断履歴（日時・原因・関係したプログラム）、直接接続の拒否履歴（独立ゲートウェイを通らずに拒否された Claude の接続）、経路検索（サイトに適用される Clash のルールとノード、ゲートウェイが受け付けるか）、T3 Code 検査（Claude プロバイダーを項目ごとに確認）、Claude Code CLI 環境検査、独立プロキシ通信診断 (`diagnose-proxy`、ログ・状態ファイル無生成、終了コード `0`/`1`/`2`)。
- **使い捨て隔離ブラウザ**：拡張機能と非プロキシ UDP を強制無効化し、WebRTC からローカルアドレスが見えないことを確認してから URL を開きます。終了時に一時プロファイルを自動破棄。独立ゲートウェイモードではすべてのサイトがゲートウェイを経由し、通常モードでは外部への経路が TUN を通ることを先に確認します。
- **永続設定とマスク済み診断パッケージ**：`%LOCALAPPDATA%\claude-damn\config.json`、512 KiB 自動ローテーションのマスク済みログ (`logs\claude-damn.log`)、IP・API キーを除去した診断 `.zip` エクスポート。

---

## アーキテクチャ

```mermaid
flowchart TB
    subgraph UI["ユーザー層（通常権限）"]
        App["claude-damn.App (WPF / トレイ / WebView2 ICE)"]
        Cli["claude-damn.Cli (ヘッドレス CLI)"]
    end

    subgraph Core["claude-damn.Core"]
        Engine["24 項目チェックエンジン & Fail-Closed 評価"]
        Accounts["A–D アトミックアカウント管理 & CSNAP001 暗号化"]
        Updater["GitHub Release OTA 検証 (SHA-256)"]
    end

    subgraph Helper["claude-damn.Helper（管理者権限サービス）"]
        Pipe["ACL 保護名前付きパイプ (pipe.token)"]
        WFP["WFP アウトバウンドロック (fwpuclnt.dll / ALE_AUTH_CONNECT)"]
        FW["Windows Firewall COM (緊急遮断 & TCP-only)"]
        Repair["プロセスツリー終了 / 時刻復元 / IPv6 / Clash 修復"]
        Gateway["独立ゲートウェイ (127.0.0.1:37429)"]
    end

    subgraph Target["保護対象"]
        Claude["Claude Desktop (EXE / MSIX)"]
        ClaudeCli["Claude CLI / T3 Code (任意)"]
    end

    subgraph Exit["出口（モードによる）"]
        TUN["VPN / TUN 仮想インターフェース"]
        Upstream["SOCKS5 上流（ローカルの Clash など）"]
    end

    App --> Engine
    App --> Accounts
    App --> Updater
    Cli --> Engine
    Cli --> Accounts

    Engine -->|"認証付き IPC"| Pipe
    App -->|"認証付き IPC"| Pipe
    Pipe --> WFP
    Pipe --> FW
    Pipe --> Repair
    Pipe --> Gateway

    WFP -.->|"TUN またはゲートウェイのみ許可"| Claude
    WFP -.-> ClaudeCli
    FW -.->|"緊急遮断 / UDP 遮断"| Claude
    Claude -->|"通常モード"| TUN
    Claude -->|"独立ゲートウェイモード"| Gateway
    ClaudeCli -->|"独立ゲートウェイモード"| Gateway
    Gateway --> Upstream
```

任意のマネージドゲートウェイは図に含めていません。

---

## 24 項目チェックマトリクス

表は通常モードの内容です。独立ゲートウェイモードでは 3 番を検査せず、4 番でゲートウェイと出口を確認します。タイムゾーン、IPv6、IP 安定性、IP レピュテーションは参考表示となり、起動条件には影響しません。このモードには `dns-leak`（DNS 漏えい）が加わり、Claude 自身のドメインが Windows 経由で名前解決された場合に `Warn` を記録します。Claude Desktop の内蔵ブラウザーで開いた他のサイトは一覧表示のみです。起動条件には影響しません。

<details>
<summary><strong>クリックして全 24 項目マトリクスを展開</strong></summary>

| # | Check ID | 項目名 | 周期 | 種別 | 合格条件・異常時挙動 |
| :---: | :--- | :--- | :--- | :--- | :--- |
| 1 | `claude-process` | Claude プロセスツリー | 5 秒 | 情報 | 現行ユーザーの Claude プロセスを検出（未起動時は `Warn`） |
| 2 | `proxy-client` | プロキシクライアント | 5 秒 | **必須** | 対象または自動検出クライアント稼働中；失敗時は遮断し外部プローブをスキップ |
| 3 | `vpn-adapter` | VPN/TUN アダプタ | 5 秒 | **必須** | 仮想 NIC が `Up` かつ非 APIPA IPv4 を保持；失敗時は外部プローブをスキップ |
| 4 | `default-route` | 宛先別最適ルート | 5 秒 | **必須** | プローブ宛先およびアクティブ接続の最適ルートが TUN 経由（分割ルート対応） |
| 5 | `egress-ip` | 出口 IP | ≤ 60 秒 / 変化 | **必須** | 非 `CN`・国・固定 IP・有効な IPv4 許可リストの条件を満たし、システムプロキシ経路と TUN 直結経路の出口が一致 |
| 6 | `ip-consistency` | IP 安定性 | 実行中 | 任意 | IP の変更または 48 時間で 3 個以上の出口を検出すると警告。許可リスト内の切り替えは除外 |
| 7 | `timezone` | タイムゾーン整合 | 起動 / 30 分 | 任意 | Windows タイムゾーンが出口 IANA に対応（終了・アンインストール時に復元） |
| 8 | `locale` | システム Locale | 30 分 / 手動 | 任意 | ユーザーの地域形式が目標地域と一致 (`Warn`)。「Settings → Exit and region」で同期可能 |
| 9 | `dns` | DNS 解決 | 30 分 / 変化 | 任意 | 有効な解決結果を取得し、Fake-IP TUN は `198.18.*` と一致 |
| 10 | `ipv6` | IPv6 出口 | 30 分 / 手動 | **必須** | 非 VPN NIC に `::/0`・`2000::/3`・`64:ff9b::/96` が無く、公開 IPv6 は IPv4 と同国 |
| 11 | `webrtc` | WebRTC リーク | 起動 / 30 分 | 切替可 *(リーク必須)* | ネイティブ STUN と WebView2 ICE に非 VPN グローバル候補無し；確定リークは**格下げ不可**。独立ゲートウェイモードでは UDP を遮断する WFP ルールを確認 |
| 12 | `active-connections` | アクティブ接続 | 5 秒 | ポリシー | デュアルスタック TCP/UDP 取得成功、確立済み TCP は `443` またはループバックのみ |
| 13 | `helper-service` | 管理者ヘルパー | 5 秒 | **必須** | ACL 制限付き名前付きパイプが正常応答 |
| 14 | `wfp-policy` | WFP カーネルロック | 5 秒 | **必須** *(厳格時)* | 厳格モード有効時に `active`（`off`/`stale`/`unavailable` は遮断） |
| 15 | `firewall-readiness` | ファイアウォール状態 | 5 秒 | **必須** | `BFE`/`MpsSvc` 正常、アクティブプロファイル有効、ローカルポリシー有効・読取可能 |
| 16 | `clash-rules` | Clash 固定ルール | 30 分 / 手動 | 任意 | 統合後のドメイン一覧と 3 つの UDP STUN ポートが固定ルールと一致 |
| 17 | `client-language` | クライアント言語 | 30 分 / 手動 | 任意 | Claude `config.json` の `locale` プレフィックスが目標と一致 (`Warn`) |
| 18 | `asn` | ASN 種別 | 30 分 / 手動 | 任意 | `ipinfo.io` + `PeeringDB` が `Cable/DSL/ISP` と判定（その他は `Warn`） |
| 19 | `claude-domains` | Claude HTTPS | 30 分 / 変化 | 任意 | 有効な数値応答（`2xx`/`3xx` 正常、API `401` 認証要、`403`/`429` は `Warn`） |
| 20 | `ip-rep-score` | IP リスクスコア | 30 分 / 手動 | 任意 *(外部)* | リスクスコアが閾値（初期値 25）未満。IPQuery を ProxyCheck と IPLocate で相互確認。独自の HTTPS エンドポイントも指定可能 |
| 21 | `ip-rep-proxy` | IP プロキシ判定 | 30 分 / 手動 | 任意 *(外部)* | 公開プロキシ / VPN / Tor のすべてが偽 |
| 22 | `ip-rep-hosting` | IP データセンター判定 | 30 分 / 手動 | 任意 *(外部)* | ホスティング／データセンター IP でないこと（該当時は `Warn`、遮断なし） |
| 23 | `ip-rep-blacklist` | IP ブラックリスト | 30 分 / 手動 | 任意 *(外部)* | Spamhaus DROP IPv4 リストとローカルで照合（該当時は `Warn`、遮断なし）。独自エンドポイントでは一致件数が `0` |
| 24 | `tcp-only-policy` | Claude TCP-only | 5 秒 | **必須** *(有効時)* | 専用グループの全アウトバウンド UDP 遮断を検証（無効時は `Skip`） |

</details>

<details>
<summary><strong>証跡の解釈境界・WebRTC DNS 事前解決・TCP-only 操作仕様</strong></summary>

- **証跡の限界**：HTTP `2xx`/`3xx` は到達性、期待される API `401` は認証要求を示し、`403`/`429` は警告、例外や無応答は未検証となります。いずれもアカウント有効性やメッセージ送信可否を保証しません。DNS は解決・Fake-IP 特徴のみ検証し、UDP バインドは送信完了を意味せず、claude-damn の WebRTC プローブやルール読込はパケットキャプチャや Claude 内部挙動の代替ではありません。レピュテーション未設定・欠損・期限切れはクリーン IP を意味しません。
- **TCP-only 操作**：設定画面または CLI（`set-check-config '{"tcpOnlyEnabled":true}'` / `tcp-only-enable`）で有効化、`tcp-only-status` で参照、`tcp-only-disable` で無効化および管理ルール削除（最新版の稼働中ヘルパーが必要）。TCP-only は UDP のみ制御するため、TCP を TUN 限定にするには **WFP 厳格モード** を併用してください。
- **WebRTC `701` 警告と事前解決**：ブラウザ ICE 計測前に通常の `stun:` ホスト名をシステム DNS で IPv4/IPv6 アドレスへ事前解決し、欠損アドレス族による重複解決エラーを防止します（`stuns:` と TURN URL はそのまま保持、DNS 失敗時も元 URL を残してエラーを報告）。ICE 収集完了・出口一致のグローバル候補あり・全ネイティブ STUN 成功かつ出口一致の状態で、ネイティブ検証済み STUN の `701 / STUN host lookup received error` のみが残る場合は非遮断警告として生証跡を保持します。想定外のグローバル IP が見つかった場合は常に `Fail` となり無視・格下げできません。

</details>

---

## クイックスタート

### 動作要件

- **OS**：Windows 10 / 11 (x64)
- **ランタイム**：[Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/)（内蔵 WebRTC ICE プローブ用）
- **権限**：インストール・アンインストールおよび管理者ヘルパーに管理者権限が必要
- **ソースビルド時**：[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（任意：JS 構文検証用 Node.js）

### 方法 1：ビルド済み Release を使用 *（推奨）*

1. [GitHub Releases](https://github.com/snowpear-lab/claude-damn/releases) から `claude-damn-<version>-windows-x64.zip` と `SHA256SUMS-release.txt` を取得します。
2. PowerShell で SHA-256 を検証します：
   ```powershell
   Get-FileHash .\claude-damn-*-windows-x64.zip -Algorithm SHA256
   ```
3. 専用のフォルダーに展開し、`install.cmd` をダブルクリックして管理者の確認を許可します。`%ProgramFiles%\claude-damn\App` にインストールし、ログオン時の起動タスクとデスクトップのショートカットを作成します。.NET SDK は不要です。試すだけなら `claude-damn.App.exe` を直接起動できます。
4. [初回の使い方](#初回の使い方)に従ってモードを選び、チェックを完了します。

### 方法 2：ソースからビルド・インストール

> **1.0.6～1.0.9 からの更新**　更新の確認から互換パッケージを取得すると、従来の実行ファイル名、タスク、データフォルダーが維持されます。標準版に切り替えるには、Claude と旧版を終了し、インストール先とユーザーデータをバックアップしてください。新版の初回起動前に、旧版専用のインストール先を指定して下記の `install.ps1` を実行します。指定先はミラー同期され、旧データは `%LOCALAPPDATA%\claude-damn` に移動します。新旧両方のデータフォルダーが存在する場合は処理を中止します。ZIP の展開だけでは移行されません。

**管理者 PowerShell** で実行します：

```powershell
# デフォルト先 (%ProgramFiles%\claude-damn\App) へビルド＆インストール
.\install.ps1

# 専用フォルダーを指定する場合（他のファイルがあると中止します）
.\install.ps1 -InstallDir D:\Apps\claude-damn

# クリーンアンインストール（Helper --cleanup-all で WFP・FW ルール削除と時刻復元を実施、アカウントデータは保持）
.\install.ps1 -Uninstall
```

> [!IMPORTANT]
> Helper はログオン時に最高権限で起動します。インストール先を指定する場合は、管理者だけが書き込めるフォルダーにしてください。そうでないと、他のプログラムが Helper を置き換えて管理者権限を得るおそれがあります。以前 `D:\Apps\claude-damn` にインストールした場合は、`.\install.ps1` を再実行すると新しい場所に切り替わります。動作を確認してから古いフォルダーを削除してください。

> [!TIP]
> ウィンドウ右上の閉じるボタンはシステムトレイへの格納となります。終了するには、トレイメニューの **「Exit and close all Claude」** を選択してください。最初に Claude Desktop とすべての Claude Code セッションを終了するため、先に作業を保存してください。その後、元の Windows タイムゾーンを復元し、ファイアウォールルールと WFP ロックを解除します。

### 初回の使い方

Claude だけを保護する場合は、独立ゲートウェイを推奨します。

1. Claude を完全に終了し、Clash Verge または FlClash を起動しておきます。
2. 「Overview → Traffic path」で「Turn on gateway」をクリックし、上流アドレスを確認して管理者権限を許可します。自動検出に失敗した場合は「Set upstream」からローカルの SOCKS5 ポートを入力します。
3. 完全チェックに合格したら、「Safe start」で Claude Desktop を起動します。
4. T3 Code も保護する場合は、ホームの「Connect T3 Code」または「Start T3 Code」をクリックし、内容を確認します。

TUN を使い続ける場合は [TUN 専用モード](#システムプロキシ併用-tun-専用モード)を参照してください。

---

## システムプロキシ併用 TUN 専用モード

この節は通常モードの説明です。独立ゲートウェイモードでは代わりに `--proxy-server=http://127.0.0.1:37429` を渡します。

claude-damn の「安全起動」およびアカウント切替後の自動起動では Electron の `--no-proxy-server` を付与し、Codex など他アプリにシステムプロキシを残したまま Claude Desktop のみ TUN 経由に限定できます。

- **EXE / MSIX 両対応**：通常 EXE には起動引数と継承プロキシ環境変数（`HTTP_PROXY` / `HTTPS_PROXY` / `ALL_PROXY`）の除去を適用し、MSIX には Windows アプリケーションアクティベーション引数で渡します。システムプロキシ自体は変更しません。
- **WFP 厳格モードとの連携**：仮想 NIC への厳密な限定には **WFP 厳格モード有効** かつ **「ローカルループバック許可」オフ** を推奨します。起動引数がプロキシ回避を、WFP が非 TUN 通信の遮断を担います。

> [!IMPORTANT]
> 起動前に既存の Claude Desktop を完全に終了してください（既存インスタンスがあると単一インスタンス転送により `--no-proxy-server` が適用されないため起動を拒否します）。ショートカットや自動起動から直接起動すると引数が付かず、厳格 WFP によりローカルプロキシへの接続は遮断されます。TUN 先のノード選択は Clash 等のルールに従います。

---

## CLI リファレンス

`claude-damn.Cli.exe` はコアライブラリを共有し、スクリプト自動化やヘッドレス診断に利用できます：

| コマンド | 説明 |
| :--- | :--- |
| `check` / `checkdetail` | 全 24 項目チェックを実行（要約または詳細出力）。指定出口モードでは `claude-routing` を追加 |
| `check-item <check-id>` | 最小依存のみ更新する単項目再検証 |
| `status` / `switch <A\|B\|C\|D> [--no-launch]` | 現在スロット表示・Fail-Closed アトミック切替 |
| `set-region` | ノード切替後に出口国・タイムゾーン・Locale を再適応 |
| `get-client` / `set-client <mode>` | プロキシクライアント種別の確認・変更（`auto` / `clash-verge` / `flclash` / `clash-nyanpasu` / `mihomo-party` / `v2rayn` / `sing-box` / `wireguard` / `other`） |
| `get-flclash-controller` / `set-flclash-controller <port\|127.0.0.1:port\|auto>` | FlClash ローカルコントローラ設定 |
| `get-clash-folder` / `set-clash-folder <フォルダー\|auto>` | Clash の設定フォルダーの確認・変更。ポータブル版で必要 |
| `tcp-only-enable` / `tcp-only-status` / `tcp-only-disable` | Claude 専用アウトバウンド UDP 遮断の有効化・確認・無効化 |
| `rules-status` / `cli-info` | Clash 固定ルールの診断、またはローカルの各 Claude Code のバージョンと保護対象プロセスの一覧 |
| `route <ドメインまたは URL>` | サイトに適用される Clash のルールとノード、独立ゲートウェイが受け付けるかを表示。経路に問題があれば終了コード `1` |
| `open-safe <http(s)://url>` | 拡張機能・非プロキシ UDP を無効化した一時隔離ブラウザを起動。独立ゲートウェイモードではゲートウェイを経由 |
| `diagnose-proxy [--proxy <url> \| --config <file.json>]` | 副作用なしの独立プロキシ通信診断（終了コード `0`/`1`/`2`） |
| `gateway-start --claude-only` / `gateway-start --system-tun` | 独立ゲートウェイ、またはマネージドゲートウェイ（システムのルートと DNS を変更）を起動 |
| `gateway-status` / `gateway-flow` | ゲートウェイの状態または通信データを表示 |
| `gateway-stop` / `gateway-disable` | 遮断を維持したまま転送を停止、またはゲートウェイを無効にして通常モードに戻す |
| `gateway-cli [on\|t3\|off\|status]` | すべての独立 CLI を保護、T3 Code 専用プログラムのみ保護、オフ、状態表示 |
| `t3-check` | T3 Code の専用プログラム、Claude プロバイダー設定、ログイン状態を項目ごとに確認。問題があれば終了コード `1` |
| `gateway-browser [on\|off\|status]` | ブラウザから Claude 関連サイトへの接続を独立ゲートウェイ経由にする、オフ、状態表示 |
| `browser [https://url]` | Claude 専用ウィンドウを開く。すべてのサイトが独立ゲートウェイを経由 |
| `claude [引数...]` | 独立ゲートウェイの準備完了時に Claude CLI を起動し、その終了コードを返す |
| `live-audit [--t3]` | 実際の経路とテレメトリを監査。`--t3` は T3 Code 専用プログラムの TCP 接続のみ確認 |
| `privacy-audit` / `domain-audit` | ローカルのテレメトリ・プライバシー設定を確認、または Claude の各ドメインの到達性と出口を検査 |
| `disconnect-test` / `wfp-loopback-test` | 切断時の判定をオフラインで模擬、または一時ルールで WFP の遮断を自己診断 |
| `routing-preview [json]` / `routing-scope` | 指定出口の設定を事前確認、または保護範囲と出口証明の状態を表示 |
| `routing-simulate <current.json> [proposed.json]` / `routing-acceptance <records.json>` | ルーティングルールをオフラインで比較、またはマスク済みの受入記録を検査 |
| `network-history [1\|7\|30]` | 構造化されたネットワークイベント履歴を表示 |
| `block-history [1\|7\|30]` | 遮断の日時、原因、関係したプログラム、解除時刻を一覧表示（既定は 7 日） |
| `direct-attempts` | 現在のゲートウェイセッションで、Claude が独立ゲートウェイを通らずに試みて拒否された接続を一覧表示 |
| `snapshot-export <A\|B\|C\|D> <file.csnap>` | `CSNAP001` 暗号化スナップショット出力 *（パスワードは stdin）* |
| `snapshot-import <file.csnap> <A\|B\|C\|D>` | `CSNAP001` 暗号化スナップショット取込 *（パスワードは stdin）* |
| `get-check-config` / `set-check-config '<json>'` | 検査設定の取得・更新（`tcpOnlyEnabled`・`disabled`・`webrtcPolicy`・`ipReputation` 等） |
| `export-diagnostics <file.zip>` | IP や秘匿情報を除去した診断アーカイブを出力 |

---

## ビルドと OTA アップデート

### ローカルビルド

```powershell
# 各プロジェクトのビルド
dotnet build src\claude-damn.Core\claude-damn.Core.csproj -c Release
dotnet build src\claude-damn.Helper\claude-damn.Helper.csproj -c Release
dotnet build src\claude-damn.App\claude-damn.App.csproj -c Release
dotnet build src\claude-damn.Cli\claude-damn.Cli.csproj -c Release

# WebRTC スクリプト構文チェック
node --check src\claude-damn.App\web\webrtc\leak-check.js
```

JS 構文検証・PowerShell UTF-8 BOM/AST 検証・共有ランタイム発行（`publish\win-x64`、約 **180 MB**）を一括実行：

```powershell
.\build.ps1
```

開発時は先に管理者ヘルパーを起動してから WPF アプリを起動します：

```powershell
dotnet run --project src\claude-damn.Helper\claude-damn.Helper.csproj
dotnet run --project src\claude-damn.App\claude-damn.App.csproj
```

### GitHub Release OTA アップデート

- 起動時または「アップデートを確認」から GitHub Release を読み取り専用で照会します。
- 適用前に共有ランタイム zip を取得して `SHA256SUMS-release.txt` の **SHA-256** を照合し、UAC 承認後にタイムゾーンとネットワーク設定を復元してからファイルを置換します。
- 失敗時は自動ロールバックされ、旧ディレクトリは `.rollback.<tx>` として保持されます。更新が成功すると最新の 1 つだけを残します。`%LOCALAPPDATA%\claude-damn` のアカウントデータや設定は上書きされません。
- `claude-damn-vMAJOR.MINOR.PATCH` タグのプッシュで [`.github/workflows/claude-damn-release.yml`](./.github/workflows/claude-damn-release.yml) が Windows x64 zip と SHA-256 マニフェストを自動公開します。

> [!WARNING]
> 旧バージョンが検査中に停止して応答しない場合、単一インスタンス機構により既存プロセスが前面表示され新版へ切り替わりません。必ず旧インスタンスを終了してから新版を起動してください。

---

## ディレクトリ構成

```text
claude-damn/
├── src/
│   ├── claude-damn.App/      # WPF UI・システムトレイ・WebView2 ICE・アプリアイコン
│   ├── claude-damn.Core/     # 24 項目エンジン・WFP/ルート検証・A–D アカウント・CSNAP001・OTA
│   ├── claude-damn.Helper/   # 管理者名前付きパイプサービス (WFP / Firewall COM / 修復)
│   └── claude-damn.Cli/      # コア共有 CLI ツール
├── assets/                             # README 用の紹介動画とプレビュー
├── .github/workflows/                  # CI (claude-damn-ci.yml) および Release (claude-damn-release.yml)
├── build.ps1                           # 統合検証・共有ランタイムビルドスクリプト
├── build-ota.ps1                       # 標準版・旧版互換パッケージの作成スクリプト
├── install.ps1                         # 管理者インストーラ / クリーンアンインストーラ
├── install-gateway.ps1                 # ゲートウェイ上流の設定・マネージド版の導入スクリプト
├── prepare-t3-code.ps1                 # T3 Code 専用 Claude プログラムの準備スクリプト
├── apply-update.ps1                    # SHA-256 検証付き OTA 更新スクリプト (UTF-8 BOM)
├── LICENSE                             # AGPL-3.0 ライセンス全文
└── THIRD_PARTY_NOTICES.md              # サードパーティライセンス表記
```

---

## ドキュメント・参考プロジェクト・謝辞

### ドキュメント
- **リリースノート（中国語）**：[GitHub Releases](https://github.com/snowpear-lab/claude-damn/releases)
- **サードパーティライセンス表記**：[`THIRD_PARTY_NOTICES.md`](./THIRD_PARTY_NOTICES.md)

### 参考プロジェクト・謝辞
- [**YOURSJEYO/claude-switcher**](https://github.com/YOURSJEYO/claude-switcher) — 本プロジェクトの設計参考・上流プロジェクト。Windows CLI インターフェース、`A–D` マルチアカウント隔離スロット、`keep-in-workspace.txt` 共有パス、Clash 固定ルール仕様および `.csnap`（`CSNAP001`）暗号化スナップショット互換形式を参照しています。
- [**MyIPScan/leak-check**](https://github.com/MyIPScan/leak-check)（`@myipscan/leak-check` `1.0.4`, MIT）— 内蔵 WebView2 のブラウザ側 WebRTC ICE 候補収集ロジックに採用しています（詳細は [`THIRD_PARTY_NOTICES.md`](./THIRD_PARTY_NOTICES.md) を参照）。

## ライセンス

© 2026 claude-damn contributors。本プロジェクトは [GNU Affero General Public License v3.0 only（AGPL-3.0-only）](./LICENSE) で提供します。使用、改変、配布が可能です。本プログラムや改変版を配布する場合、または改変版をネットワーク経由で他者に使用させる場合は、同じライセンスで対応するソースコードを提供する必要があります。サードパーティのコンポーネントにはそれぞれのライセンスが適用されます（[`THIRD_PARTY_NOTICES.md`](./THIRD_PARTY_NOTICES.md) を参照）。
