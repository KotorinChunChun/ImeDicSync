# ImeDicSyncのCLI

## UX改善で追加したコマンド

- `words search <文字列>` は両IMEの辞書を検索し、辞書IDと単語IDを表示します。
- `words batch <辞書ID> <単語ID,...> --delete` または `--pos <品詞>` で一括変更を確認し、表示された確認値を `--confirm` で指定します。
- `dictionaries move <元辞書ID> <先辞書ID>` はコピー先での保存を読み戻してから元の語を削除します。
- `sync include-held <辞書ID> <相手辞書ID>` は開始時に除外した既存語の同期を確認します。確定時は `--confirm` を指定します。
- `cloud pause` でPC間同期を一時停止します。`cloud resume` は停止中の変更を送らずに再開します。`--include-changes` では、停止中の送信予定（`sending`）、このPCに残る差分（`keptLocally`）、停止前の送信待ち（`queuedBeforePause`）を確認できます。表示された確認値を `--confirm` で指定すると、停止中の送信予定も同期します。
- `backups cleanup <残す単語編集の世代数>` は辞書ごとの整理候補を表示します。表示された確認値を `--confirm` で指定すると、確認した単語編集の世代を整理します。一括取り込み、辞書削除、同期先変更、コピー前の世代は保持します。
- `cloud device-id` でこのPCの同期用識別子を確認します。`cloud device-name <PC識別子> --name <表示名>` はローカル表示名を設定します。`--name` を省くと表示名を解除します。
- `preferences show` と `preferences set` で一般設定を操作できます。指定できる設定は `help` を参照してください。起動中のGUIには次回起動時に反映されます。
- `external list` でATOK・Mozc・CorvusSKKの検出状況、接続、ATOKと受け渡すファイルの場所を表示します。`external connect <IME> <辞書ID>` は反映する語数を表示し、表示された確認値を `--confirm` で指定すると接続します。Mozcでは `--target` で相手の辞書名、`--allow-version` で書き込みを許可する版を指定します。`external sync <IME>` は差分を反映し、保留中の削除は `--deletions delete`（辞書からも削除）か `--deletions return`（IMEへ戻す）で処理します。ATOKがファイルを取り込んだ後は `external done atok` で記録します。

ZIPを展開したフォルダーでPowerShell 7（`pwsh`）を開き、`ImeDicSync.Cli.exe` を実行します。ヘルプ以外の応答はJSONです。終了コードは成功が `0`、処理エラーが `1`、引数の書式エラーが `2` です。

旧版をスクリプトから呼び出していた場合は、呼び出し先を `ImeDicSync.Cli.exe` に更新します。設定や接続に使う環境変数名は `IMESYNC_` で始まります。

```powershell
.\ImeDicSync.Cli.exe help
.\ImeDicSync.Cli.exe status
.\ImeDicSync.Cli.exe dictionaries
.\ImeDicSync.Cli.exe parts microsoft
.\ImeDicSync.Cli.exe parts google
```

辞書IDは `dictionaries`、品詞コードは `parts` に表示されます。以降の `$microsoftId`、`$googleId`、`$pos` は、対象の辞書IDと品詞コードを代入したPowerShell変数です。各IMEで使える品詞コードを選んでください。

## IME辞書の読み取りを診断する

```powershell
.\ImeDicSync.Cli.exe diagnostics microsoft
.\ImeDicSync.Cli.exe diagnostics google
```

読み取りに失敗した場合も、診断が取得できれば終了コードは `0` です。JSONの `result.outcome` に読み取り結果が入ります。Microsoft IMEでは `issues` に失敗した段階とHRESULT、Google日本語入力では `reason` に失敗理由が入ります。辞書の変更や同期を行わず、辞書名、登録単語、パス、認証情報を出力しません。

よみや表記が空の登録項目を残したまま一覧から除いた場合、`result.outcome` は `partial` になり、`result.excludedEntryCount` に件数が入ります。`dictionaries google` では辞書ごとの件数を確認できます。

## 辞書を追加する

`dictionaries create` は既定で両IMEに辞書を作って同期します。片方だけに作成するには `--single` を指定します。

```powershell
.\ImeDicSync.Cli.exe dictionaries create google '同期メモ'
.\ImeDicSync.Cli.exe dictionaries create microsoft 'PC用メモ' --single
.\ImeDicSync.Cli.exe dictionaries path $microsoftId
$preview = .\ImeDicSync.Cli.exe dictionaries copy-dic .\original.dic 'コピー辞書' --google $googleId | ConvertFrom-Json
$preview.result.preview
.\ImeDicSync.Cli.exe dictionaries copy-dic .\original.dic 'コピー辞書' --google $googleId --confirm $preview.result.confirmation
```

