# GAM (Gmod Addon Manager)

[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-blue.svg)](https://www.gnu.org/licenses/gpl-3.0)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Avalonia UI](https://img.shields.io/badge/Avalonia-11.3.14-purple)](https://avaloniaui.net/)

GAM は Garry's Mod のアドオンを「アセット（プロファイル）」単位で管理する Windows アプリです。
アドオンを用途ごとに整理し、Steam の購読を保ったまま有効・無効を切り替えられます。

![GAM のメイン画面。アセットごとの設定と、各アドオンの GMod での有効・無効が確認できます](docs/images/screenshot.png)

画面上部の **「ツール」** から「構成の保存と比較」と「原因のアドオンを探す」を開けます。
画面例にはサンプルのアドオンとサムネイルを使用しています。

## 特徴

- 複数のアセットを同時に重ねて、遊び方ごとのアドオン構成を整理
- アセット単位の有効・無効・除外（除外はすべての構成に共通）
- Subscribe AssetでSteamの現在の購読全体をON/OFF/すべて除外
- 複数のAssetやAsset Groupを設定上限まで階層化し、サブツリーをまとめて状態変更
- カードの`GMod: 有効/無効`で現在の実状態を示し、通常Assetと食い違う場合は別の有効化元や反映待ちを明示
- 購読日時、名前、容量、Workshop更新日時による並び替え
- 固定System Asset・お気に入り・通常の3帯を保った手動並び替え（AssetとAsset Groupは同じ帯に混在）
- `GMod Disabled Addons`をSubscribe Assetの操作から折りたたみ、表示設定を保持
- サムネイル、タグ、サイズ、メモの表示
- セッション内の変更履歴を最大50件Undo（取り消し）
- アセット画像の設定とトリミング
- 固定アセットごとに「アセット詳細 → 履歴」から以前のメンバー構成を確認・復元（「設定 → 試験機能 → アセットの履歴」で有効化）
- TypeまたはTagを1つ指定し、購読内容に自動追従するSmart Asset
- 単一Asset用`.gam` v3と、複数Asset / 階層Asset Groupを1ファイルで渡せる`.gam` v4（旧v1～v3も読込可能）
- フィルタ/検索で目的のアドオンを素早く探せる
- [撮影前の構成を保存し、以前の状態に戻したりフレンドと比較したりする](#構成の保存と比較)
- [アドオンを一時的に半分ずつ無効にして、不具合の原因を探す](#アドオンの整理と原因調査)

## 状態の仕組み

- 現行リリースは **ソフト無効化のみ** です。
- Garry's Mod の `garrysmod/cfg/addonnomount.txt` を更新して無効化します。
- Custom Assetはそれぞれ有効・無効・除外のいずれか一つです。
- Asset Groupは整理用の階層コンテナです。最大入れ子深度は1～10で設定でき、初期値1ではルートGroup内に子Groupを1段作れます。Groupの状態変更はすべての子孫Assetへ実際に反映され、子孫の状態が異なる場合だけGroupをMixed表示します。
- Group内で新規作成したAssetは、子が一様ならその状態を、空またはMixedならGroupが最後に指定された状態を引き継ぎます。
- Group削除時は、直下のAsset / 子Groupを親コンテナへ戻すか、サブツリーごと削除するかを選べます。どちらも一つのUndo操作です。
- Subscribe AssetのOFFは中立で、有効なCustom Assetは引き続きAddonを有効にできます。「すべて除外」は全購読Addonを強制的にOFFにし、Custom Assetでは上書きできません。
- `GMod Disabled Addons`は初期OFFです。GMod側で無効化されたAddonを記録しますが、ユーザーが同Assetを有効または除外へ変更するまでは最終状態に影響しません。
- 無効なAssetは最終状態に影響せず、除外Assetに含まれるAddonは常にOFFになります。
- 複数の有効Assetは同時に利用できます。どれか一つだけを選ぶプリセット方式ではありません。
- GMod実行中の変更は希望状態だけを保存し、GMod終了後に最新構成を一度だけ適用します。
- GMod側で手動変更した状態は警告なしで読み取り、次にGAMで明示的な操作をしたときにGAMの最新構成を再適用します。
- ジャンクション/ハードリンクによる管理は正式版の操作対象ではありません。
- v1のHard modeを使用していた環境では、v2の通常読込より前に、`.addon-manager` 配下へ移動されていたAddon本体をSteam/GModの標準位置へ自動復旧します。v1が作成したと確認できるジャンクション／ハードリンクだけを取り除き、OFFだったAddonは `addonnomount.txt` へ引き継ぎます。GModが実行中、配置が競合、状態ファイルが不正など、安全に復旧できない場合は上書きせず起動を中止します。復旧はjournalへ記録され、中断後も次回起動で検証しながら再開します。空の管理フォルダーと0 byteのcache残骸はAddonとして復元しません。
- ローカルAddon機能は初期OFFです。「設定 → 試験機能」でオンにした場合だけ読み取り専用で一覧表示でき、GAMは実体を移動・無効化・削除せず、Assetのメンバーにも加えません。

詳しい状態計算と移行規則は [`docs/STATE_MODEL.md`](docs/STATE_MODEL.md) を参照してください。

## 使い方（クイックスタート）

1. 起動して通常Asset、Type / Tag Smart Asset、またはAsset Groupを作成
2. 購読済みAddon一覧から必要なAddonを追加
3. 必要ならAssetをGroupへまとめ、AssetまたはGroupを有効・無効・除外にする
4. 必要に応じてお気に入り、手動順序、メモ、画像、個別アセットの履歴表示を設定

Steamの購読・購読解除はSteamクライアント側で行います。`.gam`はAsset名・状態・Workshop IDまたはSmartルールを受け渡しますが、Steamの購読状態は変更しません。単一Assetはv3、Groupまたは複数選択は階層・混在順序を保つv4 Bundleとして、どちらも同じ`.gam`拡張子で保存します。メモと画像の同梱は別々の全体スイッチで、どちらも初期OFFです。画像を含める場合は各画像を検証・圧縮したPNGへ再処理します。Workshop Collection共有と`.gamdisable`の製品UIは提供しません。AIや外部ツールからファイルを生成する場合は、[`docs/GAM_FILE_FORMAT.md`](docs/GAM_FILE_FORMAT.md) の厳密な形式仕様を参照してください。

## 動作環境
- Windows 10/11 (64-bit)
- Setup/Portable配布物はself-containedのため、.NET Runtimeの別途導入は不要
- 起動前の一時展開を避けるため、配布物は複数ファイル構成です。Portable版はZIPをフォルダーへ展開し、同梱ファイルを保ったまま `GmodAddonManager.UI.exe` を起動してください

## インストール
[GitHub Releases](https://github.com/RiRi-380/GAM/releases/latest) から、次のどちらかをダウンロードしてください。

- **通常は Setup 版**　`GAM-Setup-X.Y.Z.exe` を実行します。更新用の `GAM-Setup.exe` も同じ内容です。片方だけで十分です。
- **インストールせずに使う場合は Portable 版**　`GAM-Portable-X.Y.Z.zip` をすべて展開し、`GmodAddonManager.UI.exe` を起動します。更新通知からは ZIP のダウンロードまで行います。GAM を終了し、展開したファイル一式を手動で入れ替えてください。設定とアセットは `%APPDATA%\GmodAddonManager` に残ります。

実行ファイルには Windows のコード署名がないため、SmartScreen の警告が出ることがあります。ダウンロードしたファイルの SHA-256 は、同じリリースの `SHA256SUMS.txt` と照合できます。`GAM-UpdateManifest-X.Y.Z.json` と `.sig` は v1.0.3～v1.0.5 の更新用です。署名の対象は更新情報で、実行ファイルや ZIP のコード署名には使えません。

### 旧版からの移行とアンインストール
- **Setup版v1から移行する場合:** アンインストールは不要です。GAM内の更新通知から進めても、v2のSetupを直接起動しても、同じGAMとして既存のインストール先へ上書き更新します。旧全ユーザー版では必要なUACが表示され、旧ユーザー単位版では不要な昇格を行いません。`%APPDATA%\GmodAddonManager`、GMod設定、Workshopデータ、Steam購読状態はSetupから削除・移動しません。未登録のPortable／コピーは自動検出できないため、v2移行後に旧v1の実行ファイルを起動しないでください
- Setup版はWindowsの「インストールされているアプリ」からアンインストールできます。アンインストールしても、再導入時に引き継げるよう `%APPDATA%\GmodAddonManager` のAsset構成・設定・ログは保持します
- 旧privateテスター版の公開版への移行経緯は、[v2.0.0のリリースノート](docs/releases/v2.0.0.md)を参照してください。

## 一括変更と切り替えセット

- アセット一覧の「一括変更」でアセットを選ぶと、有効・無効・除外のいずれかにそろえられます。階層グループの状態変更は、配下のアセットとグループの新規子要素の初期状態にも適用されます。
- 設定で一括変更の差分プレビューを有効にすると、確定前に状態が変わるアセット数と、購読中のアドオンの有効・無効が何件変わるかを確認できます。初期値はオフです。グループ操作と「すべて無効」にも適用されます。購読情報を取得できない場合、アドオンの件数は「不明」と表示されます。
- ツールバーの「切り替えセット」で現在の組み合わせに名前を付けて保存できます。呼び出すと、通常アセットと Subscribe の状態（「すべて除外」を含む）を復元します。保存後に増えたアセットはそのまま、削除済みのアセットは読み飛ばします。セット名の変更・削除、適用した状態変更の Undo ができます。GMod 実行中の反映は終了後です。
- 検索で隠れた選択は一覧の件数表示で確認できます。固定アセットまたは Bundle の `.gam` 取り込みプレビューでは、未購読IDを改行区切りでコピーできます。
- 起動時のパス確認で「あとで」を選ぶと、GMod と Workshop の検出先が両方そろった場合はその組を今回だけ使います。フォルダーを参照しただけでは次回の設定は変わりません。

## 構成の保存と比較

いつものアセットの組み合わせを呼び出すには「切り替えセット」を使います。撮影当日の **アドオンごとの有効・無効** を残すには、メイン画面の **ツール → 構成の保存と比較** を開きます。

たとえば、夜のシーンを撮る前に「夜の港・撮影用」と名前を付けて「今の構成を保存」を押します。昼の撮影に切り替えた後でも、この記録を選べば、どの照明や小道具を戻せばよいか分かります。

![昼の撮影用の構成と、保存しておいた夜の港の構成を比べる画面例](docs/images/setup-comparison.png)

記録するのは購読中の各 Workshop ID の有効・無効と、有効なアドオンの取得済み更新日時です。基準は GMod の設定ファイルです。ローカルアドオンとゲーム内での読み込み結果は含みません。

- **前回と比べる**　比較元の記録を選ぶと、未購読、ダウンロード待ち、現在は無効、現在のみ有効、更新日時の違いを絞り込めます。更新日時が分からないものは別に表示します。「アセットとして保存」は当時の有効 ID を新しい無効アセットへコピーします。
- **当時の有効・無効に戻す**　GMod を終了し、「この構成に戻す…」で対象を確認して「自動保存して戻す」を押します。記録時と現在の両方で購読しているものが対象です。後から購読したものは現在の状態を保ち、未購読のものは飛ばします。やり直すには「復元前の自動保存」を選んで同じ手順を使います。
- **未購読 ID をコピーする**　比較画面と復元確認画面のどちらでも、保存時に有効で、今は購読していないアドオンだけをコピーします。
- **フレンドと比べる**　「今の構成をフレンド用に書き出す…」で比較用の `.gamset` を作り、相手に渡します。比較元にどの記録を選んでいても、共有するのは現在 GMod で有効な Workshop ID と取得済みの更新日時だけです。「フレンドの構成と比較…」で開いても、アセット、購読、GMod 設定は変わりません。

![復元の確認画面。2件を有効、2件を無効にする例](docs/images/setup-restore.png)

復元後もアセットや Smart ルールはそのままです。次にアセットの状態やメンバーを変更すると GAM の設定が再び反映されます。個別アセットの履歴や切り替えセットも引き続き使えます。**Workshop 本体の旧版は復元できません。**

## アドオンの整理と原因調査

一覧の **未整理のみ** で、固定のユーザーアセットに入っていない購読アドオンを探せます。Smart とシステムアセットだけに所属するものも含みます。詳細には GMod の状態と GAM の判定理由が表示され、所属アセットの行からそのアセットへ移動できます。

### 同じ操作で不具合が繰り返し起きるとき

1. GMod を終了し、**ツール → 原因のアドオンを探す → 半分を無効にして開始** を選びます。現在有効でインストール済みのアドオンの半分を一時的に無効にします。
2. GMod を自分で起動し、アドオンの設定を変えずに、同じ操作で不具合が起きるか確認します。
3. GMod を終了して「不具合が起きた」か「起きなかった」を選びます。迷ったら回答せずにもう一度試せます。候補が絞れるまで繰り返します。

![有効な12件のうち6件を一時的に無効にし、確認結果を選ぶ画面例](docs/images/find-problem-addon.png)

途中でやめるときは「元に戻して終了」を選びます。複数のアドオンの組み合わせが原因の場合は、残った候補だけで原因を断定できません。

**中断した場合**　次の起動時に同じ GMod の設定で復旧を試みます。自動で復旧できない場合は、GMod の終了・フォルダー・設定ファイルを確認してください。確認画面には、調査で一時的に無効にした可能性があるアドオンの ID と、取得できた名前が表示されます。「IDを一括コピー」で一覧の ID を控えられます。

![中断した調査の復旧画面。6件のアドオンと3つの選択肢](docs/images/addon-recovery.png)

- **元に戻して終了**　調査で一時的に無効にしたアドオンを再び有効にします。
- **復旧を保留して閉じる**　迷ったときに選びます。復旧記録を残し、編集を一時停止します。
- **現状を維持… → 復元せずに終了**　手動変更と一時的な無効化をどちらも残します。復旧記録を退避するため、この画面からは元に戻せなくなります。次にアセットを変更すると GAM の設定が反映されます。

## 設定

歯車から開きます。「一般」では表示言語や一括変更の確認方法を選べます。「試験機能」では個別アセットの履歴やローカルアドオンの表示を有効にできます。フォルダーの変更やログは「メンテナンス」、現在のバージョンと更新の確認は「アップデート」にあります。

![設定の一般ページ。左側でページを選び、右側で表示や操作を変更する](docs/images/settings-general.png)

## データ保存場所

不具合を問い合わせるときは、**設定 → メンテナンス → 問い合わせ用の診断レポート → 作成…** から内容を確認し、テキストに保存できます。バージョン・OS、アセットや反映保留の件数、状態ファイルの読み取り結果、最近のエラー分類が含まれます。アセット名・メモ・アドオンID・個人のパス・認証情報・ログ本文は含めず、自動送信もしません。購読情報は前回取得時のもので、ゲーム内での読み込み成功を保証する診断ではありません。

- GAM構成: `%APPDATA%\GmodAddonManager\config.json`
- 構成の履歴と復元前の自動保存は `%APPDATA%\GmodAddonManager\environment-history\` にあります。記録は履歴画面で個別に削除できます。
- UI設定: `%APPDATA%\GmodAddonManager\settings.json`
- サムネイルキャッシュ: `%APPDATA%\GmodAddonManager\icons\`
- ログ: `%APPDATA%\GmodAddonManager\logs\`
- 更新チェック記録: `%APPDATA%\GmodAddonManager\last_update_check.txt`
- v1 Hard-layout復旧journal: `%APPDATA%\GmodAddonManager\legacy-hard-layout-recovery.json`

## 更新チェック
- GitHub Releases を参照して更新を検出します（デフォルトは `RiRi-380/GAM`）。
- Setup版は検証済みのSetupを起動して更新します。Portable版はPortable ZIPだけを取得し、エクスプローラーで選択表示します。Portable版は自動で別のSetup版をインストールしないため、GAMを終了してZIPを展開し、現在のPortableフォルダーを手動で置き換えてください。
- 公開Releaseはそのまま参照できます。非公開Releaseには読取権限のあるGitHub tokenが必要です。更新元リポジトリとtokenは環境変数で変更できます。
- 詳細は [`docs/UPDATE_CHECK.md`](docs/UPDATE_CHECK.md) を参照してください。

## 注意事項

- アドオンの購読管理は Steam クライアントで行います。
- Steamのダウンロードが完了していないAddonは、完了後にGAMを更新してください。
- 「購読日時」はSteam上の正確な購読時刻ではなく、GAMが新規購読として初めて確認した時刻です。初回起動時に既に購読済みだったAddonは日時不明になります。
- Steam管理下に残る空フォルダーはGAMの一覧には表示せず、GAMから物理削除しません。
- Steamworks DLL (`steam_api64.dll`, `steam_appid.txt`) は同梱しません。

### 外部入力の技術的安全上限

共有ファイルやAddonメタデータによる過大なメモリ・CPU使用を防ぐため、通常利用より十分大きい技術的上限を設けています。これは「32 MiBまで」といった製品上の共有容量制限ではありません。

- Single Asset `.gam`: ファイル64 MiB、Workshop ID 5,000,000件まで
- Bundle `.gam`: archive全体640 MiB、ZIP central directory 8 MiB、展開後manifest 64 MiB、Asset/Group各100,000件、topology参照1,000,000件、全membership合計5,000,000 IDまで
- Bundle画像: 4,096枚、1枚あたり入力4 MiB、入力画像合計512 MiB、正規化後画像合計512 MiBまで。各画像には寸法・pixel数・デコードサイズの上限もあります
- `addon.json`: 1 MiB、JSON深度32、tag 1,024件、type/tag値は各512 UTF-16コード単位まで
- GMAメタデータ走査: entry 100,000件、entry path 4,096 bytes、全解析fallbackを通じたpath metadata合計16 MiB、header文字列4,096 bytes、内包 `addon.json` 1 MiBまで

上限を超える `.gam` はインポートを拒否し、上限を超える・不正なAddon分類メタデータは分類情報として採用しません。`.gam` の正確な制約は [`docs/GAM_FILE_FORMAT.md`](docs/GAM_FILE_FORMAT.md) を参照してください。

## 開発
開発・ソースからのビルドには、`global.json`に対応する.NET 10 SDKが必要です。

```powershell
dotnet restore
dotnet build src/GmodAddonManager.UI/GmodAddonManager.UI.csproj -c Debug
dotnet test
dotnet run --project src/GmodAddonManager.UI/GmodAddonManager.UI.csproj
```

## ビルド（リリース用）
```powershell
./build-release.ps1 -Version vX.Y.Z
```

## 構成
```
GAM/
  src/GmodAddonManager.Core/   # Core logic
  src/GmodAddonManager.UI/     # Avalonia UI
  installer/                   # Inno Setup
  scripts/                     # Release helpers
  docs/                        # Docs
```

## ライセンス
GNU General Public License v3.0 - see [LICENSE](LICENSE). 製品名と著作権表示は [NOTICE](NOTICE) を参照してください。

## コントリビュート
Issue / Pull Request を歓迎します。
