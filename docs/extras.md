# ImeDicSync 付属ツール

`ImeDicSync.Extras.exe` は、辞書に入れる語の収集、表計算ソフトでの編集、内容の点検、スマートフォン用の変換を行うコマンドです。本体とは別の配布物で、使わなくても本体の動作は変わりません。

辞書の読み書きは `ImeDicSync.Cli.exe` を通して行います。通信はせず、既存のファイルを上書きしません。

## 準備

`ImeDicSync.Cli.exe` のあるフォルダーを環境変数で指定し、PowerShell 7（`pwsh`）で実行します。コマンドごとに `--cli <フォルダー>` を付ける方法も使えます。

```powershell
$env:IMEDICSYNC_CLI = 'C:\Tools\ImeDicSync'
.\ImeDicSync.Extras.exe help
```

以降の `$id` には、`ImeDicSync.Cli.exe dictionaries` で表示される辞書IDを入れます。

## 文書から用語を集める

```powershell
.\ImeDicSync.Extras.exe collect .\仕様書 --out .\候補.csv
```

`.txt`、`.md`、`.csv`、`.tsv`、`.docx`、`.xlsx`、`.pptx` を調べ、2回以上出てくる未登録の語を、出現数の多い順に最大200件保存します。`--min-count` と `--max` で変更できます。フォルダーを指定すると下の階層も調べます。

対象は、3文字以上続く漢字・カタカナと、大文字を含む英字の名前です。Windowsが1語として知っている漢字の語は除きます。よみはWindowsの機能による推定なので、必ず見直してください。英字の名前はよみが空になります。

CSVのよみを直し、不要な行を消してから、次の手順で取り込みます。

## CSVで編集する

```powershell
.\ImeDicSync.Extras.exe csv export $id .\words.csv
.\ImeDicSync.Extras.exe csv import .\words.csv $id
# 件数と取り込めない行を確認し、表示された確認値を付けて実行すると登録します。
.\ImeDicSync.Extras.exe csv import .\words.csv $id --confirm <確認値>
```

- 1行目に列名が必要です。`よみ` と `単語` は必須、`品詞` と `コメント` は省略できます。品詞が空の行は `名詞` になります。ほかの列は無視します。
- 取り込みは追加だけです。よみ・単語・品詞が同じ語は登録済みとして残し、CSVから消した行の語も削除しません。
- 品詞は取り込み先のIMEの名前で書きます。もう一方のIMEから書き出したCSVを取り込むときは `--parts-from microsoft` または `--parts-from google` を付けます。
- 文字コードはUTF-8、UTF-16、Shift_JISを読み取れます。書き出しはBOM付きUTF-8です。
- `0120` や `1-2` のような語は、CSVをExcelで直接開くと数値や日付に変わります。Excelの「データ」→「テキストまたはCSVから」で、文字列として読み込んでください。

## 辞書を点検する

```powershell
.\ImeDicSync.Extras.exe check
.\ImeDicSync.Extras.exe check $id --out .\点検結果.csv
```

辞書は変更しません。次の語を表示します。

| 種類 | 内容 |
| --- | --- |
| 機密の可能性 | アクセストークン、パスワード、メールアドレス、電話番号、長い番号らしい語。PC間同期中の辞書では「注意」、それ以外は「参考」とし、単語は先頭2文字だけを表示します |
| よみ | よみに漢字やカタカナがあり、入力しても候補に出ない可能性がある |
| 空白 | よみや単語の前後に空白がある |
| 短いよみ | よみがひらがな1文字 |
| 品詞違いの重複・表記ゆれ・辞書間の重複 | 整理の候補 |

形から判断するため、すべての機密情報を見つけられるわけではありません。

## スマートフォンとMacで使う

```powershell
.\ImeDicSync.Extras.exe phone export $id gboard .\gboard.zip
.\ImeDicSync.Extras.exe phone export $id mac .\words.plist
```

- **Android（Gboard）**：ZIPを端末に送り、Gboardの設定の「単語リスト」→「単語リスト」で言語を選び、メニューの「インポート」で読み込みます。
- **Mac・iPhone・iPad**：Macの「システム設定」→「キーボード」→「ユーザ辞書」を開き、`words.plist` をドラッグします。iCloud Driveが有効なら、同じApple AccountのiPhoneとiPadにも反映されます。

品詞とコメントは出力できません。変換は一度きりで、以後の変更は同期しません。ファイルは暗号化されないため、送り方に注意してください。
