# 課題179／Draft PR #180 通常修正確認レポート

## 対象・判定

- 対象：[課題179](https://github.com/ibis-ssl/Duck/issues/179)、[Draft PR #180](https://github.com/ibis-ssl/Duck/pull/180)。
- リポジトリ：`ibis-ssl/Duck`。既存の作業ブランチ：`task/issue-179-windows-auto-prepare`。
- 基点：PR #176 の `03c1c90985fa73693d75877fd6e366a512486c79`（`task/issue-128-prepare-missing`）。
- 前回の通常修正確認対象：`b8c1293acfd6865488579acf755751fd69e27f76`。
- 技術レビュー対象（`reviewed_implementation_head`）：`e59105ca3ddd942466ab7cd3156f54e6793b1c7a`。修正確認時及び本報告作成前に公開ブランチ先端との一致を確認した。
- レビュー方式：通常レビューの修正確認（同じ通常レビュアーによる継続。実装・レビュー修正は担当していない）。
- 判定：`pass_with_held`。**必須指摘0件。R179-01（High）の残存2点を閉鎖済み**。重大度の再分類なし。
- 検証能力：`local_execution_available`（クラウド上の Linux/.NET SDK 10.0.401 による焦点試験を実行可能）。Windows 実機の能力は未検証。
- 報告方式：`normal_persistence`／`repository_file`。これは通常修正確認の記録であり、独立最終レビュー報告でも報告 attestation でもない。技術判定は上記 SHA に付属する。本報告の単一コミットの SHA と公開状態は、作成・取得後に親へ返す。

本報告は直前の再レビューで残った R179-01 の2点とその直接影響に限定する。以前の通常報告・所見の履歴は上書き・改変しない。本報告作成時点の対象 Git tree に課題179専用の既存報告パスは確認できなかったため、新規報告ファイルとして追加する。対象の前回通常レビュー以降の差分は次の3ファイルであり、報告作成でそれらは変更しない。

- `scripts/prepare-match-inputs.cs`
- `scripts/start-duck-simulation.cs`
- `Tracker/Tracker.Tests/SimulationLauncherTests.cs`

## 許可された要求と先行指摘

課題179の要求並びに `Testing/README.md`、`Testing/duck-development-udp-design.md` の標準試合入口に従う。新規コピーで通常の起動コマンド一つから、固定 Proto・イメージ・必要生成物の点検、必要な取得の承諾、準備、試合起動へ進む。正しいローカル固定入力は再利用する。既存不整合を上書きせず、非承諾や失敗時は試合を開始しない。AutoRef Java agent は必要な直接 `match` のみとし、標準 `--play-match` に含めない。

R179-01 の出所は初回通常レビュー対象 `3bf878020e670a6330fd6473a980318dd94d6bb6` の「不足の一括点検・承諾が成立しない」という High 指摘である。複数の通常修正確認を通じて初期読み取り専用計画、親子間 JSON、固定参照の検査、承諾済み出力先、子の再質問防止、非承認の取得・生成防止を確認してきた。前回 `b8c1293acfd6865488579acf755751fd69e27f76` の残存内容を次に記録する。

| 残存箇所（前回） | 影響 |
| --- | --- |
| `prepare-match-inputs.cs` の参照による重複排除で標準 Crane の生成用・試合用の兼用役割が片方失われる。 | 初回コピーで Crane のみ不足又は全固定イメージ不足の場合、生成用の取得は承諾済みでも試合用未承諾と誤判定し、準備できない。 |
| タグのみ存在し、対応する固定 digest 別名がない場合、子の再検査まで拒否せず初期計画は取得可能と扱う。 | 親の Proto 取得・配置やビルドが先行し、既存の AppHost の固定参照検査契約及び一括点検の方針に反する。 |

## R179-01 の修正確認（同じ技術対象）

| 必須対応 | 実装経路と根拠 | 実際の合成試験 | 判定 |
| --- | --- | --- | --- |
| Crane の両役割を維持し、承諾済みの不足を準備する。 | `scripts/prepare-match-inputs.cs:173–205`：参照単位の `GroupBy` で役割を保持し、同一の platform digest を照合。生成用・試合用の両方の不足一覧に加え、表示する取得対象は一件。子の再検査にも同じ承諾対象が届く。 | 完備、Crane のみ不足、全固定イメージ不足の3状態。`FileBasedApprovalMatrixPreservesCraneRolesAndStopsInvalidPlansBeforeStartup` は Crane の両不足一覧、役割説明付き取得対象一件、全不足時の全試合用参照、固定 Crane の取得回数と生成結果を照合。 | 閉鎖 |
| タグだけが存在して固定別名が欠ける状態を親の準備前に拒否する。 | `scripts/prepare-match-inputs.cs:210–228`：初期計画で固定別名不足を認識してタグの存在時に例外。AppHost の拒否方針と一致。`scripts/start-duck-simulation.cs:58–71`：計画成功後だけ承諾と `ValidateApprovedMatchPreparationAsync` に進み、その成功後に Proto 配置を行う。子でも再検査を継続する。 | 同じ file-based 計画のタグのみ状態は終了コード非0、明示診断、Docker 照会だけ、取得・生成・出力なし。承諾後変化状態では読み取り専用の実子検査が拒否し、先行準備に進まないことを確認。 | 閉鎖 |

最新差分の回帰試験で、明示 linux/amd64 と既定プラットフォームの検査、同一出力先、承諾済み計画の状態変化時の拒否及び既定／選択の Image ID を独立して扱う動作を維持することも確認した。既に閉鎖した R179-02〜R179-10 の以前の通常判定は維持する。新たな独立・全範囲レビューの結論を推定しない。

## クラウドでの独立再実行と副作用の証拠

通常レビュアーがレビュー専用の Linux クラウド上の隔離コピーで、対象 SHA のファイルを使用して実行した。使用 SDK は .NET 10.0.401。Proto の必要2サブモジュールは対象の gitlink と一致する版から読み取り専用で展開し、既存のローカル NuGet 入力を利用した。製品の作業ブランチや他の作業コピーを更新していない。実 Docker の代わりに試験の模擬 CLI を使用する。

```sh
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --configuration Debug \
  -m:1 /nr:false -p:RestoreSources=/workspace/.duck-env/nuget-packages \
  -p:NuGetAudit=false \
  --filter 'FullyQualifiedName~FixedInputPreparationTests|FullyQualifiedName~SimulationLauncherTests'
```

- 終了コード0。**53成功、0失敗、0スキップ（53件、51秒）**。実装報告と一致。
- 実行時の診断ログ（このクラウドの一時パス、リポジトリへの追加・公開はしていない）：`/tmp/duck-rereview8-focused.MGwQ/focused.log`。
- ログの SHA-256：`a7ff71096f949fd898c609d4cb7d8bd841d023cbfa15b4104c00ac45590537ec`。
- `git diff --check b8c1293 e59105c`：成功。既存のビルド／テスト警告はあるが試験失敗はない。

`Tracker/Tracker.Tests/SimulationLauncherTests.cs` の `FileBasedApprovalMatrixPreservesCraneRolesAndStopsInvalidPlansBeforeStartup` は、単なる計画の文字列比較ではなく、実際の file-based アプリ（`dotnet run --file ...`）及び親側で利用される計画受信・引き渡し・検査関数を使い、次の5状態を検査する。

| 状態 | 実際に判定する副作用・結果 |
| --- | --- |
| 固定イメージ完備（補助未準備） | 通常計画・承諾・生成が成功する。取得0件、生成処理あり、helper と照合ファイルあり。 |
| Crane のみ不足 | 両役割を示す承諾対象一件。取得は固定 Crane 一回だけ、生成成功。helper と照合ファイルあり。 |
| 全固定イメージ不足 | 全5試合用固定参照及び生成用 Crane を承諾計画に残す。子では固定 Crane 一回だけを取得して生成を成功させ、他の試合用参照は AppHost の承諾済み準備に残す。 |
| タグのみ存在・固定 digest 別名なし | 初期計画が非0で拒否。イメージ照会のみ。pull、run、出力作成なし。 |
| 承諾後に固定イメージが新たに不足 | 親で利用する読み取り専用再検査が非0で拒否。イメージ照会のみ、pull、run、出力作成なし。親の後続準備への進行判定も失敗する。 |

最後の状態の試験は親の実際の検査関数を呼び、その後続処理の識別に模擬記録を使っている。Windows 上のランチャー全体の実行ではない。製品ソースでもその検査呼び出しが Proto 配置より前であることを照合したことで、試験と実際の呼び出し順序を対応づけた。

## 対象 SHA の自動 CI

[自動 CI 46167541035](https://github.com/ibis-ssl/Duck/actions/runs/46167541035) の `head_sha` は `e59105ca3ddd942466ab7cd3156f54e6793b1c7a`。通常修正確認終了時点は配布検査実行中だったが、本報告作成時に読み取りで再確認し、run が完了・成功したことを確認した。手動実行はしていない。

- 通常テスト（job `141048307066`）：**1,747成功・0失敗・4スキップ（計1,751）**。
- CM4 native 検証、AutoRef agent ビルド、試合用ローカル Docker context の発行、Docker なしの受入構成関連試験：成功。
- Linux 配布出力と AppHost CM4 helper ビルド出力検証：成功。Issue81 runtime bundle アップロード：成功。artifact ID `15271729333`。artifact 名は PR 統合用 SHA を含むため、run の `head_sha` と区別する。
- Linux パケット転送、Linux フルスタック受入：スキップ。実試合の成功とは扱わない。

本報告の追加コミットに対する自動 CI は、上記技術 SHA の CI とは別の証拠である。報告作成時には未作成であるため結果を主張しない。

## 未検証範囲・リスク・次段階

- Windows 実機での標準 Crane の Linux/amd64 ダイジェスト `ce12b180bc689c792178b9c0990038f5f3acab9fd461f914356167cd170d47ac` 内の実コンパイラと helper 生成・照合、通常クローン直後の一コマンド試合起動は**未検証（held）**。直接 `match` の別構成 `40435ed8…` の実測を標準版の証明に転用しない。
- #178 録画 PR との統合互換性、録画・再計算そのものは今回の範囲外。実機、実イメージ取得、Docker 試合、手動 CI は実施していない。
- 現在の通常修正確認には新規必須指摘なし。通常レビューは収束。次段階は親の管理する、必要な報告／追跡作業を含めた候補の確定、別の独立レビュー担当による独立最終レビュー、承認された実機受入と最終 CI の確認である。
- 本報告に伴うリポジトリ差分はこの新規 Markdown ファイルのみとし、製品・設定・テスト・ワークフロー・タスク追跡・既存報告を変更しない。独立報告の予約・作成、マージ、PR 本文やコメントの更新は行わない。
