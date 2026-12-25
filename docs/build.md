# ImeDicSyncをソースからビルドする

Windows 11 x64で.NET 10 SDKとPowerShell 7（`pwsh`）を用意します。ソースコードを取得し、リポジトリのルートで次のコマンドを実行します。発行スクリプトはソースと既定の出力先を自身の場所から解決するので、リポジトリを移動しても同じ手順を使えます。

```powershell
dotnet --version
pwsh -File ./scripts/Publish-ImeSync.ps1
.\out\ImeDicSync-v0.1.0-win-x64-lite\ImeDicSync.Cli.exe help
```

標準の配布物はWindows x64向けの軽量版です。実行するPCには .NET 10 デスクトップランタイム（x64）が必要です。`out/ImeDicSync-v0.1.0-win-x64-lite/` にGUI、CLI、利用手順を発行し、その隣に配布ZIPとSHA-256のファイルを生成します。展開したファイル一式を同じフォルダーに置いて実行してください。

リリースでランタイム同梱版も用意する場合は `-IncludeRuntime` を指定します。成果物名の末尾は `-self-contained` になります。

```powershell
pwsh -File ./scripts/Publish-ImeSync.ps1 -IncludeRuntime
```

既定の出力先がすでにある場合は、`-OutputDirectory` で未作成のフォルダーを指定します。ZIPとSHA-256が不要な場合は `-SkipArchive` を指定します。

```powershell
pwsh -File ./scripts/Publish-ImeSync.ps1 -OutputDirectory ./out/ImeDicSync-check -SkipArchive
```

アプリのバージョンはリポジトリ直下の `Directory.Build.props` の `Version` だけで管理します。GUI・CLI・ウィンドウタイトル・GitHub通信の識別子はこの値を参照します。発行したDLLとPDBには、ビルドしたPCのフォルダーパスを含めません。

## 付属ツールを発行する

付属ツールは本体と別に発行します。`out/ImeDicSync-Extras-v0.1.0-win-x64-lite/` とZIP、SHA-256を作ります。使い方は [extras.md](extras.md) にあります。

```powershell
pwsh -File ./scripts/Publish-Extras.ps1
```

## GitHubブラウザー認証を含める

配布者が GitHub App を登録し、デバイスフローを有効にします。辞書同期用にリポジトリの **Contents** に読み書きを許可します。アプリから新規作成する場合は **Repository creation** の書き込みも許可します。Webhook を使用しない構成が可能です。各利用者はGitHub上でアプリに辞書同期用のリポジトリを許可します。

発行時に、公開情報の Client ID と App スラッグを指定します。GUI と CLI が実行ファイルの横に生成された `ImeDicSync.GitHubApp.json` を読み込みます。

```powershell
pwsh -File ./scripts/Publish-ImeSync.ps1 -GitHubAppClientId 'Iv1.example123' -GitHubAppSlug 'example-imedicsync'
```

手元で試す場合は `IMEDICSYNC_GITHUB_APP_CLIENT_ID` と `IMEDICSYNC_GITHUB_APP_SLUG` でも設定できます。Client secret、秘密鍵、ユーザートークンは配布物に含めないでください。GitHub App の設定なしで発行した場合も、トークンによる手動接続を利用できます。

## 影響範囲に応じた検証

変更に該当する行から始め、変更した操作か直接影響を受けるケースが通った時点で終了します。既存データの形式や呼び出し方法が変わる場合は、その互換性も確認します。

