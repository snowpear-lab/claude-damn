<div align="center">

<img src="./src/claude-damn.App/Assets/claude-damn-icon.png" alt="claude-damn logo" width="168" />

<h1>claude-damn</h1>

<p><strong>Windows 向け Claude ネットワークガード &amp; マルチアカウント隔離ワークベンチ</strong></p>

<p>Claude Desktop、Claude CLI、T3 Code の Claude を保護</p>

<p>
  独立ゲートウェイ &middot; 異常時の自動遮断 &middot; 24 項目の環境チェック &middot; 複数アカウントの切り替え &middot; 自動更新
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
  <a href="#コミュニティとフィードバック"><img src="https://img.shields.io/badge/QQ%20%E3%82%B0%E3%83%AB%E3%83%BC%E3%83%97-1138961789-12B7F5?style=flat-square&logo=qq&logoColor=white" alt="QQ 1138961789" /></a>
  <a href="https://t.me/+kHQEGIKWLtllNTI1"><img src="https://img.shields.io/badge/Telegram-%E3%82%B0%E3%83%AB%E3%83%BC%E3%83%97-26A5E4?style=flat-square&logo=telegram&logoColor=white" alt="Telegram" /></a>
</p>

<p>
  <a href="./README.md">简体中文</a> &middot;
  <a href="./README.en.md">English</a> &middot;
  <strong>日本語</strong>
</p>

<p>
  <a href="#クイックスタート">クイックスタート</a> &middot;
  <a href="#主な機能">主な機能</a> &middot;
  <a href="#コミュニティとフィードバック">コミュニティ</a> &middot;
  <a href="#システムプロキシ併用-tun-専用モード">TUN 専用モード</a> &middot;
  <a href="#24-項目チェックマトリクス">環境チェック</a> &middot;
  <a href="#cli-リファレンス">CLI</a> &middot;
  <a href="#仕組み">仕組み</a> &middot;
  <a href="#開発">開発</a>
</p>

<a href="./assets/claude-damn-promo-web.mp4?raw=true"><img src="./assets/claude-damn-promo.webp" alt="claude-damn 紹介動画の抜粋：独立ゲートウェイ、異常時の遮断、テレメトリ遮断、IP スコア、T3 Code の設定" width="100%" /></a>

<p><sub>音声なしの抜粋です。<a href="./assets/claude-damn-promo-web.mp4?raw=true">70 秒の完全版をダウンロード</a>（中国語字幕、音楽付き、1080p、9.9 MB）。画面のデータはサンプルです。</sub></p>

</div>

---

> [!NOTE]
> **claude-damn** は、Claude がプロキシを通らずに実 IP を公開してしまう事態を防ぐ Windows 用ツールです。Windows 標準の **WFP（Windows Filtering Platform）** で Claude の通信先を制限し、異常を検知するとすぐに遮断します。IPv6・DNS・ルート・WebRTC のリークも検査します。Claude Desktop（通常 EXE / MSIX）に対応し、独立ゲートウェイを有効にすると、別途インストールした Claude CLI と T3 Code も保護できます。Anthropic の公式製品ではありません。

## 動作モード

同時に使えるモードは 1 つです。初期状態は通常モードです。