`dictionaries path` が返したパスは、Microsoft IME辞書ツールの「ファイル」→「開く」で指定できます。`copy-dic` はMicrosoft IME側に独立したコピーを作ります。同期先を指定する場合は未同期のGoogle辞書を選び、反映件数を確認してから適用します。既存語も初回同期する場合は `--include-existing` を付けます。

### 辞書の単語をコピーする

`dictionaries copy` はグループを作らず、指定した辞書に1回だけ単語をコピーします。Microsoft IME内、Google日本語入力内、両IMEの間で使えます。`--words` を省略すると辞書全体が対象です。選択語だけなら `words list` の `copyId` をカンマで区切って指定します。

```powershell
# 辞書全体のプレビュー
$p = (.\ImeDicSync.Cli.exe dictionaries copy $microsoftId $googleId | ConvertFrom-Json).result
$p

# 選択語だけのプレビュー。先に words list で対象を確認します。
$rows = (.\ImeDicSync.Cli.exe words list $microsoftId --search '試験' | ConvertFrom-Json).result.words
$rows | Select-Object reading, surface, partOfSpeech, comment, copyId
$ids = $rows.copyId -join ','
$p = (.\ImeDicSync.Cli.exe dictionaries copy $microsoftId $googleId --words $ids | ConvertFrom-Json).result
$p.conflicts | ConvertTo-Json -Depth 8
```

`conflicts` の各差分には、読み・単語、各候補の品詞・コメント・属性、変更を検知した日時が入ります。`fromSource` が真の候補はコピー元、偽の候補はコピー先の内容です。`skipped` にはコピー対象から外した語と理由を表示します。確定時はプレビューと同じ辞書・単語の指定を使います。

```powershell
# 選択語をコピーする例。差分がなければ --keep は不要です。
.\ImeDicSync.Cli.exe dictionaries copy $microsoftId $googleId --words $ids --confirm $p.confirmation

# 差分がある場合は、全差分に対して残す候補を1件ずつ指定します。
.\ImeDicSync.Cli.exe dictionaries copy $microsoftId $googleId --words $ids --confirm $p.confirmation --keep '差分ID1=候補ID1,差分ID2=候補ID2'
```

### 書き出しテキストを取り込む

書き出し元IME、ファイル、取り込み先IMEの順に指定します。既存辞書には `--into $microsoftId`、新規辞書には `--name '取り込み辞書'` を使用します。新規作成時は `--sync` で相手側にも作成できます。

```powershell
$preview = .\ImeDicSync.Cli.exe dictionaries import google .\words.txt microsoft --into $microsoftId | ConvertFrom-Json
$preview.result.preview
.\ImeDicSync.Cli.exe dictionaries import google .\words.txt microsoft --into $microsoftId --confirm $preview.result.confirmation
```

プレビューには追加・重複・取込不能の件数と、対象行・理由が含まれます。内容を確認したら同じ引数に `--confirm` を加えます。

### 辞書を削除する

```powershell
$preview = .\ImeDicSync.Cli.exe dictionaries delete $googleId --only | ConvertFrom-Json
$preview.result.targets
.\ImeDicSync.Cli.exe dictionaries delete $googleId --only --confirm $preview.result.confirmation
```

プレビューのIME、辞書名、登録済みの単語数、未確認の変更件数（`pendingChangeCount`）を確認してから適用します。削除対象だけに未確認の編集がある場合、登録済みの語は辞書バックアップに、未確認の編集は `%LOCALAPPDATA%\ImeSync\DictionaryBackups\PendingEdits` に別々に保存します。アプリで作成した辞書のほか、Googleの辞書とWindowsに未登録の追加Microsoft IME辞書を削除できます。未登録の追加Microsoft IME辞書は元ファイルと同じ場所に `.bak` を残します。同時に作成した同期相手も削除する場合は両コマンドから `--only` を外します。同期解除には `sync remove` を使います。

### 単語を編集する

```powershell
.\ImeDicSync.Cli.exe words list $microsoftId --search 'よみ'
.\ImeDicSync.Cli.exe words add $microsoftId 'そくていめも' '測定メモ' $pos
.\ImeDicSync.Cli.exe words edit $microsoftId 'そくていめも' '測定メモ' $pos --surface '測定記録'
.\ImeDicSync.Cli.exe words delete $microsoftId 'そくていめも' '測定記録' $pos
.\ImeDicSync.Cli.exe tool open microsoft
.\ImeDicSync.Cli.exe tool open google
```

