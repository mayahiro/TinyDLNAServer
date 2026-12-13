# TinyDLNAServer

[English](README.md)

TinyDLNAServer は、家庭内 LAN のテレビや UPnP プレーヤーへローカル動画を直接配信する、Windows x64 向けの超軽量・ポータブル DLNA サーバーです。単一の実行ファイルを好きなフォルダに置いてテキスト設定を書くだけで動作し、通知領域（タスクトレイ）に常駐します

## 特徴

- **インストーラー不要の単一バイナリ**: `TinyDLNAServer.exe` を置くだけで動作し、別途 .NET ランタイムをインストールする必要はありません。設定ファイルとログも同じフォルダにまとまります
- **超軽量・省リソース**: メイン画面を持たず通知領域に静かに常駐し、待機中・配信中ともに CPU とメモリの消費を最小限に抑えます
- **無変換ダイレクト配信とシーク対応**: 元の動画ファイルをそのまま HTTP 配信し、バイト範囲指定（`206 Partial Content`）による早送り・巻き戻し・シークに対応します
- **Hyper-V / 複数ネットワーク対応**: 既定の `auto` モードでは、Windows で「プライベート」に設定された有効な IPv4 ネットワークのみを自動選択します。Hyper-V の内部 NAT スイッチを避けつつ、条件を満たす外部仮想スイッチではそのまま動作します
- **第三者ランタイム依存なし**: .NET 10・ASP.NET Core Kestrel・Win32 API のみで構築しています

## できないこと（設計上の割り切り）

- **動画専用・トランスコードなし**: 動画ファイルを無変換で送るため、テレビやプレーヤー側がファイルのコンテナとコーデックに対応している必要があります。音楽・画像の配信には対応していません
- **管理機能なし**: 外部字幕配信、サムネイル生成、メディア管理 DB、Web 管理画面、UPnP イベント購読（GENA）、Windows スタートアップ自動登録は搭載していません
- **特定機種の動作保証なし**: LG webOS などのテレビ実機や一般的な UPnP プレーヤーでの利用を想定して設計していますが、個別のテレビ機種やファームウェアでの動作は保証しません

## かんたん導入（3 ステップ）

### 1. ダウンロードして起動する

