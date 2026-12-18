# Duck #187 / PR #193 IFR187-01 通常修正確認

## 1. 対象と判定

- Issue [#187](https://github.com/ibis-ssl/Duck/issues/187)、Draft PR [#193](https://github.com/ibis-ssl/Duck/pull/193)。branch: `docs/issue-187-debughost`、基点 `6cfdd691dd2cd3bbd0a042caf4da173e473313a0`。
- 通常修正確認の最終技術版: `32f16e0bc10cbc438f20ac188821ecaa8eaaba3c`。報告開始時にリモートブランチ先端と PR HEAD が一致することを確認した。
- **判定: 通常修正確認合格。IFR187-01（必須）閉鎖、今回の必須指摘残件0件。** 重要度の変更なし。現行組成における記録成果物、記録情報による参照、旧形式と部品試験、保存済み対応の有無による読み取り、受け入れ条件と試験根拠の記述が整合した。
- R187-01〜07を閉鎖した[既存通常報告](issue-187-normal-fix-verification-20261128174001.md)（報告版 `15e0c7d1c7ec702aa345418865557dc1cc6e9af5`）は保持する。本報告は同じ通常担当による追加の修正確認であり、独立最終レビュー、独立報告、attestation、マージ許可ではない。実装変更は行っていない。実適用モデル、推論強度、親側の dispatch profile は未観測。
- Duck の AGENTS.md、CodexSkill の review-enforcer、design-doc-maintainer、drawio-diagrams、文書検査規約、および work-context-manager / review-worker / report-writer の通常レビュー・通常報告の手順に沿って確認した。報告の保存は normal persistence として、技術版直後に本報告1パスだけを追加する。

## 2. 版別の修正確認

| 対象 SHA | 確認結果 |
| --- | --- |
| `15e0c7d1c7ec702aa345418865557dc1cc6e9af5` | 既存通常報告版。R187-01〜07全件閉鎖の記録を維持。 |
| `d9abace7cb99ed6655274fe8321615488b8536c4` | 指定設計書1件のみ23行追加・19行削除。現行4成果物と旧形式・試験専用 observer、DC-03/04/15 の区別を改善したが、本文内の他の同契約記述に矛盾が残り通常修正確認 fail（必須1件残存）。 |
| `32f16e0bc10cbc438f20ac188821ecaa8eaaba3c` | 直前版から同じ設計書1件のみ45行追加・44行削除。以下の残存箇所と同契約の本文全出現、関連図、実在コード・試験を一括照合。必須1件閉鎖。 |

対象は `Tracker/Design/DebugHost/debug-host-cli-ui-detail-design.md`（以下、対象文書）。既存通常報告版から両修正を含め変更されたのは対象文書だけであり、コード、設定、図、他3設計書、既存報告の差分はない。

## 3. IFR187-01 の全指摘範囲と閉鎖根拠

### 3.1 現行成果物・参照契約と旧形式の境界

初回修正版の113、182–188、212–214、271、320、337–339行では、現行取得と旧形式の図・対応記録が混同され、保存済み対応がない場合を旧形式や対応不可と読む余地が残っていた。最終版の113、122–133、154–168、178–188、208–216、251–273、283–305、311、319–341、351–362行を関連記述も含め照合した。

- 現行 CaptureOn の成果物は、生パケット、記録情報、`diagnostics-samples.jsonl`、追跡受信が有効な場合の `tracker-packet-snapshots.jsonl`。生成された関連ファイルの相対パスと件数は記録情報で参照する。登録された部品が存在するだけで旧成果物を現行組成が自動生成するとはしない。
- 根拠: `Program.cs:80,95–132` の現行登録、`VisionReceiverService.cs:117–120` の記録呼び出し、`VisionPacketCaptureSession.cs:67–94,179–214` の開始・生成条件（IsCreated）・参照・RecordCount、`DiagnosticsSampleHostedService.cs:54–56`、`DiagnosticsSampleCaptureLoop.cs:30–38`、`DiagnosticsSampleLog.cs:342–360`、`TrackerConnectionLibReceiverHostedService.cs:20–41`、`TrackerConnectionLibSnapshotRecorder.cs:16–45`。
- `CaptureFrame`、`CaptureRenderSnapshot`、`CaptureDiagnosticsEntry` の現行ホストからの生成呼び出しは確認できず、定義と試験呼び出しを現行運用根拠にはしない。描画記録を作成し旧診断ファイルを開く observer は `TrackerCoordinatorTestFactory.cs:95–101,144–172` の試験専用。旧形式は現行成果物ではなく履歴上の読取契約として隔離し、旧形式の追加運用手順を設けない。
- MCAP は別系統のホストログで、CaptureOn の記録情報から参照する成果物ではない。CLI の `trackerComparison` は旧診断に依存する読み取りもあり、現行の常時出力とはしない。 `trackerSnapshot` の読み取りと区別する。根拠: `CaptureReplayRunner.cs:148–175`、`TrackerSnapshotReplayReader.cs:106–155`。描画幾何情報の選択も生パケット優先、存在する場合のみ過去描画を補助とする（`Diagnostics.razor.cs:632–638`）。
- 上記の区別が本文全体で維持され、無条件生成・無条件対応を示す残存記述はなくなった。

### 3.2 対応記録あり・なし、選択時点と記録開始

初回修正版の200行はパケット入力だけが記録開始の契機と読めた。最終版200–202行は最初の生パケット・追跡入力または独立した診断標本による開始を明記している。`EnsureStarted` と上記記録呼び出しに一致する。

初回修正版の182–188、212–214、271、320、337–339行の対応記録なしの扱いは、最終版178–188行および関連箇所で次のように一貫した。

- 選択した診断標本の受信時点で既存の対応を優先し、次に過去の対応を探索する。対応記録がない場合は受信時刻索引から選択時点以前の最新受信候補を使い、同時刻なら記録索引の大きいものを優先する。旧診断行単体からの推定ではない。
- 選択時点より未来の候補を用いない。候補がなければ候補なし・比較対象なしとして扱い、現在の記録に対応付けファイルが必須であるとはしない。
- 根拠: `TrackerDiagnosticsComparisonViewStateReader.cs:507–519` の任意の対応索引、662–700、755–797の選択状態・フィールド参照、1485–1547の候補選択。既存の図に示された対応記録有無の分岐とも整合する。

### 3.3 DC-03/04/15：現行組成の試験計画と既存部品試験

対象文書の379–391行、427–430行を確認した。初回修正版428行は対応あり・なしの条件を異なる既存試験に正確に対応させていなかった（未来候補試験には保存済み対応がある）。最終版は次を区別している。

| 条件 | 実在する試験・未実施の試験計画 |
| --- | --- |
| DC-03 相対パスとセッション内成果物 | `CaptureOnSession_MetadataListsRelativePathsUnderOneSessionFolder` は旧成果物も含む部品組み立てによる相対パスの試験。現行ホストが全旧成果物を生成する根拠ではない。現行4成果物の同一セッションフォルダへの生成・参照は実組成の未実施試験計画。 |
| DC-04 独立診断標本・対応の記録 | `VisionPacketCaptureTests.Capture_WhenEnabled_WritesDiagnosticsSampleSidecarMetadataAndRecords` は標本参照・記録件数2を検証。`TrackerSnapshotAlignmentWriter_WritesSeparateSidecarAndMetadata` は直接入力して対応ファイルと記録情報の関係を検証する部品試験。現行ホストの対応ファイル自動生成を示すとはしない。 |
| DC-05 | 生パケットと外部追跡記録の再開に関する別々の既存試験の説明は前回閉鎖範囲から不変。実組成の未実施計画と混同しない。 |
| DC-15 保存済み対応あり | `TrackerDiagnosticsComparisonViewStateTests.cs:201–249` は時間範囲が重ならない場合でも対応によるスナップショットを選べることを確認。 |
| DC-15 保存済み対応なし | 同試験ファイル517–558行は対象時点40msに対し同一役割の0ms・20ms記録のうち20msの識別子3101を選択し、他役割の未来60msを含む入力を検証する。 |
| DC-15 保存済み対応あり・対象役割の未来候補のみ | 同試験ファイル564–605行は対象時点40ms・対象役割60msで `NoCandidateSnapshot` / `CandidateMissing` を確認し、未来候補の流用をしない。対応なし試験ではない。 |
| DC-15 現行組成の記録読戻し | 現行ホストの4成果物・対応ファイルなしの読戻しは未実施の試験計画。部品試験の合格やコード照合を実組成の実施済み証拠にしない。 |

この区別により、初回修正版の残存指摘の全範囲を閉鎖した。

## 4. 図、文書検査、対象外

- 当該文書の既存5図（debughost-overview、debughost-output、diagnostics-list、diagnostics-read、diagnostics-alignment）と本文の責務・成果物・一覧の部分障害・MCAP分離・対応ありとなしの分岐を照合。今回2技術版ではSVGおよび埋め込みモデルは不変。既存通常報告に記録された全10図の原寸・360px実描画、および変更図の原寸・360px再描画・モデル照合の証拠を維持する。今回、図の変更がないため画像の再描画は繰り返していない。**Draw.io実アプリによる再描画・編集往復は未検証**であり合格扱いしない。
- 対象文書の textlint、CSpell、Sudachi は両技術版で個別に検査し、いずれも違反0、終了コード0。差分の新規文書検査違反は0。git diff --check も合格。
- 別の `Tracker/Design/Testing/tracker-comparison-debug-design.md` の同一不変段落（現行44行、基点46行、段落SHA256 `3169691b658909ad4ed88d5b75a2f5f822821dd00208b7e9bc8f64710e3a4c8c`）に CSpell20件、Sudachi38件が既存。基点と同一で新規0だが、全体の文書検査通過を意味しない。**正式例外の承認は未確認・未承認のまま。** 許可語は追加していない。
- 現行4設計文書と10図の範囲、既存通常報告、コード、設定は維持されている。独立予約ファイル、PR本文・コメント、手動CI、実機、マージに手を加えない。

## 5. 自動CIと未検証範囲

- 正確な技術版自動CI: [46174316104](https://github.com/ibis-ssl/Duck/actions/runs/46174316104)、head SHA `32f16e0bc10cbc438f20ac188821ecaa8eaaba3c`、event `pull_request`、status `completed`、conclusion `success`、更新時刻 2026-11-28 18:12:43 UTC。
- test job は success。CM4 transport native build/test、AutoRef game-log activation agent build、dotnet test、desktop acceptance policy without Docker、match recording preservation composition without Docker、Linux application publish output verification、verified Issue81 runtime inputs upload は success。ASPIRE-NET-002 Linux packet flow および ASPIRE full-stack Linux acceptance は skipped。
- 前の修正版の自動CI 46173660200 はその版のレビュー時点で実行中。本技術版の結果と混同しない。それ以前の失敗も既存通常報告の履歴として維持する。
- このCIは上記範囲の成功であり、現行ホスト実組成による4成果物の生成・読戻し試験計画、実機、Draw.io実アプリ編集往復を実施済みとする証拠ではない。今回レビューのための手動CIや試験の再実行は行っていない。
- 本報告自身のコミットSHAおよび自動CIは保存後に親へ報告する。技術版CIと同一扱いしない。

**通常修正確認の最終判定：IFR187-01 閉鎖、必須残件0。** 既存文書検査の正式例外、未実施の実組成試験、実アプリ検証、独立最終レビューの状態は別に扱う。