## このPCで同期する

```powershell
.\ImeDicSync.Cli.exe sync list
.\ImeDicSync.Cli.exe sync preview $googleId $microsoftId --include-existing
.\ImeDicSync.Cli.exe sync set $googleId $microsoftId --include-existing
.\ImeDicSync.Cli.exe sync --local
```

`--include-existing` を付けると、登録済みの単語も初回同期します。同期を解除するには `sync remove <起点の辞書ID> <現在の相手の辞書ID>` を実行します。両辞書と単語は残ります。従来の `sync remove <Google辞書ID>` も使用できます。

### 相手のIMEにある同名辞書と同期する

    .\ImeDicSync.Cli.exe sync same-name-preview $sourceId --include-existing
    .\ImeDicSync.Cli.exe sync same-name $sourceId --include-existing

`$sourceId` にはMicrosoft IMEまたはGoogle日本語入力の辞書IDを指定します。相手側に同名の辞書が1件あれば使用し、なければ同期の確定時に作成します。プレビューの `createsPeer` は新規作成の有無、`peer` は既存の相手のID、`preview.toMicrosoft` と `preview.toGoogle` は反映件数です。

現在の別名の同期先を同名辞書に切り替える場合は、両コマンドに `--replace <現在の相手の辞書ID>` を追加します。以前の相手と登録語は残ります。別の辞書と同期中の相手には切り替えられません。

### 名前を指定して相手のIMEに同期辞書を作る

    .\ImeDicSync.Cli.exe sync new-peer-preview $sourceId '業務用語' --include-existing
    .\ImeDicSync.Cli.exe sync new-peer $sourceId '業務用語' --include-existing

Microsoft IMEから実行するとGoogle辞書を、Google日本語入力から実行するとMicrosoft IME追加辞書を作成します。現在の相手から新規の辞書に切り替えるには、両コマンドに `--replace <現在の相手の辞書ID>` を追加します。プレビューの `previous` で切り替え元を確認できます。旧辞書と登録語は保持されます。

### 同期先の変更、競合、送付先

どちらのIMEからでも `sync candidates <起点の辞書ID>` で、新しい同期先として選べる未同期の辞書を確認できます。`sync select-preview <起点の辞書ID> <相手の辞書ID>` で反映件数を確認し、同じ引数で `sync select` を実行します。現在の相手を変更する場合は両方に `--replace <現在の相手の辞書ID>`、既存語も同期する場合は `--include-existing` を加えます。

既定のMicrosoft IME辞書からGoogle側に作る場合は `sync new-google-preview <辞書名>` で確認してから `sync new-google <辞書名>` を実行します。Microsoft側の同期先を入れ替える場合は `sync replace-preview <現在のGoogle辞書ID> <新しいGoogle辞書ID> <Microsoft辞書ID>` で確認し、同じ引数で `sync replace` を実行します。どちらも必要に応じて `--include-existing` を指定します。

```powershell
.\ImeDicSync.Cli.exe sync conflicts
.\ImeDicSync.Cli.exe sync resolve $conflictId google
.\ImeDicSync.Cli.exe sync pending
.\ImeDicSync.Cli.exe sync route $pendingWordId $googleId
.\ImeDicSync.Cli.exe sync default $microsoftId $googleId
```

`sync conflicts` に両案が表示されます。削除案は `null` です。`sync resolve` の最後には採用するIMEを指定します。`sync pending` に表示された語の送付先を `sync route` で決めます。`sync default` にGoogle辞書IDを省略すると、そのMicrosoft辞書の既定の送付先を解除します。

## PC間同期を設定する

GitHubでは、同期用の非公開リポジトリと有効なアクセストークンを用意します。次の例ではトークンを画面に表示せず読み取り、標準入力から渡します。`my-account/ime-dictionaries` と `main` は自分のリポジトリとブランチで置き換えてください。

```powershell
Read-Host 'GitHubアクセストークン' -MaskInput |
    .\ImeDicSync.Cli.exe cloud connect github 'my-account/ime-dictionaries' --branch main --token-stdin
```

OneDriveまたはGoogle Driveを使う場合は、同期されるフォルダーのパスを `$syncFolder` に入れて、利用するサービスのコマンドを実行します。

```powershell
.\ImeDicSync.Cli.exe cloud connect onedrive $syncFolder
.\ImeDicSync.Cli.exe cloud connect google-drive $syncFolder
```

GitHub App が設定されている場合は、ブラウザーで認証してから新規作成または既存リポジトリの選択ができます。