1. GitHub の Releases ページから `TinyDLNAServer.exe` をダウンロードします（必要に応じて `SHA256SUMS.txt` でハッシュ値を確認してください）
2. 書き込み可能な任意のフォルダ（例: `C:\Tools\TinyDLNAServer\`）に置き、ダブルクリックで起動します
3. 初回起動時は、同じフォルダに空の共有設定を持つ `config.jsonc` と `logs` フォルダが自動作成され、通知領域にアイコンが表示されます

### 2. 動画フォルダを設定する

1. 通知領域のアイコンを右クリックし、**設定ファイルを開く** を選びます（Windows に `.jsonc` の関連付けがない場合は、自動でメモ帳が開きます）
2. 自動採番された `serverUuid` はそのまま残し、`shares` に公開したい動画フォルダを追記します。パス区切りには `\\` の代わりに `/` も使えます

```jsonc
{
  "friendlyName": "TinyDLNAServer",
  "serverUuid": "ここに自動生成された UUID をそのまま残します",
  "shares": [
    // LAN 内に公開したい動画フォルダを指定します
    { "id": "videos", "name": "Videos", "path": "D:/Videos" }
  ],
  "network": {
    "port": 8200,
    "mode": "auto"
  }
}
```

### 3. 設定を再読み込みしてテレビで再生する

1. `config.jsonc` を保存し、トレイメニューから **設定を再読み込み** を選びます
2. トレイメニュー最上部の状態表示に、待受アドレス・ポート・動画件数が表示されたことを確認します
3. Windows Defender ファイアウォールの確認が出た場合は、**プライベート ネットワークのみ** 許可してください
4. 同じ LAN 内のテレビや DLNA プレーヤーでメディアサーバー一覧を開き、**TinyDLNAServer** を選んで再生します

## セキュリティ上の注意

- **許可したネットワーク上の誰でも共有動画の閲覧・取得ができます**。認証や暗号化はありません
- 信頼できる家庭内 LAN に公開して問題ないフォルダだけを指定し、`TinyDLNAServer.exe` も信頼できる書き込み可能なフォルダに置いてください
- 既定ポートは **UDP 1900**（IPv4 SSDP 検出）と **TCP 8200**（HTTP 配信）です。ルーターでインターネット側へポート開放・転送しないでください
- 同じ配置フォルダからの多重起動は防止されます（1 フォルダにつき 1 インスタンス）

## トレイメニューと状態表示

通知領域のアイコンを右クリックすると以下のメニューが開きます

| 項目 | 動作 |
| --- | --- |
| 状態表示行（最上部） | 現在の状態、待受アドレス、動画件数を表示します |
| **メディアを再スキャン** | 現在読み込んでいる共有フォルダを再走査します |
| **設定を再読み込み** | `config.jsonc` を読み込み直して反映します。記述ミスがある場合は稼働中の設定を維持します |
| **設定ファイルを開く** | 関連付けられたアプリで `config.jsonc` を開きます（関連付けがない場合はメモ帳で開きます） |
| **ログフォルダを開く** | `logs` フォルダをエクスプローラーで開きます（未作成なら作成します） |
| **終了** | 終了通知（`ssdp:byebye`）を送り、配信を停止して終了します |

主な状態表示の意味:

- **稼働中**: 選択されたすべてのネットワークで正常に配信中です
- **一部稼働**: 一時的なバインド失敗のあと、利用可能な一部のネットワークで配信中です
- **自動検出制限あり**: `explicit` で指定したアドレスにループバックまたはマルチキャスト非対応のアダプターが含まれています。HTTP 配信は維持され、そのアドレスではマルチキャスト広告を省略し、UDP 1900 が使える場合のみユニキャスト探索に応答します
- **ネットワーク待機中**: 条件を満たすネットワークがありません（自宅 LAN が Windows 上で「パブリック」になっている場合など）
- **エラー**: 起動または再読み込みに失敗しています。`logs/tinydlnaserver.log` を確認してください

## うまくいかないときは

- **テレビに TinyDLNAServer が表示されない**
  - `auto` モードでは安全のため「パブリック」「ドメイン」「判定不能」のネットワークを除外します。トレイが **ネットワーク待機中** の場合は、Windows の設定で自宅 LAN を「プライベート」に切り替えるか、`config.jsonc` の `network.mode` を `"explicit"` にして LAN の IP / アダプター名を明示指定してください
  - Windows ファイアウォールでプライベートネットワーク上の UDP 1900 と TCP 8200 が許可されているか、ルーターや Wi-Fi でマルチキャスト遮断・プライバシーセパレーター（AP アイソレーション）が有効になっていないか確認してください
  - **ログフォルダを開く** から `tinydlnaserver.log` を開くと、検出された全アダプターと採用・除外の理由が記録されています
- **一覧には出るが再生できない・音が出ない**
  - 無変換配信のため、テレビやプレーヤー側が対応していないコンテナや映像・音声コーデックは再生できません
- **外付け HDD / USB ドライブをつなぎ直した**
  - 設定読み込み時に存在しない共有フォルダはスキップされます。ドライブ接続後に **設定を再読み込み** を選んでください
- **エラー通知が見当たらない**
  - 起動時の致命エラーと多重起動はダイアログで表示します。起動後のエラーはトレイ通知とログで案内するため、Windows で通知をオフにしている場合はトレイの状態表示と `logs/tinydlnaserver.log` を確認してください
- **コンソールで詳しく確認したい**
  - PowerShell やコマンドプロンプトから `TinyDLNAServer.exe --console` で起動すると、その場でログを見ながら動作確認できます（`Ctrl+C` で終了）

## 設定リファレンス（`config.jsonc`）

`config.jsonc` では `//`・`/* */` コメントと末尾カンマが使えます。未知のキー、重複キー、範囲外の値は検証エラーとなり、すでに稼働中であれば元の設定が維持されます

### 基本設定

| キー | 既定値 | 説明 |
| --- | --- | --- |
| `friendlyName` | `"TinyDLNAServer"` | テレビ等に表示されるサーバー名（1-255 文字、XML 有効文字のみ） |
| `serverUuid` | 初回自動生成 UUID v4 | サーバー固有の識別子。省略時はホスト名と配置パスから一定値を生成します |
| `shares` | `[]` | `{ "name", "path", "id"? }` の配列。`name` と解決後 `path` は重複不可。相対パスは実行ファイルのあるフォルダ基準。任意の `id` を省略すると正規化パスのハッシュから決まります（別のフォルダへ使い回さないでください） |

### ネットワーク設定（`network`）

| キー | 既定値 | 説明 |
| --- | --- | --- |
| `network.port` | `8200` | HTTP 配信ポート（`1`-`65535`）。変更すると待受を再起動するため再生が中断されます |
| `network.mode` | `"auto"` | `"auto"` は接続中のプロファイルがすべて **プライベート** で、マルチキャストとゲートウェイを持つ稼働中 IPv4 アダプターのみを自動選択します（条件を満たす Hyper-V 外部スイッチも対象）。`"explicit"` は `bindAddresses` または `interfaces` の指定のみを対象とします |
| `network.bindAddresses` | `[]` | `"explicit"` 時に待受する IPv4 アドレス一覧。**プロファイルとゲートウェイの判定をバイパスします**。ワイルドカード（`0.0.0.0`）、ブロードキャスト、マルチキャスト、リンクローカル（`169.254.0.0/16`）は指定できません |
| `network.interfaces` | `[]` | `"explicit"` 時に待受するアダプター名一覧（例: `["Ethernet", "vEthernet (External)"]`）。**プロファイルとゲートウェイの判定をバイパスします** |
| `network.excludeInterfaces` | `[]` | `"auto"` 時に除外したいアダプター名一覧 |
| `network.allowedCidrs` | `[]` | 各バインド先サブネットに加えて通信を許可する IPv4 CIDR 一覧（多 VLAN 環境向け）。`/0` は指定できません |

### メディア・制限・ログ設定