| 変更した機能 | 最初に行う確認 |
| --- | --- |
| 文書・説明文だけ | 記載したパス・コマンド・リンクと差分を照合する。 |
| GUIの表示・画面操作、トレイ・自動起動 | 変更した画面か操作を1台で起動して確認する。 |
| CLIの引数・出力・終了コード | `ImeSyncCliChecks` を実行するか、変更したコマンドを直接確認する。 |
| 辞書の登録・削除・取り込み、PC内の辞書同期 | `LocalSyncChecks` の該当範囲を確認する。変更が純正辞書への書き込みや変換候補への反映に及ぶ場合は、対象のIMEと操作を1台で実測する。 |
| 選択中の文字の登録 | `LocalSyncChecks` で文字の分け方を確認する。取得方法を変えた場合は、テキスト欄・ブラウザー・表計算・ターミナルでショートカットを実測する。 |
| ATOK・Mozc・CorvusSKKとの同期 | `LocalSyncChecks` と `ImeSyncCliChecks` で形式と差分を確認する。いずれも一時フォルダーのファイルを使う。書き込みや再読み込みの方法を変えた場合は、対象のIMEを導入して実測する。 |
| 辞書全体・選択語の単発コピー | `WordCopyChecks` でコピー4方向、品詞・コメントの選択、変更検知時刻の扱いと再試行を確認する。 |
| 同期設定の退避・初期化・復元 | `SettingsRecoveryChecks` で管理ファイルの破損・欠落、復元後の初回同期と辞書の保持を隔離して確認する。 |
| GitHub認証・リポジトリの作成や選択、クラウド接続 | `CloudSyncChecks` の模擬通信か、変更した設定操作を確認する。権限やAPIの挙動が変更点である場合は、該当操作だけを試験用の接続先で確認する。 |
| PC間同期の送受信・自動実行 | `CloudSyncChecks` の送受信を確認する。2台の実機は、自動実行・相手PCへの反映など端末をまたぐ実測が必要な変更に使う。変更が片方向に限られるときはその方向を試す。 |
| 競合の検出・解決・マージ | `CloudMergeChecks` で変更した競合条件を確認する。送受信後の適用経路も変えた場合は `CloudSyncChecks` で確認する。 |
| 同期データの形式・暗号化 | `CloudSyncChecks` の形式情報と暗号化の確認（フォルダー型と模擬GitHub）を実行する。 |
| アンインストール、Google日本語入力の版の許可 | `LocalSyncChecks` の該当範囲を確認する。実際の資格情報や設定フォルダーを消す操作は実行しない。 |
| 付属ツール（`tools/Extras`） | `ExtrasChecks` を実行する。辞書はメモリ上の試験用で、IMEには触れない。 |
| ビルド・配布 | 変更した発行方式でビルドし、ZIPの内容やその方式での起動を確認する。 |
| 公開するファイル・コミット | `pwsh -File ./scripts/Test-PublicTree.ps1 -AllCommits` で公開前の検査を行う。 |

実物のIMEで試すときの注意：

- `IMESYNC_STATE_DIRECTORY` で設定フォルダーを分けても、Microsoft IMEの辞書は分かれない。試験用に作った辞書の単語は既定の辞書にも投影されるため、常駐中のImeDicSyncがあると同期相手へ広がる。先に常駐を終了する。
- パッケージ化されたアプリ（MSIX）の中から起動すると、`%APPDATA%` に新しく作るフォルダーがそのアプリ専用の場所に移される。通常のターミナルから実行する。
- `mozc_server.exe` は直接起動すると終了する。`mozc_tool.exe --mode=config_dialog` を開くと、正規の手順で起動する。

自動検証を1群だけ実行する例です。通常は実機用の `IMESYNC_TEST_GITHUB_*` を設定していないセッションで実行します。

```powershell
dotnet run --project ./tests/LocalSyncChecks -c Release
```

### リリース向けの一括確認

リリースで全機能の回帰をまとめて確認する場合に使います。

```powershell
foreach ($check in 'CloudMergeChecks', 'CloudSyncChecks', 'ExtrasChecks', 'ImeSyncCliChecks', 'LocalSyncChecks', 'SettingsRecoveryChecks', 'WordCopyChecks') {
    dotnet run --project "./tests/$check" -c Release
}
```

GitHubにpushすると、`.github/workflows/ci.yml` が公開前の検査、ビルド、`SettingsRecoveryChecks` を除く自動検証を実行します。`SettingsRecoveryChecks` はインストール済みのMicrosoft IMEを使うため、手元のPCで実行します。リリースの手順は [release.md](release.md) にまとめています。