```powershell
.\ImeDicSync.Cli.exe cloud github login
# 作成する場合。名前を省略すると ImeDictionary になります。
.\ImeDicSync.Cli.exe cloud github create
.\ImeDicSync.Cli.exe cloud github create '別のリポジトリ名'
# 既存の非公開リポジトリを使用する場合。
.\ImeDicSync.Cli.exe cloud github repositories
.\ImeDicSync.Cli.exe cloud github select 'my-account/ImeDictionary'
```

`login` はブラウザーのURLとコードを標準エラーに表示します。`create` と `select` はリポジトリの既定ブランチに接続します。既存リポジトリが一覧にない場合は、`cloud github install-url` で表示したGitHubの画面で対象を許可してから一覧を取得します。アプリの同期設定画面でも同じ操作ができます。

各PCで対象の辞書を同じ同期名に登録します。登録済みの単語を初回に送る場合は、`cloud link` に `--include-existing` を付けます。

```powershell
.\ImeDicSync.Cli.exe cloud link $microsoftId '同期メモ'
.\ImeDicSync.Cli.exe cloud status
.\ImeDicSync.Cli.exe sync
```

`cloud connections` で保存した接続IDを確認できます。`cloud activate <接続ID>` で特定の接続を使い、`cloud stop` でPC間同期を停止します。同期対象から外すには `cloud unlink <辞書ID>` を使います。

### 同期データを暗号化する

暗号化は任意です。辞書を同期する前の、空のリポジトリまたはフォルダーを接続先にしたときに有効にできます。パスフレーズは画面に表示せず、標準入力から1行で渡します。

```powershell
.\ImeDicSync.Cli.exe cloud encryption
Read-Host 'パスフレーズ（8文字以上）' -MaskInput | .\ImeDicSync.Cli.exe cloud encryption enable
```

ほかのPCでは同じ接続先に接続し、同じパスフレーズを入力します。入力するまで、そのPCでは同期を止めます。

```powershell
Read-Host 'パスフレーズ' -MaskInput | .\ImeDicSync.Cli.exe cloud encryption unlock
```

パスフレーズから作った鍵は各PCのWindows資格情報に保存し、パスフレーズ自体は保存しません。パスフレーズを忘れると同期先のデータは復元できません。同期名のハッシュ（フォルダー名）、ファイルの数・サイズ・更新時刻は暗号化されません。

同期先の `imesync/format.json` には同期データの形式の版を記録します。このアプリより新しい版で作られた同期先では同期を止め、アプリの更新を案内します。

競合がある場合は `cloud conflicts --show-words` で単語と各案を確認します。このコマンドには辞書の内容が表示されます。採用する案の版IDを選び、`cloud resolve <同期名> <単語ID> <版ID>` と `sync` を実行します。

## 同期辞書に参加する

```powershell
.\ImeDicSync.Cli.exe cloud join list
$plan = .\ImeDicSync.Cli.exe cloud join preview '同期メモ' --into $microsoftId | ConvertFrom-Json
$plan.result
.\ImeDicSync.Cli.exe cloud join apply '同期メモ' --into $microsoftId --confirm $plan.result.fingerprint
```

別の辞書を作るには `--into` の代わりに `--ime google --name '同期メモ'` を使います。既存辞書の語も送信する場合は、プレビューと確定の両方に `--include-existing` を加えます。受信先の辞書や同期先の内容が変わったときは再プレビューしてください。

## 単語の同期状況を確認する

```powershell
.\ImeDicSync.Cli.exe cloud word-status $microsoftId 'きょうゆう' '同期' 100
```

`stages` にこのPC（`local`）、同期先（`cloud`）、相手PC（`peer`）が表示されます。`confirmedAt` が付くIMEの結果は辞書から読み戻した状態です。削除済みの語も、以前のよみ・単語・品詞で照会できます。

Microsoft IMEの辞書を指定すると、変換に使うユーザー辞書への登録状態（`candidate`）も表示します。

| `status` | 意味 |
| --- | --- |
| `candidate-registered` | 変換候補に反映するため、アプリが変換用のユーザー辞書に登録済み |
| `candidate-pending` / `candidate-pending-removal` | 反映の記録はあるが、辞書への登録・削除をまだ確認していない |
| `candidate-native` | アプリの反映とは別に、変換用のユーザー辞書に元からある |
| `candidate-absent` | 変換用のユーザー辞書に登録されていない |

候補に出るかどうかと順位はIMEの学習で変わるため、実際の候補は変換して確認してください。

## Google日本語入力の版を許可する

書き込みを確認していない版のGoogle日本語入力では、Google辞書への書き込みを止めます。インストールされている版を確認し、その版に限って書き込みを許可できます。Google日本語入力が更新されると、再び書き込みを止めます。