| キー | 既定値 | 説明 |
| --- | --- | --- |
| `media.watchFileSystem` | `true` | ファイル追加・削除・変更を自動検知して再走査します |
| `media.hideEmptyFolders` | `true` | 対象動画を含まない空サブフォルダを非表示にします |
| `media.followSymlinks` | `false` | `false` 固定です。共有ルート自体はリンク先を許容し、配下のリパースポイントは除外します。走査深度は最大 32 階層です |
| `media.extensions` | `[]` | 空なら全対応拡張子を対象とします。`["mp4", "mkv"]` のように絞り込めます |
| `limits.maxConcurrentConnections` | `64` | 同時 HTTP 接続数上限（`1`-`1024`） |
| `limits.maxConcurrentMediaStreams` | `16` | 同時動画配信数上限（`1`-`256`）。満杯時は HTTP `503` |
| `limits.maxConcurrentBrowseRequests` | `8` | 同時 SOAP `Browse` 上限（`1`-`256`）。待ち行列満杯または時間切れ時は HTTP `503` |
| `logging.level` | `"Information"` | `Debug`、`Information`、`Warning`、`Error` のいずれか。ログにローカル IP やファイルパスが含まれる場合があります |
| `logging.maxFileSizeMb` | `5` | ログローテーションのサイズ閾値（MiB、`1`-`1024`） |
| `logging.maxRetainedFiles` | `3` | 現行ファイルを含めた最大保持ファイル数（`1`-`100`） |

## 対応形式とプロトコル仕様

- **対応拡張子**: `.mp4`, `.m4v`, `.mkv`, `.ts`, `.m2ts`, `.mts`, `.mpg`, `.mpeg`, `.avi`, `.mov`, `.webm`, `.wmv`
- **UPnP / HTTP**: `MediaServer:1`（`ContentDirectory:1`・`ConnectionManager:1`）に対応。デバイス記述・サービス記述・アイコン・動画のすべてで `GET` と `HEAD` に対応します。動画の `transferMode.dlna.org` は既定で `Streaming`、単独指定時のみ `Interactive` または `Background` で応答します（転送制限と優先度は全モード共通）
- **安全な再読み込みとネットワーク変化**: 共有の削除やルート変更時は該当共有の再生中ストリームを即座に中断します。ネットワーク変化時は接続を一度切って公開条件を再判定します。公開範囲を変更したあとに再起動が失敗した場合は、以前の設定へ戻さずトレイを残して安全に停止します

## 開発者向け情報

ビルドには **.NET 10 SDK** が必要です。アプリ本体は ASP.NET Core 共有フレームワークのみを使用し、第三者の実行時パッケージには依存しません

### ビルド・テスト・書式チェック

```sh
dotnet build TinyDLNAServer.slnx -c Release
dotnet test TinyDLNAServer.slnx -c Release
dotnet format whitespace TinyDLNAServer.slnx --no-restore --verify-no-changes
```

テストプロジェクトは MSBuild 経由で独立した試験実行体を起動します（表示される合格件数と終了コードを確認してください）。macOS / Linux ではコンソールモードで動作し、ネットワーク待受には `network.mode: "explicit"` の指定が必要です

### Windows x64 向けバイナリの発行

- **Native AOT 最小 1 バイナリ（C++ デスクトップ開発ツールと Windows SDK を備えた Windows 上で実行）**:

  ```sh
  dotnet publish src/TinyDLNAServer.App -c Release -r win-x64 -p:PublishAot=true -p:OptimizationPreference=Size -o artifacts/native
  ```

- **macOS からのトリミング単一ファイルクロスビルド（ローカル動作確認用）**:

  ```sh
  dotnet publish src/TinyDLNAServer.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishTrimmed=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o artifacts/win-x64
  ```

### CI と自動リリース

- ブランチへの push と Pull Request では [.github/workflows/verify.yml](.github/workflows/verify.yml) が macOS / Linux / Windows でビルド・テスト・書式チェックを行い、Windows では Native AOT 発行と [tests/WindowsSmoke.ps1](tests/WindowsSmoke.ps1) を実行します
- `v*` 形式のバージョンタグ（例: `v1.0.0`、`v0.1.0-rc.1`）を push すると [.github/workflows/release.yml](.github/workflows/release.yml) が起動し、`windows-latest` でビルド・テスト・書式チェック・バージョン埋め込み済み Native AOT 発行・`WindowsSmoke.ps1`・`SHA256SUMS.txt` 生成を行ったうえで、`TinyDLNAServer.exe` と `SHA256SUMS.txt` を添付した **下書き（Draft）の GitHub Release** を自動作成します

### 実機・性能確認の目安

Windows とテレビ実機での確認では、対象アダプターでの検出、フォルダ閲覧、再生、シーク、長時間の一時停止と再開、終了後の一覧からの消去、およびエクスプローラー再起動後のトレイアイコン復帰を確認します。`logging.level` を `"Debug"` にすると、起動時刻、走査ごとのメモリ計測、動画要求 100 件ごとの割り当て量とハンドル数がログに記録されます

## ライセンス

[MIT](LICENSE)
