# Duck #225 / PR #229 通常レビュー修正・検証報告

## 対象と状態

- 対象: [Issue #225](https://github.com/ibis-ssl/Duck/issues/225)、[PR #229](https://github.com/ibis-ssl/Duck/pull/229)
- ブランチ: `task/issue-225-tracker-observation-region`
- 検証した実装 HEAD: `35ea2c8357350570b9226048d9adc322b4639e4b`（親 `866cf2db215c6f8cfea7495c76742b810eb8dc07`）
- base: `main` / `1288c3d38b47eea93f176c42331dafb97acddcef`
- この報告は通常レビュー修正と検証結果を記録するもので、独立最終レビューの予約・判定・attestationではありません。

## 修正と通常レビュー

通常レビューで必須とされた2点について、`35ea2c8` で対応済みと親から報告されました。実行時設定の clone / resolved-options 比較で `ObservationRegion` を保持し、通常設定JSONと記録・再生メタデータのJSON経路から同プロパティを除外しています。テストでは `TrackerCoordinator` の初期設定・プロファイル切替、値の同一性・変更、JSON出力からの除外、既存JSON入力値の無視を確認したとの報告です。

親の通常再レビュー報告は「必須2件解消、新規指摘なし」です。通常レビューの詳細な記録は親から提示されていないため、レビュアー名、独立性情報、個別 finding ID は補っていません。

## 検証

### 焦点検証（実装コミット記録）

- `.NET SDK 10.0.401` で `dotnet build Tracker/Tracker.Tests/Tracker.Tests.csproj --no-restore` 成功。
- 観測領域・Coordinator・CaptureReplay 設定・runtime MCAP 関連の焦点テストは **21成功** とコミット記録にあります。
- この報告作成中に焦点テストを再実行していません。

### 全体同等検証（この報告作成中に1回実施）

- 実行元: Cloud 個別作業環境、Linux / bash、`/workspace/Duck`。作業枝は開始時点で clean、HEAD は上記 `35ea2c8`。
- SDK: `/workspace/.duck-env/dotnet/dotnet`、実行した版 `10.0.401`。`tools/cloud/toolchain.json` の指定と一致。
- コマンド: `DOTNET_CLI_HOME="$PWD/.codex-dotnet-home" NUGET_PACKAGES="$PWD/.codex-nuget-packages" /workspace/.duck-env/dotnet/dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --no-restore`
- 結果: **1,772成功、3失敗、4スキップ、合計1,779**。テスト工程は完了し、終了コードは失敗。
- 失敗した3件:
  1. `CraneLaunchOverlayTests.StopAndReapForceKillsGroupThatIgnoresTerminate` — `OwnedChildNotReapedException`、所有プロセス群を回収できない。
  2. `CraneLaunchOverlayTests.StopAndReapTerminatesOnlyTheOwnedProcessGroup` — 同じ `OwnedChildNotReapedException`。
  3. `LauncherProcessContractTests.LogWriteFailureTerminatesTheChildAndDescendant` — 終了確認時に期待した `ArgumentException` が発生しない。
- 既知の環境差との比較: 以前の `866cf2db` の全体実行でもこの3件が失敗し、基準 `1288c3d3` の同3件の個別実行でも同じ失敗が再現したと記録されています。今回の結果も一致します。この一致は #225 の変更が原因であることを示しませんが、失敗原因自体は特定していません。指示に従い、テストの除外・コード変更・再試行はしていません。
- 実行ログの警告には依存パッケージの脆弱性アドバイザリと既存の compiler/analyzer 警告が含まれます。今回の作業では依存更新を行っていません。

### 代替SDKコンテナ経路の結果

- 報告だけの HEAD `b53a29bc448e7085ea9517c1668caf0e3e4ceae7` で、`.NET SDK 10.0.401` の一時コンテナを `docker run --init --rm` で起動し、README と同じ全体テストを `--no-restore` で実行しました。NuGet キャッシュは読み取り専用でした。
- 結果は **1,714成功、61失敗、4スキップ、合計1,779**、終了コード1です。Docker CLI/contextがコンテナ内にないこと、root実行でLinux bindアクセス条件に合わないこと、UID差によるGit submoduleのdubious ownership拒否など、実行環境の差による失敗を確認しました。出力を保存した完全なTRXはありません。従って旧3件それぞれの成否はこの実行から確定しません。
- 一時コンテナは `--rm` で終了し、`mcr.microsoft.com/dotnet/sdk:10.0.401` imageとタグも削除しました。この結果は全体試験合格ではありません。

### 回収環境とCIとの差

- Duck の通常手順は README の `dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --no-restore` です。CI workflow も `dotnet test` を runner の Bash step から直接起動し、テスト runner 自体を `tini` で包んでいません。workflow にある `--entrypoint tini` は別の Simulator Docker コンテナの entrypoint です。
- Cloud 環境の PID 1 は `tail -f /dev/null` です。PATH上に `tini` という名前のコマンドはありませんが、ホストの `/usr/local/bin/docker-init` は Tini 0.19.0 で、`-s` による Linux child-subreaper 登録をサポートします。今回、利用者 `agent` / UID 1000、Docker endpoint `unix:///var/run/docker.sock`（rootless daemon 29.9.2）、`/workspace/.duck-env/dotnet/dotnet` / SDK 10.0.401 を読み取り確認し、`docker-init -s -- <dotnet --version>` の起動も確認しました。
- 親から受領した別の定期調査では、同じCloud構成で `/usr/local/bin/docker-init -s -- <README所定のdotnet test>` を通常ユーザー・同じDocker endpoint・SDK 10.0.401で実行し、旧3件が **3/3成功**、孤児プロセス4個が回収されたとの実測があります。本報告作成中にその3件だけを再実行したわけではありません。
- 前回の1,772/3/4実行は通常Cloud shellで、PID 1のsubreaperを介していません。代替SDKコンテナ経路ではTiniをPID 1に置きましたが、Docker CLIや通常ユーザー等の環境条件を満たさず61件失敗しました。実測のあったホスト側 `docker-init -s` 経路ならSDK・利用者・Docker接続を保ったまま孤児を回収できるため、次の候補ではこの経路を使います。

### CI

親から受け取った情報では、仮マージの自動CI run `47873015798` は成功です（[run](https://github.com/ibis-ssl/Duck/actions/runs/47873015798)）。この実行の対象 SHA はこの報告内では独立に読み戻していません。

## 未確認・境界

- この全体テストは子プロセス回収関連3件が失敗したため、ローカルの全体試験合格とは扱いません。
- CI成功は親から受領した証拠として記録し、ローカル3失敗と区別します。FA780、手動CI起動、マージは実施していません。
- FA780 / Windows、GitHub-hosted runner、#217 で使われたという専用回収役の環境では実行していません。CI成功とホスト側3/3・孤児4回収は親から受領した別の証拠として区別します。
- Todo/タスク追跡は親担当のため変更していません。
- 独立最終レビュー前の通常報告として追加しました。独立最終レビューの予約・凍結は行っていません。
