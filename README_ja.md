# TinyDLNAServer

[English](README.md)

TinyDLNAServer は信頼できる LAN で動画フォルダを共有する Windows 常駐アプリです。通知領域から操作でき、UPnP プレーヤーでのサーバー検出、フォルダ閲覧、HTTP のバイト範囲指定によるシークに対応します。元のファイルをそのまま送るため、プレーヤーが動画のコンテナとコーデックに対応している必要があります

配布対象は Windows x64 用のポータブル実行ファイルです。主な検証対象は LG webOS で、個別のテレビ機種との互換性は未確認です

## 共有を始める

1. 書き込み可能なフォルダに `TinyDLNAServer.exe` を置いて起動します。通知領域のアイコンを右クリックすると日本語メニューが開きます。初回起動時には実行ファイルの隣に、新しい UUID を持つ共有ゼロの `config.jsonc` が作成されます
2. **設定ファイルを開く** を選ぶか、UTF-8 対応のエディタでファイルを開きます。メニューでは関連付けられたアプリを使い、Windows が `.jsonc` の関連付けなしと報告した場合はメモ帳での起動を試みます。生成された `serverUuid` はそのままにし、許可範囲内の全端末に公開したいフォルダを指定して、空の `shares` 配列を置き換えます

   ```json
   [
     { "id": "videos", "name": "Videos", "path": "D:/Videos" }
   ]
   ```

3. 保存して **設定を再読み込み** を選びます。トレイの状態表示で待受アドレスと動画件数を確認します。同じネットワークのテレビからメディアサーバーの一覧を開き、**TinyDLNAServer** を選びます
4. Windows ファイアウォールの確認が表示されたら、信頼できるプライベートネットワークだけで許可します。既定では検出に IPv4 SSDP の UDP 1900、配信に TCP 8200 を使用します。端末間でマルチキャストが通ることを確認してください。これらのポートをインターネットへ転送しないでください

**許可範囲内の誰でも共有動画を閲覧、取得できます**。認証と暗号化はありません。共有対象は信頼できる利用者だけが変更できるフォルダに限定し、実行ファイルも信頼できる書き込み可能な場所に置いてください。同じ配置フォルダでの起動は 1 つを想定しています

## 設定

生成されたファイルにはコメントと末尾カンマを使用できます。未知のキーや不正な値は検証エラーになります。検証に失敗すると稼働中の設定を維持するため、再読み込み後はトレイとログを確認してください

| 設定 | 動作 |
| --- | --- |
| `friendlyName`、`serverUuid` | 表示名と機器識別子です。UUID を省略するとホストと配置パスから識別子を決めます |
| `shares` | 各項目の `name` と `path` は必須で、それぞれ重複できません。相対パスは実行ファイルのフォルダが起点です。任意の一意な `id` は省略時に正規化したパスのハッシュから決まります。同じ共有の ID は維持し、別の共有への使い回しは避けてください |
| `network.mode` | `auto` は稼働中のプライベート IPv4 接続のうち、マルチキャストに対応しゲートウェイを持つものを選びます。条件を満たす Hyper-V 外部スイッチも対象です。切断済みの接続は判定から外し、接続中のものがすべてプライベートの場合だけ選びます。パブリック、ドメイン、判定不能の接続があれば、そのアダプターを除外します。自動選択から外すアダプター名は `excludeInterfaces` に指定します |
| `network.bindAddresses`、`network.interfaces` | `explicit` ではどちらかの一覧で稼働中のローカル IPv4 を選びます。**プロファイルとゲートウェイの判定を省略します**。ワイルドカード、マルチキャスト、リンクローカルは指定できません |
| `network.allowedCidrs` | HTTP と SSDP の既定の同一サブネット制限に IPv4 ネットワークを追加します。別サブネットにアクセスを許可する場合だけ指定してください。/0 は指定できません |
| `network.port` | HTTP ポートは 1-65535 です。変更すると再生を中断します |
| `media` | `watchFileSystem` と `hideEmptyFolders` の既定は true です。`followSymlinks` は false 固定です。共有ルート自体はリンク先を使用でき、配下のリパースポイントは除外します。走査は深さ 32 までです |
| `media.extensions` | 空の場合は全対応拡張子を対象とします。`["mp4", "mkv"]` などの指定で対象を絞れます |
| `limits` | `maxConcurrentConnections` の既定は 64 (1-1024)、`maxConcurrentMediaStreams` は 16、`maxConcurrentBrowseRequests` は 8 (各 1-256) です。配信枠が満杯の場合と Browse の待ち行列が満杯または時間切れの場合は HTTP 503 を返します |
| `logging` | `level` は Debug、Information (既定)、Warning、Error から選びます。`maxFileSizeMb` の既定は 5 (1-1024 MiB)、`maxRetainedFiles` は 3 (現行を含む 1-100) です。ログにネットワークアドレスやファイルパスが含まれる場合があります |

