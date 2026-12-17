# Duck #203 / PR #246 — 初回照合タイムアウト回帰の追加報告

## 対象

- 対象PR: [#246](https://github.com/ibis-ssl/Duck/pull/246)、既存の draft
- 作業開始時の公開HEAD: `af9acad97b2909e5815999b646223c1f7326a24e`
- PRの取り込み先: `main`。作業再開時に取得した `origin/main` は `b65c8f012c659c6949e669fa8176b79479853a1a`。作業ブランチへの取り込みは行っていない。
- ブランチ: `codex/issue-203-official-placement-only`
- 前報告: [issue-203-verification-report-20261213142140.md](issue-203-verification-report-20261213142140.md)
- 報告範囲: 通常の検証・修正追補。独立最終レビュー報告ではない。

## D203-IFR-01

初回の正式配置を示すUDP/APIの一致を観測していても、その直後の制御API再照合がタイムアウトすると、従来は初回配置の情報が保持されなかった。後続の有効なPLACEMENT_FAILEDと反対担当へのDIRECTが同じアウト・同じ目標で確認されても、交代の送信候補として扱われないことを常設テストで再現した。

修正では、正式配置を示すUDP/APIペアの検証と、送信試行・重複抑止を分けた。初回配置のGC、アウト、担当、指令番号、時刻、チーム名、得点、目標をペア確認後に観測記録へ保存し、制御状態の再照合がタイムアウトしても残す。送信を開始する直前に初回または交代の送信試行を個別に消費するため、同じ交代の再観測や結果不明の送信を再送しない。

送信候補は従来どおり最新のUDP/API・制御状態を再照合する。交代には、記録済みの同一アウト・同一目標・同一GCに属する元担当の配置失敗、反対担当への新しい公式指令、鮮度と同一試合の一致が必要。別GC、別アウト、変更目標、古い指令は拒否する。#247の固定送信先・送信診断経路、#204、独立レビュー用の予約・報告ファイルには変更を加えていない。

## 回帰結果

| 段階 | 結果 | 内容 |
|---|---:|---|
| 修正前・追加した初回タイムアウトケース | 0/2 | 黄→青、青→黄とも、初回タイムアウト後に交代送信が発生せず失敗。従来ケース4件は成功。 |
| 修正後・配置交代回帰 | 6/6 | 従来4件と初回照合タイムアウト2方向。タイムアウト経路では初回送信なし、正当な交代で1回送信、同じ交代の再観測では追加送信なし。 |
| 初回修正時・通常配置境界との併用 | 39/39 | `WindowsOfficialPlacementHandoffTests` と `StandardWindowsOutPlacementSendsOnlyOneBallToTheOfficialPosition` の限定実行。別GC、別アウト、変更目標、古い指令の拒否もタイムアウト後の交代候補で確認。 |
| 出力値の初期化を調整した直後 | 23/39 | 前任の実行結果。継続APIの座標を未確定の出力値（0）と比べていたため、指定位置が原点以外の正当な送信まで拒否した。 |
| 比較対象を修正した後 | 39/39 | UDPとAPIで一致した観測座標（observedX、observedY）と継続APIの座標を比較。交代後に元担当の古い通知が再到着しても送信しないことも両方向で確認。 |
| 関連試験 | 324/324 | 配置・Windows試合処理・MCAP記録。上記39件を含む。失敗・スキップとも0件。 |

対象試験の実行コマンドは `dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --filter 'FullyQualifiedName~WindowsOfficialPlacementHandoffTests|FullyQualifiedName~StandardWindowsOutPlacementSendsOnlyOneBallToTheOfficialPosition' --no-restore -p:DuckHostRuntimeProfile=true`。関連試験では同じビルドを使用し、フィルターを `FullyQualifiedName~Placement|FullyQualifiedName~WindowsDevelopmentMatchTests|FullyQualifiedName~WindowsMatchMcapArchiveTests` に変更した。クラウドの Linux、.NET SDK 10.0.401 で実行。CIの手動起動は行っていない。

## 未確認事項・範囲

FA780は操作していない。実機での配置到達、Game Controllerの配置成功、時計再開、通常尺完走は未確認。試験結果はこの特定の送信前再照合タイムアウトに対する回帰であり、試合の現場受入を意味しない。

この追補は通常報告の改訂版として追加し、独立最終レビューの報告・予約ファイルは変更していない。PRはdraftのまま。main、手動CI、FA780、共有中継は操作していない。

## 2026-12-15 の追補：手動配置の復旧を含む main との統合

main `4cfa130`（#271）を取り込んだ `48df8df` で再検証した。公式配置の担当交代と、Game Controller が STOP 中に要求する手動配置は別々に判定する。審判パケットの受信時刻と指令番号の有無、#247 の固定送信先、#271 の手動配置の重複防止は変更しない。

- UDP と管理 API の応答を使い、同じ場外で青の公式配置、青の失敗後の黄の公式配置、手動配置の順に進めた。手動指令を再観測しても、ボールだけの送信と送信記録は各1件。追加テスト `SendsEachOfficialAssignmentAndThenManualRecoveryOnce` は対照の main では黄が送られず2件で失敗し、統合版では3件で合格した。
- Windows / .NET SDK 10.0.405 / `DuckHostRuntimeProfile=true` で、通常の公式配置・担当交代・手動配置の65件がすべて合格。
- 広い関連試験は370件中367件が合格。残る3件は同じ Windows 上の main でも同じ理由で失敗。Linux 専用の転送 CLI を起動する1件と、一時 Git 領域の回収・ファイル書き換えを調べるランチャー試験2件。これら3件を除いた再実行は367件すべて合格。

試験記録は試験端末の `artifacts/pr246-main-4cfa130-integration/` の `focused.trx`、`related.trx`、`baseline.trx`、`related-applicable.trx`。Docker を使った試走は行っていないため、実際の配置成功、時計再開、試合完走は未確認。マージ前に独立レビューと正式試走を残す。
## 2026-12-15 の再レビュー対応：ダブルタッチ

固定版 Game Controller 3.20.3 は、最初の配置失敗で[配置担当を反対チームに交代](https://github.com/RoboCup-SSL/ssl-game-controller/blob/8050f232c3130323bbd91d1d3d56e9553506c8e4/internal/app/engine/process_continue_next_action.go#L368-L383)する。一方で[直接フリーキックの再開先も変える](https://github.com/RoboCup-SSL/ssl-game-controller/blob/8050f232c3130323bbd91d1d3d56e9553506c8e4/internal/app/statemachine/change_gameevent.go#L189-L197)のは Div A で[場外の履歴](https://github.com/RoboCup-SSL/ssl-game-controller/blob/8050f232c3130323bbd91d1d3d56e9553506c8e4/internal/app/statemachine/change_gameevent.go#L553-L566)がある場合に限る。今回、すでに配置の対象だったダブルタッチについて、場外の履歴がなければ元の再開先を確認するようにした。場外の経路、UDP/API の再照合、受信時刻、#271 の手動配置は変更していない。

過去ログではなく固定版の動作を再現した入力で確認。黄のダブルタッチ→青が配置・青が再開→青が失敗→黄が配置・青が再開とした。修正前 `2c8f5a7` は黄の送信が欠落し、逆に再開先まで黄にした不正な入力を受理した。修正後、正当な指令だけを一度送り、異なる再開先・UDP/API の不一致・古い失敗を拒否した。場外の履歴がある場合は既存どおり再開先の交代を求める。

Windows / .NET SDK 10.0.405 の関連試験は390件合格。上記7ケースと、従来の手動配置25ケースを含む。前節で main にもあると確認した Windows の3件は除いた。試験端末の `artifacts/pr246-double-touch/red.trx` と `green.trx` に記録した。正式試走、その他の反則の追加対応は範囲外。