```powershell
.\ImeDicSync.Cli.exe google version
$preview = .\ImeDicSync.Cli.exe google approve-version | ConvertFrom-Json
$preview.result
.\ImeDicSync.Cli.exe google approve-version --confirm $preview.result.confirm
```

## 世代バックアップ、保留、書き出し

```powershell
.\ImeDicSync.Cli.exe backups list $microsoftId
.\ImeDicSync.Cli.exe backups diff $generationId $microsoftId
.\ImeDicSync.Cli.exe backups restore $generationId $microsoftId $differenceId
.\ImeDicSync.Cli.exe dictionaries hold
.\ImeDicSync.Cli.exe dictionaries hold $googleId --open-tool google
.\ImeDicSync.Cli.exe dictionaries hold $googleId --recheck
$export = .\ImeDicSync.Cli.exe dictionaries export $microsoftId google .\words.txt | ConvertFrom-Json
$export.result
.\ImeDicSync.Cli.exe dictionaries export $microsoftId google .\words.txt --confirm $export.result.confirmation
```

復元する差分IDは複数指定できます。保留の再確認は純正ツールで修正を保存してから行います。書き出し先は `microsoft` または `google` を選べます。プレビュー時にファイルは作られず、確定時には既存ファイルを保持します。

## 常駐と自動起動

```powershell
.\ImeDicSync.exe --tray
.\ImeDicSync.Cli.exe startup status
.\ImeDicSync.Cli.exe startup enable
.\ImeDicSync.Cli.exe startup disable
```

管理用セットアップで導入した場合、`startup enable` と `startup disable` は本体と共通の直接起動予約を使います。本体経由の設定は本体で変更します。ZIP 版は旧登録の状態確認と自分の登録解除だけが可能です。`--startup` は `--tray` と同様に画面を開きません。動作中のImeDicSyncを終了するには、タスクトレイで右クリックして「終了」を選びます。

## 同期設定の修復

このPCの同期設定と接続先を保存し、保存日時・件数とIDを確認します。

```powershell
$saved = .\ImeDicSync.Cli.exe repair backup | ConvertFrom-Json
$saved.result.backup
$list = .\ImeDicSync.Cli.exe repair list | ConvertFrom-Json
$list.result.backups
```

管理データを初期化すると、両IMEの登録語を保持したままPC内同期とPC間同期が停止します。確認値を付けたコマンドを実行した時点で、管理ファイルを退避して初期化します。以前の世代へ直接戻したい場合は、次の復元手順に進めます。

```powershell
$preview = .\ImeDicSync.Cli.exe repair reset | ConvertFrom-Json
$preview.result
.\ImeDicSync.Cli.exe repair reset --confirm $preview.result.confirmation
```

`repair list` に表示された設定バックアップのIDを選びます。以下は上記の `repair backup` で保存した世代に戻す例です。

```powershell
$id = $saved.result.backup.id
$preview = .\ImeDicSync.Cli.exe repair restore $id | ConvertFrom-Json
$preview.result
.\ImeDicSync.Cli.exe repair restore $id --confirm $preview.result.confirmation
```

初期化・復元の結果の `archiveDirectory` に、直前の管理ファイルの退避先が表示されます。確認中に状態が変わった場合は、プレビューを取り直します。辞書の単語を個別に戻す場合は `backups diff` と `backups restore` を使います。

## アンインストールする

ImeDicSyncを使わなくなったときは、先にトレイからImeDicSyncを終了します。次のコマンドで、削除する項目と残す項目を確認してから削除します。

```powershell
$plan = .\ImeDicSync.Cli.exe uninstall | ConvertFrom-Json
$plan.result
.\ImeDicSync.Cli.exe uninstall --confirm $plan.result.confirm
```

管理版ではこの操作を使用できません。ZIP 版で削除するのは、Windowsサインイン時の自動起動の登録、Windows資格情報マネージャーの `ImeSync:` で始まる項目（GitHubの認証情報と暗号化の鍵）、`%LOCALAPPDATA%\ImeSync` と `%LOCALAPPDATA%\ImeSync-recovery` です。両IMEの辞書と単語、変換候補に反映済みの語、同期先のデータは削除しません。最後に `ImeDicSync.exe` のあるフォルダーを手動で削除します。

アプリで作成したMicrosoft IME辞書は設定フォルダーにあるため、残っている間は削除しません。「辞書を書き出す」で保存するか、辞書を削除してから実行してください。トレイの「設定」→「アンインストールの準備…」でも同じ操作ができます。
