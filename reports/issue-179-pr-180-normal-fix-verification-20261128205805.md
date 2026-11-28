# 課題179／Draft PR #180 通常修正確認レポート

## 対象・判定

- 対象：[課題179](https://github.com/ibis-ssl/Duck/issues/179)、[Draft PR #180](https://github.com/ibis-ssl/Duck/pull/180)。
- リポジトリ：`ibis-ssl/Duck`。
- ブランチ：`task/issue-179-windows-auto-prepare`。
- PR base：`task/issue-128-prepare-missing`、`03c1c90985fa73693d75877fd6e366a512486c79`。
- 通常修正確認の技術対象（`reviewed_implementation_head`）：`a69c20cd451cb3f08f289373c0161808b6c4ae02`。確認時点で公開ブランチ先端及び PR head と一致。
- 今回の技術差分：`98f2389ce39c9c8de3a942fc37fcfa705474284b..a69c20cd451cb3f08f289373c0161808b6c4ae02`。
- 報告種別：通常レビュー修正確認。独立最終レビュー報告、報告 attestation、マージ判定ではない。
- 判定：**必須指摘 IFR179-01〜IFR179-05 の残件0件**。重大度の再分類なし。
- 未実施の受入確認は「未検証範囲」に明記する。必須指摘の閉鎖と、Windows 実機・標準 Crane 実生成・フル CI の未実施を混同しない。

本報告は技術対象 `a69c20c` の通常修正確認を記録する。後続の報告専用コミットは技術判定対象を変更せず、独立報告の予約・内容にも触れない。

## 確認範囲

確認したのは、通常レビューで残っていた IFR179-01 の標準入口プロセス境界と、IFR179-01〜05 の必須対応の最終状態である。今回は報告のみを追加し、製品コード、テスト、workflow、関連外文書、タスク追跡を変更しない。

## 必須指摘の修正確認

| 指摘 | 確認内容 | 根拠・状態 |
| --- | --- | --- |
| IFR179-01 | 標準入口では、Docker identity の初回照会、承認後の再照会、AppHost 引き渡し前の再照会で、検索と同じ `WorkingDirectory`、`PATH`、`PATHEXT`、`NoDefaultCurrentDirectoryInExePath` を子プロセスへ渡す。実際の Docker 照会はこれらを受ける `CaptureAsync(exe, args, cwd, env)` 経路を通り、同じ環境オーバーレイを AppHost にも渡す。直接入口の既存確認経路は変更なし。 | `scripts/start-duck-simulation.cs` の `dockerProcessEnvironment` と全 identity 再確認呼び出し。`Tracker/Tracker.Tests/SimulationLauncherTests.cs` の `DcpIdentityChecksPassTheResolvedProcessContextToEveryCapture` は、初回・承認後・引き渡し前の計9照会を無害な capture double で検査し、実行ファイル、作業場所、PATH、PATHEXT と `DOCKER_CONFIG` overlay の一致を確認。閉鎖。 |
| IFR179-02 | 承認後に静的 Proto 計画と `LocalWorkingCopies` を再照合し、計画変化時は checkout・配置・build より前に停止する。 | `scripts/start-duck-simulation.cs` の承認後計画照合を保持。関連する Proto 計画／起動テストを含む焦点85件が成功。閉鎖。 |
| IFR179-03 | 直接入口は承認後かつ準備副作用の直前に実効 context／Engine と固定イメージ状態を読み取り確認し、許可済み不足分だけを取得・生成する。準備中に状態が変化した場合は未承認範囲へ広げず停止する。 | `scripts/prepare-match-inputs.cs` の実効 Engine・承認済み plan 再検査と、直接準備の合成回帰テストを保持。閉鎖。 |
| IFR179-04 | 既存の通常ファイルを出力ディレクトリとして受理せず、公開 file-based 計画入口で Docker 呼び出しや出力変更前に拒否する。Proto 準備前の成果記録先も検査する。 | `scripts/start-duck-simulation.cs`／`scripts/prepare-match-inputs.cs` の所有範囲検査と `Tracker/Tracker.Tests/LauncherProcessContractTests.cs` の file-based 拒否テストを保持。閉鎖。 |
| IFR179-05 | Linux workflow の一時 native 出力、RuntimeHost と RefereeDriver の Release publish 出力、match evidence の収集先をそれぞれの役割に保ち、Windows 標準結果先と混同しない。 | `.github/workflows/dotnet-test.yml` の `$RUNNER_TEMP/cm4-transport-native`、各 Release publish ディレクトリ、`duck-aspire-match-results/<stack-id>` から `artifacts/aspire-full-stack/match` への経路を確認。閉鎖。 |

## 焦点テスト

使用した焦点範囲は Docker identity resolver、simulation launcher、fixed-input preparation と子ヘルパーの公開 file-based 契約である。最終の集計は **85 成功、0失敗、0スキップ**。

新規境界テストは実 Docker や Aspire/DCP を起動せず、capture boundary に渡された引数とプロセス環境を記録する。初回の3照会、承認後の3照会、AppHost 引き渡し前の3照会すべてで同じ実行コンテキストを検証した。子ヘルパーの既存 file-based 契約も同じ焦点実行に含む。

## 技術対象と同一 SHA の自動 CI

[自動 CI run 46188289517](https://github.com/ibis-ssl/Duck/actions/runs/46188289517) は `head_sha=a69c20cd451cb3f08f289373c0161808b6c4ae02` で、対象 SHA と一致し、workflow run は success。

- `test`：**1,777成功、0失敗、4スキップ（計1,781）**。
- Linux publish-output 検証：成功。
- `ASPIRE-NET-002 Linux packet flow`：skip。
- `ASPIRE full-stack Linux acceptance`：skip。

これは対象 SHA に対する自動 .NET test／publish 検証の証拠であり、フル CI や実試合の成功を意味しない。今回の実装作業では手動 CI を開始していない。

## 未検証範囲・残るリスク

- Windows 実機での標準入口・実 DCP 起動：未実施。
- 標準 Crane イメージを実行した helper の実生成：未実施。焦点テストでは隔離合成の Docker CLI を使う。
- フル CI／Linux 実試合受入：未実施。上記2つの関連 job は skip。
- これらは必須指摘 IFR179-01〜05 の残件ではなく、実環境・フル受入の未検証範囲として残す。

## 意図的に変更しなかったもの

- Windows 実機、Docker Engine、標準 Crane イメージの実行。
- 手動 CI、PR 本文・コメント、独立最終レビューの予約・報告。
- 製品・テスト・workflow・関連外文書。
- マージ。

本ファイルは通常修正確認の履歴として独立した新規 report path に追加する。既存の `reports/issue-179-pr-180-normal-fix-verification-20261128170122.md` は上書きしない。