| モード | 向いている用途 | 他のアプリへの影響 | 有効にする方法 |
| :--- | :--- | :--- | :--- |
| [**独立ゲートウェイ**](#初回の使い方) | Claude だけを指定のプロキシに通す。Claude CLI や T3 Code も保護する | TUN を作成せず、システムのルート・プロキシ・DNS を変更しない | 「Overview → Traffic path」で「Turn on gateway」をクリック |
| [**通常モード**](#システムプロキシ併用-tun-専用モード) | Clash などの TUN をすでに使っている | システムプロキシは変更しない。タイムゾーン同期と Clash ルールの修復は他のアプリにも影響する | 初期モード。設定で WFP 厳格モードを有効にすることを推奨 |
| **マネージドゲートウェイ** | Claude の TCP・UDP・DNS をまとめて SOCKS5 上流に送る | **システムの既定ルートと DNS を変更する** | `install-gateway.ps1` で上流を設定し、`gateway-start --system-tun` を実行 |

アプリの画面は英語と中国語に対応しています。Windows の表示言語が中国語のときは中国語、それ以外は英語で表示され、「Settings」の右上で変更できます。以下の画面の項目名は英語表示のものです。ログ、`claude-damn.Cli.exe` の出力、リリースノートは中国語です。

独立ゲートウェイでは、既定で Windows のタイムゾーンを同期します。すべてのアプリに影響します。起動時、出口の変更時、再接続時にゲートウェイの上流経由で ipinfo.io または ipwho.is に問い合わせ、IP と国が確認済みの出口と一致した場合だけ変更します。取得に失敗しても現在のタイムゾーンを維持し、起動を妨げません。「Settings → Exit and region」で同期をオフにして保存するか、トレイから終了すると元に戻ります。「Time zone match」のチェックを無効にした場合も同期しません。

## クイックスタート

### 動作要件

- Windows 10 または 11（x64）。インストールとアンインストールには管理者権限が必要です
- [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/)（WebRTC の検査に使用）
- 起動中のプロキシ。独立ゲートウェイではローカルの SOCKS5 ポート、通常モードでは TUN が必要です

### インストール

1. [GitHub Releases](https://github.com/snowpear-lab/claude-damn/releases/latest) から `claude-damn-<version>-windows-x64.zip` と `SHA256SUMS-release.txt` をダウンロードします。
2. PowerShell で zip の SHA-256 を計算し、`SHA256SUMS-release.txt` の値と照合します：
   ```powershell
   Get-FileHash .\claude-damn-*-windows-x64.zip -Algorithm SHA256
   ```
3. 専用のフォルダーに展開し、`install.cmd` をダブルクリックして管理者の確認を許可します。

`%ProgramFiles%\claude-damn\App` にインストールされ、Windows へのサインイン時に自動で起動します。デスクトップにショートカットも作成されます。試すだけなら `claude-damn.App.exe` を直接起動できます。

<details>
<summary><strong>別のフォルダーにインストールする</strong></summary>

展開したフォルダーで実行します：

```powershell
.\install.cmd -InstallDir D:\Apps\claude-damn
```

専用のフォルダーを指定してください。他のファイルがあるとインストールを中止します。

> [!IMPORTANT]
> Helper はログオン時に最高権限で起動します。インストール先を指定する場合は、管理者だけが書き込めるフォルダーにしてください。そうでないと、他のプログラムが Helper を置き換えて管理者権限を得るおそれがあります。

</details>

### 初回の使い方

Claude だけを保護する場合は、独立ゲートウェイを推奨します。

1. Claude を完全に終了し、Clash Verge または FlClash を起動しておきます。
2. 「Overview → Traffic path」で「Turn on gateway」をクリックし、上流アドレスを確認して管理者権限を許可します。自動検出に失敗した場合は「Set upstream」からローカルの SOCKS5 ポートを入力します。
3. 完全チェックに合格したら、「Safe start」で Claude Desktop を起動します。
4. T3 Code も保護する場合は、ホームの「Connect T3 Code」または「Start T3 Code」をクリックし、内容を確認します。

v2rayN や sing-box などを使う場合は、先に[プロキシごとの確認方法](#ネットワーク保護)をお読みください。TUN を使い続ける場合は [TUN 専用モード](#システムプロキシ併用-tun-専用モード)を参照してください。

**Clash Verge の混合ポートを変更する場合**

「Traffic path → Set upstream → Customize the Clash Verge mixed port」でポートを入力するか、「Suggest a free port」で空きポートを選びます。候補を表示しただけでは設定は変わりません。Claude と Clash Verge を完全に終了し、「Save to Clash Verge」をクリックして保存先を確認します。変更したファイルのバックアップ（.bak）は同じフォルダーに残ります。Clash Verge を再起動し、実際のポートを確認してください。独立ゲートウェイを使う場合は「Detect」で再検出してから「Save and turn on」をクリックします。Git などポートを固定しているアプリは個別に変更してください。元に戻すには同じ手順で以前のポートを入力します。ポートを変更してもデバイスチェックは無効になりません。

### 更新

claude-damn は起動時と、実行中は 6 時間ごとに GitHub で新しいバージョンを確認します。接続に失敗した場合は 15 分後に再試行します。新しいバージョンが見つかると、メインウィンドウの上部とシステムトレイに通知が表示され、「See what's new」で変更内容を確認してからインストールできます。間のバージョンを飛ばした場合は、その分の説明もまとめて表示します。説明は中国語です。「Update check」からいつでも確認できます。

- 更新をインストールすると、最初に Claude Code のセッションを含むすべての Claude が終了します。先に作業を保存してください。
- 更新パッケージは SHA-256 の照合と管理者の確認が済んでからインストールされ、失敗すると自動でロールバックします。旧バージョンは最新の 1 つだけを残します。
- アカウントデータと設定は `%LOCALAPPDATA%\claude-damn` にあり、更新では変更されません。
- 有効にした独立ゲートウェイは更新後に自動で再開し、出口の確認に合格してから転送します。それでも動いていない場合は、ホームの「Restart gateway」をクリックし、「Full check」を実行してください。

<details>
<summary><strong>旧バージョンからの更新</strong></summary>

- **`D:\Apps\claude-damn` にインストールしている場合**：「Update check」は元のフォルダーを使い続けます。新しい既定の場所に移すには、新版をダウンロードして `install.cmd` を実行し、動作を確認してから古いフォルダーを削除してください。
- **実行ファイル名が `ClaudeDesktop` で始まる旧版**：更新の提供は終了しました。「Update check」で新しいバージョンは見つかりません。Claude と旧版を終了し、インストール先とユーザーデータをバックアップしてから、新版をダウンロードして `install.cmd -InstallDir <旧版専用のインストール先>` を実行してください。指定先はミラー同期され、旧データは `%LOCALAPPDATA%\claude-damn` に移動し、管理ルールと起動タスクも更新されます。新旧両方のデータフォルダーが存在する場合は処理を中止します。ZIP の展開だけでは移行されません。
- **旧版が検査中に応答しなくなった場合**：もう一度開いても同じプロセスが前面に出るだけです。旧プロセスを終了してから新版を起動してください。

</details>

### 終了とアンインストール

ウィンドウ右上の閉じるボタンでは、システムトレイに格納されるだけです。終了するには、トレイメニューの「Exit and close all Claude」を選択してください。最初に Claude Desktop とすべての Claude Code セッションを終了し、その後で元の Windows タイムゾーンを復元し、ファイアウォールルールと WFP ロックを解除します。遮断中に終了した場合、遮断はそのまま残ります。claude-damn を開き直してチェックに合格するまで、Claude は通信できません。

アンインストールするには、展開したフォルダーで実行します：

```powershell
.\install.cmd -Uninstall
```

ネットワークルール、起動タスク、ショートカットと、Claude Code の設定に書き込んだテレメトリ用の変数を削除し、タイムゾーンを復元してからプログラムフォルダーを削除します。他のファイルがある場合は、フォルダー全体を残します。アカウントデータと設定は `%LOCALAPPDATA%\claude-damn` に残ります。

## 主な機能

### ネットワーク保護

- **独立ゲートウェイ**：WFP（Windows Filtering Platform）は、Claude からゲートウェイ専用ポートへの TCP 接続だけを許可します。UDP、QUIC、プロキシを使わない接続は遮断し、他のアプリのルートと DNS は変わりません。ホームには、上り・下りの速度、接続、遅延、失敗がリアルタイムで表示されます。
- **異常時の遮断**：異常を検知すると、すぐに通信を止めて Claude を終了し、独立ゲートウェイも接続を切断して拒否します。遮断は自動では解除されず、その間に開き直した Claude も終了します。claude-damn を終了しても遮断は続き、開き直してチェックに合格した後に手動で解除できます。「Safe start」は、遮断中でなく、必須チェックにすべて合格したときだけ Claude を起動します。
- **新しい出口は確認が必要**：独立ゲートウェイは、最初にチェックに合格したときの出口 IP を記録します。その後、出口が別の IP に変わると、ホームで「Confirm the new exit」をクリックするまで Claude の通信は止まったままです。確認済みの出口は再度確認されません。不要な場合は、「Settings → Exit and region」で出口 IP の許可リストをオフにします。
- **環境チェック**：[24 項目のチェック](#24-項目チェックマトリクス)で、プロキシ、ルート、出口、IPv6、DNS、WebRTC、タイムゾーン、IP 品質を確認します。IP 品質は「IP 品質を検査」をクリックしたときだけ照会します。結果は参考表示で、Claude を遮断しません。初期設定では、照会時に出口 IP を IPQuery、ProxyCheck、IPLocate に送信します。独自のエンドポイントへの変更や無効化もできます。
- **テレメトリの遮断**：「Settings」の 1 つのスイッチで、Desktop の利用イベントとクラッシュ報告、デバイス接続、分析サービス、Claude Code の利用統計とエラー報告（デスクトップ版内のセッションを含む）をまとめて管理します。Claude Code については、ユーザー設定に `DISABLE_TELEMETRY` と `DISABLE_ERROR_REPORTING` を書き込み、オフにすると取り除きます。初期状態はオフです。オンの間はリモートコントロールと一部の新機能が使えず、診断にも影響する場合があります。Desktop の利用イベントとクラッシュ報告は、チャットと同じ `claude.ai` に送られます。そのため claude-damn は `CI=false` を付けて Desktop を起動し、Desktop 自身に送信を止めさせます。これは非公開の動作で、更新後に効かなくなる可能性があります。`claude-damn.Cli.exe privacy-audit` で Desktop のログから確認できます。Claude が起動するプログラムにもこの変数が渡り、`CI` の有無だけを調べるものは CI 環境として動作します。通常モードの MSIX 版には適用されません。アカウント、出口 IP、会話とそれに付くシステム情報、claude.ai ページの性能データは遮断できません。デバイス接続（`bridge.claudeusercontent.com`）は、スマートフォンやクラウドのセッションがこの PC を使えるようにコンピューター名を登録します。遮断するとこの機能は使えなくなり、Claude in Chrome も動かない場合があります。デバイス接続と分析サービスの遮断は独立ゲートウェイモードだけが対象です。このモードでは、遮断したサービス、ドメイン、時刻、回数を、Desktop、Desktop 内の Claude Code、独立 CLI に分けてホームで確認できます。
- **指定出口の検証**：任意の機能です。24 項目に必須チェック `claude-routing` を加えます。先に「Settings」の「Preview these settings」で結果を確認できます。厳格なチェックに合格するには、自分で用意したゲートウェイ証明サービスが必要です。通常のプロキシルールや IP プローブだけでは、実際の出口を証明できません。

独立ゲートウェイでローカルのプロキシを使う場合、確認方法はプロキシクライアントによって異なります。

| ローカルプロキシ | 確認方法 | 注意 |
| :--- | :--- | :--- |
| コントローラーを備えた Clash 系クライアント | 現在のモード、ルール、ノードを読み取ります。ノードやモードの変更、直接接続への切り替え、DIRECT を指すプロキシグループ、`claude.ai` の経路を確認できない状態を検出すると、約 1 秒以内に転送を止めて既存の接続を閉じ、新しい出口を確認できたら再開します | グローバルモードでプロキシノードを 1 つ選ぶことを推奨します。負荷分散グループには対応していません。ルールモードでは、直接接続になるサイト、ルールを判定できないサイト、確認済みの出口と異なるノードを使う Claude のドメインについて、そのサイトへの接続だけを拒否します。プロバイダーが同じノードの出口 IP を変更した場合、検出まで 10 秒ほどかかります |
| v2rayN、sing-box など | 出口だけを確認します。「Set upstream」で「This is v2rayN, sing-box or another proxy. Check the exit only」にチェックを入れ、先に想定する出口 IP または国を設定します | プロキシ側で出口が切り替わった場合、検出まで最大 15 秒ほどかかるため、Clash より保護は弱くなります |

### Claude CLI と T3 Code

端末や T3 Code に別途インストールした Claude CLI は、初期状態では保護されません。保護するには、「Overview」で T3 Code カードの歯車をクリックし、「Claude CLI protection」をオンにします。

- その後、端末では `claude-damn.Cli.exe claude` で起動してください。`claude` を直接実行すると通信できません。
- T3 Code では Claude アカウントでログインし、端末ではローカル API 中継を使い続ける場合は、先に「Protect only the T3 Code program」にチェックを入れてからオンにしてください。
- ホームから初めて T3 Code を起動すると、確認後に Claude プロバイダーのプロキシと関連設定を自動で行います。専用の Claude プログラムが未ログインの場合は Claude の公式ログインを開き、ブラウザーでの認可後に T3 Code を開きます。
- 専用プログラムはローカルの Claude Code と一緒には更新されません。新しいバージョンが必要なときは、「Tools」の「Update Claude for T3 Code」を使ってください。
- Desktop と接続済みの CLI は、検査・遮断・復旧を個別に行います。共通の出口に異常があると、両方に影響する場合があります。

### Claude が起動する ssh

ssh はプロキシの環境変数を読み取りません。Claude から実行するとサーバーへ直接接続するため、独立ゲートウェイモードでは遮断の原因になります。独立ゲートウェイを有効にすると、ssh もゲートウェイを経由させるかどうかを claude-damn が一度だけ確認します。同意すると `~/.ssh/config` の末尾に数行を追加し、インストール先の変更時には更新、ゲートウェイの無効化やアンインストール時には削除します。後からホームの「配置上游」、または `claude-damn.Cli.exe gateway-ssh on` / `off` で変更できます。

- ゲートウェイを経由するのは Claude が起動した ssh だけです。自分の端末の ssh 設定は変わりませんが、同じ実行ファイルのパスを厳格モードに登録すると、端末からの直接接続もブロックされます。既存の `ProxyJump` はそのまま使え、踏み台サーバーにもゲートウェイ経由で接続します。`ProxyCommand` を設定済みのホストは元の設定を維持し、自動的にはゲートウェイを経由しません。
- ゲートウェイの停止中、Claude の遮断中、またはノードが ssh のポートを許可しない場合、接続は失敗し、直接接続には切り替わりません。ゲートウェイが出口を再確認するときは、使用中の ssh も切断されます。
- 変更するのは claude-damn が追加した行だけです。ほかの内容はそのまま残り、変更前に `config.claude-damn.bak` へバックアップします。安全に変更できない場合はファイルに触れず、理由を表示します。
- Claude が起動したかどうかを先に確認するため、自分の端末の ssh は起動が約 0.5 秒遅くなります。
- 手動で追加する場合は、`claude-damn.Cli.exe ssh-config` で出力した行をファイルの末尾に置いてください。

### ブラウザーで Claude を使う

どちらの方法も独立ゲートウェイを経由します。ゲートウェイが停止しているときは Claude を開けず、直接接続には切り替わりません。Claude Desktop の遮断中はどちらの方法も切断され、遮断を解除すると再び使えます。

| | Claude in the browser | Claude 専用ウィンドウ |
| :--- | :--- | :--- |
| 向いている用途 | 普段のブラウザーをそのまま使う | Claude のログインと利用を分ける |
| ゲートウェイを経由するサイト | Claude のページ、ログイン、支払いページ。他のサイトには影響しません | ウィンドウで開くすべてのサイト。Claude が新しいドメインを使い始めても直接接続にはなりません |
| 開き方 | 「Traffic path → Set upstream」でオンにします。初期状態はオフです | 「Traffic path」の「Open window」をクリックするか、トレイメニューの「Open Claude window」を選びます |
| ログイン状態 | 普段のブラウザーと同じ | 別に保存 |
| 注意 | Windows のプロキシスクリプトを書き込みます。Clash のシステムプロキシがオンの間は、そちらが優先されます | インストール済みの Chrome または Edge を使います。ルールモードでは一部のログインページが拒否される場合があるため、Clash はグローバルモードを推奨します |

### 複数アカウント

- **A–D の 4 スロット**：ログインとデータをスロットごとに保存します。名前を付けることもでき、名前はこの PC にのみ保存されます。遮断中や環境チェックに異常があるときは切り替えられません。失敗すると自動でロールバックし、途中で電源が切れても復旧します。
- **アーカイブの消去**：不要になったアーカイブは確認後に消去できます。消去すると元に戻せません。
- **共有ファイル**：`keep-in-workspace.txt` に書いたパスは全アカウントで共有します。絶対パス、`..` による越境、シンボリックリンクは拒否します。
- **暗号化スナップショット**：使用中のアカウントも含め、パスワード付きの `.csnap` ファイルにバックアップし、任意の空きスロットに読み込めます。`claude-switcher` の形式と互換性があります。

### 診断ツール

「Tools」で Checks & logs、Route test、Privacy、Plugins、Maintenance を切り替えられます。各項目には直近の結果が残り、Plugins は開くたびに更新されます。

起動後の最初のネットワークチェックが終わると、Desktop と Claude Code のプライバシー設定と既存のプラグイン設定をバックグラウンドで確認します。時刻付きの結果は「Tools → Privacy」で確認できます。プロキシの競合の可能性、利用統計の設定の不一致、プラグイン設定の読み取りエラーがある場合はトレイで通知します。通信が遮断されている場合は遮断通知を優先します。この確認は起動可否の判定には影響せず、プラグインの実行、会話のスキャン、設定変更、比較基準の保存も行いません。

「Tools → Plugins」で Claude Code のユーザー設定と既存の LiteLoaderCC プラグインの有効・無効を確認し、個別に切り替えられます。LiteLoaderCC の設定変更前に Claude Desktop を完全に終了してください。表示されるのは保存済みの設定で、プロジェクトや組織の設定が優先される場合があります。一覧を開いてもプラグインは実行されません。ローダーのインストールや Desktop 本体の変更も行いません。

「Tools → Privacy → Claude Code privacy」で現在のユーザー設定を確認できます。利用統計とエラー報告のほか、アンケート、フィードバック、必須でない通信を確認し、後者の 3 項目は確認後に個別に無効化できます。**必須でない通信を無効にすると、自動更新と Remote Control も停止します。** 既存の設定は保持し、本アプリが追加した値が `"1"` のままの項目だけを取り消せます。変更後は Claude Code のセッションを再起動してください。

「Tools → Privacy → Desktop privacy check」は Claude Code と LiteLoaderCC のプロキシ設定が独立ゲートウェイと競合する可能性も確認します。プラグインは読み込まず、プロキシのアドレスも保存しません。ローカルの設定や記録からサーバーへの送信は確認できません。

- **One-click repair**（通常モード）：DNS キャッシュと WFP ポリシーを更新し、タイムゾーンを同期し、リークしているアダプターの IPv6 を無効にし、Clash Verge のルールを修復します。ルールの修復に失敗すると自動でロールバックします。
- **Block history と Direct connections blocked**：遮断の日時、原因、関係したプログラムと、Claude が独立ゲートウェイを通らずに試みて拒否された接続を確認できます。
- **Live privacy monitoring** は既定でオフです。「Tools → Privacy」でモードを選択し、「Apply mode」で確認します。既定と既存の T3 専用プロファイルに設定を書き込みます。セッションを再起動し、`/hooks` で 3 種類のイベントを確認してください。新しいプロファイルを追加したら再設定してください。[Claude Code のフック](https://code.claude.com/docs/en/hooks) の失敗時に実行を止めるには 2.1.295 以降が必要です。
  - シェル、ファイル、URL、一部の MCP 引数を検査します。ユーザーパスのみなら通知だけです。確認の動作は権限モードとクライアントに依存します。確認・遮断モードでは実行前の検査に失敗すると拒否を要求し、対応するシェルと MCP の成功結果に認証情報の疑いがあれば置換を要求します。他の形式とエラーは通知のみです。誤検出や見落としがあり、通信やテレメトリは取り消せません。
  - 通知は届かない場合があります。最大 32 件をメモリに保持します。アプリを終了してもフックは残ります。インストール先を移動する前にオフにし、セッションを再起動してください。
- **Local privacy audit**。診断ツールで **Scan** を押すと、`~/.claude/projects` と T3 専用プロファイルにある直近 24 時間の Claude Code セッションとサブエージェントの記録を調べます。通信、操作の遮断、レポートの保存は行わず、元の記録も変更しません。
  - 音声、言語、プロキシ、ユーザーパス、認証情報の可能性などを、呼び出し、エラーを含む結果、ローカルのリクエストで参照された結果のスナップショットに分けて表示します。スナップショットは分類ごとに初回の参照だけを数えます。各列は重複する場合があり、サーバーへの送信を証明するものではありません。
  - 分類と段階ごとに件数、直近 3 件の時刻、プロファイルの種類を表示します。文字列による判定には誤検出や見落としがあります。対象外のプロファイルや記録の欠落にもご注意ください。新しいファイルから合計 1 GiB、1 行 4 MiB が上限です。リンクやオフラインファイル、読み取れない記録を飛ばした場合はその旨を表示します。
- **Route lookup**：サイトに適用される Clash のルールとノード、独立ゲートウェイが受け付けるかを表示します。
- **各種検査**：T3 Code の Claude プロバイダーを項目ごとに確認し、この PC にあるすべての Claude Code を検査し、プロキシ通信を診断します。
- **使い捨て隔離ブラウザー**：拡張機能と非プロキシ UDP を無効にし、WebRTC からローカルアドレスが見えないことを確認してから URL を開きます。閉じると一時データを自動で削除します。独立ゲートウェイモードではすべてのサイトがゲートウェイを経由し、通常モードでは外部への経路が TUN を通ることを先に確認します。
- **マスク済み診断パッケージ**：書き出した ZIP には IP、API キー、アカウントの秘匿情報は含まれません。

## コミュニティとフィードバック

- **Telegram グループ**：[参加する](https://t.me/+kHQEGIKWLtllNTI1)
- **QQ グループ**：**1138961789**。スマートフォンの QQ で下のコードを読み取るか、番号を検索してください。
- **不具合と提案**：アプリのバージョン、動作モード、プロキシクライアントを添えて [Issue](https://github.com/snowpear-lab/claude-damn/issues) を作成してください。
- **ログの添付**：「Tools」の「Export redacted diagnostics」を使ってください。アカウント情報、API キー、プロキシの購読リンクは、グループや Issue に投稿しないでください。

<div align="center">

<img src="./assets/qq-group.webp" alt="claude-damn QQ グループの QR コード、番号 1138961789" width="260" />

</div>

## システムプロキシ併用 TUN 専用モード

この節は通常モードの説明です。独立ゲートウェイモードでは代わりに `--proxy-server=http://127.0.0.1:37429` を渡します。

claude-damn の「安全起動」およびアカウント切替後の自動起動では Electron の `--no-proxy-server` を付与し、Codex など他アプリにシステムプロキシを残したまま Claude Desktop のみ TUN 経由に限定できます。

- **EXE / MSIX 両対応**：通常 EXE には起動引数と継承プロキシ環境変数（`HTTP_PROXY` / `HTTPS_PROXY` / `WS_PROXY` / `WSS_PROXY` / `ALL_PROXY`）の除去を適用し、MSIX には Windows アプリケーションアクティベーション引数で渡します。システムプロキシ自体は変更しません。
- **WFP 厳格モードとの連携**：仮想 NIC への厳密な限定には **WFP 厳格モード有効** かつ **「ローカルループバック許可」オフ** を推奨します。起動引数がプロキシ回避を、WFP が非 TUN 通信の遮断を担います。

> [!IMPORTANT]
> 起動前に既存の Claude Desktop を完全に終了してください（既存インスタンスがあると単一インスタンス転送により `--no-proxy-server` が適用されないため起動を拒否します）。ショートカットや自動起動から直接起動すると引数が付かず、厳格 WFP によりローカルプロキシへの接続は遮断されます。TUN 先のノード選択は Clash 等のルールに従います。

## 24 項目チェックマトリクス

表は通常モードの内容です。独立ゲートウェイモードでは 3 番を検査せず、4 番でゲートウェイと出口を確認します。タイムゾーンの自動同期は既定で有効です。タイムゾーン、IPv6、IP 安定性のチェックは起動条件には影響しません。20～23 番はどのモードでも参考表示で、手動で照会するまで「未检测」（未検査）と表示します。独立ゲートウェイモードの ASN も同じ照会を使います。このモードには `dns-leak`（DNS 漏えい）が加わり、Claude 自身のドメインが Windows 経由で名前解決された場合に `Warn` を記録します。Claude Desktop の内蔵ブラウザーで開いた他のサイトは一覧表示のみです。起動条件には影響しません。

<details>
<summary><strong>クリックして全 24 項目マトリクスを展開</strong></summary>

| # | Check ID | 項目名 | 周期 | 種別 | 合格条件・異常時挙動 |
| :---: | :--- | :--- | :--- | :--- | :--- |
| 1 | `claude-process` | Claude プロセスツリー | 5 秒 | 情報 | 現行ユーザーの Claude プロセスを検出（未起動は正常とみなし `Ok`） |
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
| 20 | `ip-rep-score` | IP リスクスコア | 手動 | 参考 *(外部)* | リスクスコアが閾値（初期値 25）未満（閾値以上は `Warn`）。IPQuery を ProxyCheck と IPLocate で相互確認。独自の HTTPS エンドポイントも指定可能 |
| 21 | `ip-rep-proxy` | IP プロキシ判定 | 手動 | 参考 *(外部)* | 公開プロキシ / VPN / Tor のすべてが偽（該当時は `Warn`） |
| 22 | `ip-rep-hosting` | IP データセンター判定 | 手動 | 参考 *(外部)* | ホスティング／データセンター IP でないこと（該当時は `Warn`） |
| 23 | `ip-rep-blacklist` | IP ブラックリスト | 手動 | 参考 *(外部)* | Spamhaus DROP IPv4 リストとローカルで照合（該当時は `Warn`）。独自エンドポイントでは一致件数が `0` |
| 24 | `tcp-only-policy` | Claude TCP-only | 5 秒 | **必須** *(有効時)* | 専用グループの全アウトバウンド UDP 遮断を検証（無効時は `Skip`） |

</details>

<details>
<summary><strong>証跡の解釈境界・WebRTC DNS 事前解決・TCP-only 操作仕様</strong></summary>

- **証跡の限界**：HTTP `2xx`/`3xx` は到達性、期待される API `401` は認証要求を示し、`403`/`429` は警告、例外や無応答は未検証となります。いずれもアカウント有効性やメッセージ送信可否を保証しません。DNS は解決・Fake-IP 特徴のみ検証し、UDP バインドは送信完了を意味せず、claude-damn の WebRTC プローブやルール読込はパケットキャプチャや Claude 内部挙動の代替ではありません。レピュテーション未設定・欠損・期限切れはクリーン IP を意味しません。
- **TCP-only 操作**：設定画面または CLI（`set-check-config '{"tcpOnlyEnabled":true}'` / `tcp-only-enable`）で有効化、`tcp-only-status` で参照、`tcp-only-disable` で無効化および管理ルール削除（最新版の稼働中ヘルパーが必要）。TCP-only は UDP のみ制御するため、TCP を TUN 限定にするには **WFP 厳格モード** を併用してください。
- **WebRTC `701` 警告と事前解決**：ブラウザ ICE 計測前に通常の `stun:` ホスト名をシステム DNS で IPv4/IPv6 アドレスへ事前解決し、欠損アドレス族による重複解決エラーを防止します（`stuns:` と TURN URL はそのまま保持、DNS 失敗時も元 URL を残してエラーを報告）。ICE 収集完了・出口一致のグローバル候補あり・全ネイティブ STUN 成功かつ出口一致の状態で、ネイティブ検証済み STUN の `701 / STUN host lookup received error` のみが残る場合は非遮断警告として生証跡を保持します。想定外のグローバル IP が見つかった場合は常に `Fail` となり無視・格下げできません。

</details>

<details>
<summary><strong>チェックのルールとデータソース</strong></summary>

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
  - IP 品質は手動照会。ホーム画面で「IP 品質を検査」をクリックすると、リスクスコア、プロキシ判定、データセンター判定、ブラックリスト、各情報源の結果を環境チェック画面に表示。結果は参考表示で、保護や起動には影響しない
  - 照会時は初期設定で出口 IP を IPQuery、ProxyCheck、IPLocate に送信し、Spamhaus DROP リストはダウンロードしてローカルで照合。独自の HTTPS エンドポイントへの変更や無効化も可能

</details>

## CLI リファレンス

`claude-damn.Cli.exe` はインストール先のフォルダーにあります。アプリとコアを共有し、スクリプトやヘッドレス診断に利用できます。

**チェック**

| コマンド | 説明 |
| :--- | :--- |
| `check` / `checkdetail` | 全 24 項目チェックを実行（要約または詳細出力）。指定出口モードでは `claude-routing` を追加 |
| `check-item <check-id>` | 最小依存のみ更新する単項目再検証 |
| `set-region` | ノード切替後に出口国・タイムゾーン・Locale を再適応 |
| `live-audit [--t3]` | 実際の経路とテレメトリを監査。`--t3` は T3 Code 専用プログラムの TCP 接続のみ確認 |
| `privacy-audit` / `domain-audit` | ローカルのテレメトリ・プライバシー設定を確認、または Claude の各ドメインの到達性と出口を検査 |
| `desktop-privacy [--save-baseline]` | Desktop のメタデータ、ローカルの痕跡、利用イベント、Claude Code のプライバシー設定、LiteLoaderCC や Claude Code のプロキシとの競合の可能性を確認。オプション指定時のみ基準を更新し、プロキシのアドレスは保存しません。 |
| `disconnect-test` / `wfp-loopback-test` | 切断時の判定をオフラインで模擬、または一時ルールで WFP の遮断を自己診断 |

**独立ゲートウェイとブラウザー**

| コマンド | 説明 |
| :--- | :--- |
| `gateway-start --claude-only` / `gateway-start --system-tun` | 独立ゲートウェイ、またはマネージドゲートウェイ（システムのルートと DNS を変更）を起動 |
| `gateway-status` / `gateway-flow` | ゲートウェイの状態または通信データを表示 |
| `gateway-stop` / `gateway-disable` | 遮断を維持したまま転送を停止、またはゲートウェイを無効にして通常モードに戻す |
| `gateway-browser [on\|off\|status]` | ブラウザから Claude 関連サイトへの接続を独立ゲートウェイ経由にする、オフ、状態表示 |
| `browser [url]` | Claude 専用ウィンドウを開く。すべてのサイトが独立ゲートウェイを経由。`https://` の URL と `http://localhost` などこの PC のページに対応 |
| `route <ドメインまたは URL>` | サイトに適用される Clash のルールとノード、独立ゲートウェイが受け付けるかを表示。経路に問題があれば終了コード `1` |
| `direct-attempts` | WFP が拒否した段階を表示。確立後に検出した TCP 接続は遮断履歴で確認。共有ツールの記録には別セッションのものも含まれます |
| `gateway-tools status` / `set` / `off` | 既定では無効。`set` に python.exe、python3.exe、pythonw.exe、ssh.exe のフルパスを指定して確認し、`--confirm-shared` を付けて一覧を置換。独立ゲートウェイでは通常の端末や別ユーザーを含む同じパスの全プロセスが制限され、Claude 配下のツールだけがゲートウェイを利用できます。別のパスには継承されません |
| `open-safe <http(s)://url>` | 拡張機能・非プロキシ UDP を無効化した一時隔離ブラウザを起動。独立ゲートウェイモードではゲートウェイを経由 |

**Claude CLI と T3 Code**

| コマンド | 説明 |
| :--- | :--- |
| `claude [引数...]` | 独立ゲートウェイの準備完了時に Claude CLI を起動し、その終了コードを返す |
| `gateway-cli [on\|t3\|off\|status]` | すべての独立 CLI を保護、T3 Code 専用プログラムのみ保護、オフ、状態表示 |
| `gateway-ssh [on\|off\|status]` | Claude が起動する ssh を独立ゲートウェイ経由にする、オフ、状態表示。`~/.ssh/config` 末尾の行を自動で管理 |
| `ssh-config` | この行を出力するだけ（手動で追加する場合） |
| `t3-check` | T3 Code の専用プログラム、Claude プロバイダー設定、ログイン状態を項目ごとに確認。問題があれば終了コード `1` |

**診断と履歴**

| コマンド | 説明 |
| :--- | :--- |
| `rules-status` / `cli-info` | Clash 固定ルールの診断、またはローカルの各 Claude Code のバージョンと保護対象プロセスの一覧 |
| `diagnose-proxy [--proxy <url> \| --config <file.json>]` | 副作用なしの独立プロキシ通信診断（終了コード `0`/`1`/`2`） |
| `block-history [1\|7\|30]` | 遮断の日時、原因、関係したプログラム、解除時刻を一覧表示（既定は 7 日） |
| `session-audit [1\|7\|30]` | 直近 1、7、30 日のローカルのツール記録を確認（既定は 24 時間）。読み取りが不完全な場合や引数に誤りがある場合は 2 を返します |
| `privacy-guard status\|monitor\|ask\|block\|off` | リアルタイム監視の設定確認、通知のみ、毎回確認、遮断、無効化。変更は直接保存されます |
| `network-history [1\|7\|30]` | 構造化されたネットワークイベント履歴を表示 |
| `export-diagnostics <file.zip>` | IP や秘匿情報を除去した診断アーカイブを出力 |

**アカウント**

| コマンド | 説明 |
| :--- | :--- |
| `status` / `switch <A\|B\|C\|D> [--no-launch]` | 現在スロット表示・Fail-Closed アトミック切替 |
| `snapshot-export <A\|B\|C\|D> <file.csnap>` | `CSNAP001` 暗号化スナップショット出力 *（パスワードは stdin）* |
| `snapshot-import <file.csnap> <A\|B\|C\|D>` | `CSNAP001` 暗号化スナップショット取込 *（パスワードは stdin）* |

**設定**

| コマンド | 説明 |
| :--- | :--- |
| `get-client` / `set-client <mode>` | プロキシクライアント種別の確認・変更（`auto` / `clash-verge` / `flclash` / `clash-nyanpasu` / `mihomo-party` / `v2rayn` / `sing-box` / `wireguard` / `other`） |
| `get-flclash-controller` / `set-flclash-controller <port\|127.0.0.1:port\|auto>` | FlClash ローカルコントローラ設定 |
| `get-clash-folder` / `set-clash-folder <フォルダー\|auto>` | Clash の設定フォルダーの確認・変更。ポータブル版で必要 |
| `tcp-only-enable` / `tcp-only-status` / `tcp-only-disable` | Claude 専用アウトバウンド UDP 遮断の有効化・確認・無効化 |
| `get-check-config` / `set-check-config '<json>'` | 検査設定の取得・更新（`tcpOnlyEnabled`・`disabled`・`webrtcPolicy`・`ipReputation` 等） |

**指定出口の検証**

| コマンド | 説明 |
| :--- | :--- |
| `routing-preview [json]` / `routing-scope` | 指定出口の設定を事前確認、または保護範囲と出口証明の状態を表示 |
| `routing-simulate <current.json> [proposed.json]` / `routing-acceptance <records.json>` | ルーティングルールをオフラインで比較、またはマスク済みの受入記録を検査 |

## 仕組み

アプリとコマンドラインは通常権限で動作します。管理者権限が必要な処理は管理者ヘルパーが担当し、アクセスを制限した名前付きパイプで通信します。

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

<details>
<summary><strong>実装の詳細：保護、アカウント、データ</strong></summary>

| 防御レイヤー | 概要 |
| :--- | :--- |
| **WFP カーネルロック + ファイアウォール緊急停止** | ネイティブ WFP (`fwpuclnt.dll`) の `ALE_AUTH_CONNECT` により TUN インターフェース専用アウトバウンド許可を設定可能（ローカル MCP/プロキシ向けループバック許可は選択式）。有効化時に現行ユーザーの既存 Claude プロセスを終了・確認し、既存接続のバイパスを防止。**TUN 再接続時の WFP 自動再バインド**およびジャンクション重複による `stale` 誤検知修正、高並列ヘルパー名前付きパイプに対応。異常検知時は冪等な `HNetCfg.FwPolicy2` 遮断とプロセスツリー強制終了を連動実行します。 |
| **Claude TCP-only *(独立設定・初期値オフ)*** | 専用グループ `claude-damn.<SID>.TcpOnly` で検出済み Claude EXE/MSIX の全アウトバウンド UDP（全ポート・全インターフェース・全プロファイル）を遮断（プロキシコアは対象外）。有効化・起動復元・修復時に既存セッション終了とルール再読込を検証。有効時にルール欠損・失効・証拠不足があれば起動を阻止し、任意チェックによる格下げ不可。正常終了・アンインストール時は管理ルールのみ清掃し設定を保持します。*（音声・映像等のリアルタイム機能に影響する場合があります。）* |
| **Fail-Closed ロックと安全起動ゲート** | 遮断レベル異常を検知するとロック状態を永続化。Claude の終了、claude-damn の終了や更新、管理者ヘルパーの再起動、5 秒軽量巡回では自動解除されず、ロック中に再起動された Claude も再終了します。「安全起動」ボタン／トレイメニューからは未ロックかつ全必須チェック合格時のみ起動を許可します。 |
| **システムプロキシ / TUN 二重経路検証 & 厳格ゲート** | Windows HTTP プロキシ有効時は、プロキシ経由とプロキシ回避 TUN 直結の双方を並列計測し、国または出口 IP の乖離で遮断。プロキシクライアントや VPN/TUN アダプタがオフラインの場合は即座に外部プローブをスキップし、実 IP の直接露出を防ぎます。 |
| **マルチクライアント対応 & 多段フォールバック** | `auto` / `Clash Verge` / `FlClash` / `Clash Nyanpasu` / `Mihomo Party` / `v2rayN` / `sing-box` / `WireGuard` / `other` に対応し、`198.18.*` Fake-IP TUN と `0.0.0.0/0` ルートを優先認識。IPv4 出口は Cloudflare trace → `ipinfo.io` → `ipwho.is` → `api.ip.sb` の順で確認します。通常モード、独立ゲートウェイ、手動の地域再設定では `ipinfo.io` または `ipwho.is` から出口の IANA タイムゾーンを取得します。公開 IPv4 アドレスと国コードが一致し、Windows が対応している場合だけ同期します。確認できない場合は現在のタイムゾーンを維持します。 |
| **EXE / MSIX 両対応 & 単一インスタンス保護** | `%LOCALAPPDATA%\AnthropicClaude`、`%LOCALAPPDATA%\Programs\Claude`、MSIX `WindowsApps\Claude_` および `Claude-Data\<PFN>` を自動検出。ミューテックス (`Local\claude-damn.SingleInstance`) で多重起動を防ぎ、非同期バックグラウンド巡回・タイムアウト保護・トレイ安全終了を備えます。 |
| **アカウントの切り替え** | 環境チェックに合格したときだけ許可し、遮断ロック中や異常時は拒否します。プロセス間ミューテックス (`Local\claude-damn.AccountOp`)、`.new`/`.previous` ステージング入替、残存復旧、アトミックポインタ確定と自動ロールバックを採用。データは `%LOCALAPPDATA%\claude-damn\accounts` に独立保存されます。 |
| **`.csnap` 暗号化スナップショット** | `claude-switcher` の `CSNAP001` 形式と完全互換：**PBKDF2-HMAC-SHA256** 200,000 回 + **AES-256-CBC** + Encrypt-then-MAC **HMAC-SHA256**。展開時に項目ごとに検証し、Zip-Slip を防ぎます。 |
| **環境修復** | 管理者ヘルパーが実行します。IPv6 バインドの無効化は、リークしている非 VPN NIC のみが対象です。Clash Verge `Script.js` をモード別に修復：プロキシグループを自動検出し、既存の `main` を保持し、再起動後に `/rules` を検証、失敗時は自動ロールバック。旧 `Merge.yaml` も削除します。 |
| **ログと診断パッケージ** | 設定は `%LOCALAPPDATA%\claude-damn\config.json` に保存し、マスク済みログ (`logs\claude-damn.log`) は 512 KiB で自動ローテーションします。構造化されたネットワーク履歴は時刻とイベント種別、遮断時の原因を含み、アドレス、PID、パスは含みません。ローカルの復元用コピー `config.json.previous` は IP レピュテーションの API キーを除去していますが、対象 IP とドメインは残ります。診断パッケージには含まれません。 |

</details>

## 開発

### ソースからビルド

[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) が必要です。Node.js は任意で、`leak-check.js` の構文検証に使います。

```powershell
# 完全ビルド：スクリプトを検証し、ランタイム込みのプログラムを publish\win-x64 に出力（約 180 MB）
.\build.ps1

# ビルドしてインストール（管理者 PowerShell）
.\install.ps1
```

開発時は先に管理者ヘルパーを起動してからアプリを起動します：

```powershell
dotnet run --project src\claude-damn.Helper\claude-damn.Helper.csproj
dotnet run --project src\claude-damn.App\claude-damn.App.csproj
```

### 新バージョンの公開

`claude-damn-vMAJOR.MINOR.PATCH` タグをプッシュすると、[リリースワークフロー](./.github/workflows/claude-damn-release.yml)が Windows x64 の zip と SHA-256 マニフェストを作成します。タグにはメッセージが必要です。リリースノートになり、アプリの更新案内にも表示されます。最初の `## ` 見出しが要約になり、`## 更新方式` の節はリリースページにだけ残ります：

```powershell
git tag -a claude-damn-v1.2.3 --cleanup=verbatim -F notes.md
git push origin claude-damn-v1.2.3
```

公開済みバージョンのリリースノートを変更するには、同じ方法で `release-notes-v1.2.3` タグをプッシュします。パッケージは変更されません。

### ディレクトリ構成

```text
claude-damn/
├── src/
│   ├── claude-damn.App/     # WPF UI・システムトレイ・WebView2 ICE・アプリアイコン
│   ├── claude-damn.Core/    # 24 項目エンジン・WFP/ルート検証・A–D アカウント・CSNAP001・OTA
│   ├── claude-damn.Helper/  # 管理者名前付きパイプサービス (WFP / Firewall COM / 修復)
│   └── claude-damn.Cli/     # コア共有 CLI ツール
├── assets/                  # README 用の紹介動画・プレビュー・グループの QR コード
├── .github/workflows/       # ビルド検証・タグによるリリース・リリースノートの更新
├── build.ps1                # 統合検証・共有ランタイムビルドスクリプト
├── build-ota.ps1            # リリースパッケージの作成スクリプト
├── install.ps1              # 管理者インストーラ / クリーンアンインストーラ
├── install.cmd              # ダブルクリック用インストーラー。引数は install.ps1 と同じ
├── install-gateway.ps1      # ゲートウェイ上流の設定・マネージド版の導入スクリプト
├── prepare-t3-code.ps1      # T3 Code 専用 Claude プログラムの準備スクリプト
├── apply-update.ps1         # SHA-256 検証付き OTA 更新スクリプト (UTF-8 BOM)
├── LICENSE                  # AGPL-3.0 ライセンス全文
└── THIRD_PARTY_NOTICES.md   # サードパーティライセンス表記
```

## 参考プロジェクト・謝辞

- [**YOURSJEYO/claude-switcher**](https://github.com/YOURSJEYO/claude-switcher) — 本プロジェクトの設計参考・上流プロジェクト。Windows CLI インターフェース、`A–D` マルチアカウント隔離スロット、`keep-in-workspace.txt` 共有パス、Clash 固定ルール仕様および `.csnap`（`CSNAP001`）暗号化スナップショット互換形式を参照しています。
- [**MyIPScan/leak-check**](https://github.com/MyIPScan/leak-check)（`@myipscan/leak-check` `1.0.4`, MIT）— 内蔵 WebView2 のブラウザ側 WebRTC ICE 候補収集ロジックに採用しています（詳細は [`THIRD_PARTY_NOTICES.md`](./THIRD_PARTY_NOTICES.md) を参照）。

## ライセンス

© 2026 claude-damn contributors。本プロジェクトは [GNU Affero General Public License v3.0 only（AGPL-3.0-only）](./LICENSE) で提供します。使用、改変、配布が可能です。本プログラムや改変版を配布する場合、または改変版をネットワーク経由で他者に使用させる場合は、同じライセンスで対応するソースコードを提供する必要があります。サードパーティのコンポーネントにはそれぞれのライセンスが適用されます（[`THIRD_PARTY_NOTICES.md`](./THIRD_PARTY_NOTICES.md) を参照）。
