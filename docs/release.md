# リリースの手順

## 版番号

- アプリの版は `Directory.Build.props` の `Version` だけで管理します。GUI・CLI・ウィンドウタイトル・配布物の名前はこの値を使います。
- 最初の公開版は `v0.1.0` です。版番号は、利用者に配布する内容が変わるときに上げます。
- `dev/vX.Y.Z-req.md` と `dev/vX.Y.Z-imp.md` の番号は作業単位の番号で、アプリの版とは連動しません。
- 同期データの形式の版（同期先の `imesync/format.json`）は、アプリの版とは別に管理します。古い版のアプリが読めない形に変えるときだけ上げます。

## 配布物

標準の配布物は .NET 10 デスクトップランタイムを含まない軽量版ZIPです。GitHub Releases に次の2つを添付します。

- `ImeDicSync-vX.Y.Z-win-x64-lite.zip`
- `ImeDicSync-vX.Y.Z-win-x64-lite.zip.sha256`

実行ファイルにはコード署名がありません。初回起動時のSmartScreenの警告と、SHA-256による照合の手順はREADMEに記載しています。

## 手順

1. 自動検証をすべて実行します（[ビルド手順](build.md#リリース向けの一括確認)）。`SettingsRecoveryChecks` はMicrosoft IMEを使うため、手元のPCで実行します。
2. 公開前の検査を実行し、問題が0件であることを確認します。

   ```powershell
   pwsh -File ./scripts/Test-PublicTree.ps1 -AllCommits
   ```

3. 軽量版を発行します。

   ```powershell
   pwsh -File ./scripts/Publish-ImeSync.ps1
   ```

4. ZIPを別のフォルダーに展開し、GUIとCLI（`ImeDicSync.Cli.exe help`）が起動すること、`LICENSE` が含まれることを確認します。
5. `vX.Y.Z` のタグを付けてGitHub Releasesを作成し、ZIPとSHA-256のファイルを添付します。リリースノートには利用者に影響する変更と、同期データの形式を変えた場合はその旨を書きます。

## CI

`.github/workflows/ci.yml` が、pushとプルリクエストのたびに公開前の検査、GUIとCLIのビルド、オフラインの自動検証を実行します。実機のIMEを使う検証はCIでは行いません。