対応拡張子は MP4、M4V、MKV、TS、M2TS、MTS、MPG、MPEG、AVI、MOV、WebM、WMV です。トランスコード、外部字幕配信、UPnP イベント購読 (GENA) はありません。イベントが必要なクライアントでは一覧の開き直しが必要な場合や利用できない場合があります

デバイス記述、サービス記述、アイコンは `GET` と `HEAD` に対応します。動画の応答は既定で `Streaming` です。`transferMode.dlna.org` に `Interactive` または `Background` を単独で指定すると、そのモードで応答します。転送の制限と優先度は全モードで共通です

## 操作とトラブルシューティング

- **メディアを再スキャン** で現在の共有を再走査します。設定読み込み時に存在しない共有は除外されるため、ドライブ再接続後は設定を再読み込みしてください
- **ログフォルダを開く** で `logs` を開きます。フォルダがなければ作成します。`tinydlnaserver.log` でアダプターの選択理由、ポート競合、走査件数を確認できます。**ネットワーク待機中** は対象の接続がない状態です。ネットワーク変更時は接続を中断し、公開条件を再判定します
- **自動検出制限あり** は、明示したアドレスにループバックかマルチキャスト非対応のアダプターが含まれる状態です。そのアドレスでは HTTP を維持し、マルチキャストによる検出を省略します。UDP が利用できればユニキャストの探索には応答します。他の対応アダプターでは広告を続けます
- 起動時の致命エラーと多重起動はダイアログで案内します。起動後に Windows の通知が表示されない場合は、トレイの状態とログを確認してください
- 共有を削除した場合やルートを変更した場合はその共有の再生を中断します。公開範囲の変更後に再起動が失敗すると、トレイを残してサーバーを停止します。設定を修正して再読み込みしてください
- **終了** でサーバーを停止します。診断用の `TinyDLNAServer.exe --console` はコンソールで動作し、Ctrl+C で終了します。スタートアップには登録しません

## ビルドと確認

.NET 10 SDK を使用します。アプリは ASP.NET Core 共有フレームワークを使用し、第三者の実行時パッケージへの依存はありません。発行時に SDK の対象環境用パックとトリミング用パックが必要な場合があります

```sh
dotnet build TinyDLNAServer.slnx -c Release
dotnet test TinyDLNAServer.slnx -c Release
dotnet format whitespace TinyDLNAServer.slnx --no-restore --verify-no-changes
```

テストプロジェクトは MSBuild 経由で独立した試験実行体を起動します。表示される合格件数と終了コードを確認してください。試験には一時ファイルとループバック HTTP を使います。ループバックの UDP 1900 を確保できる場合は、競合を起こした状態でサーバーの起動を確認します。開発用の macOS と Linux ではコンソールで動作し、通信には明示的なバインド指定が必要です

Windows x64 用の Native AOT ビルドは、C++ デスクトップビルドツールと Windows SDK を備えた Windows で行います

```sh
dotnet publish src/TinyDLNAServer.App -c Release -r win-x64 -p:PublishAot=true -p:OptimizationPreference=Size -o artifacts/native
```

macOS から Windows 向け単一ファイルの発行を確認する場合はトリミング版を使います

```sh
dotnet publish src/TinyDLNAServer.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishTrimmed=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o artifacts/win-x64
```

実機では対象アダプターでの検出、閲覧、再生、シーク、長時間の一時停止と再開、終了後の一覧からの消去を確認します。Windows では Explorer 再起動後のアイコン復帰も確認します。Debug ログで起動時刻、走査ごとのメモリ、動画要求 100 件ごとの割り当て量とハンドル数を記録します。動画 1,000 件、10,000 件、100,000 件で別々に起動し、同じ 4K 動画でシークを繰り返して比較します。ワーキングセットのピーク値はプロセス起動からの累計期間が対象です

## ライセンス

[MIT](LICENSE)
