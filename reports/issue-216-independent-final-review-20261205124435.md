# Duck #216 / PR #217 独立最終レビュー

## 対象と結論

- リポジトリ: `ibis-ssl/Duck`
- Issue / PR: #216 / #217（親Issue #128）
- ブランチ: `task/issue216-score-based-match-end`、base: `main`
- reviewed implementation HEAD: `292a6da012f58c158bf515de8694725bf74661ec`
- レビュー結果: pass。必須指摘 0 件。
- 技術判定は上記の実装HEADに対するものです。本報告は、そのHEADを第一親とする一回限りの管理用 attestation commit に保存します。attestation commit は実装を変更せず、報告ファイル以外を変更しません。attestation SHA はこのチャットで外部記録として返します。後続のGit commitは完了状態を無効にし、通常の修正確認と同じ独立レビュアーによる限定再確認が必要です。

## 正式予約とレビュアー

- reservation owner: `review-enforcer`
- reservation identity: `duck-216-pr-217-final-00750588-20261205124435`
- pre-reserved report path: `reports/issue-216-independent-final-review-20261205124435.md`
- reservation state: `metadata_only`。レビュー中はファイルが存在せず、合格後のattestationで初めて作成。
- 独立レビュアー: `6b1388af-e1ec-83ec-8b19-993df15610b8`。先行レビューと同一の担当が今回の限定再確認を実施。実装担当・通常レビュー担当とは別であることを親の記録で確認。
- 凍結した実装HEAD: `292a6da012f58c158bf515de8694725bf74661ec`。本PASSはこのHEADに限定。

初回に正式採用された予約は上記のIDとパスです。準備引継ぎに記載された `reports/issue216-score-based-match-end-independent-final-review-20261204.md` は、予約ID・ownerを持たない準備用の草案で、正式予約ではありません。後続照会におけるパス表記の誤りは独立担当が訂正済みです。別の予約は作成していません。

## 独立レビューと指摘の処置

先行レビューでは、得点差終了指令の送信待機中に審判観測が変わった場合の送信抑止と、GC APIの秒丸めと実際の時計満了を区別する条件が確認対象となりました。その後の修正群への限定再確認では、特に IF216-02 を確認し、必須指摘が残っていないと判定しました。

- GC得点値は `0` から `Int32.MaxValue` の範囲を受理し、範囲外の値は有効な得点にしません。
- 得点欠落を実測0点に置き換えず保持し、不正値は候補判定に使用しません。
- Linuxでは、時計満了時もUDP/API双方で判明している得点が不一致なら、`END_GAME` 送信前に拒否します。
- 終了成功には、新しく観測した一致する `POST_GAME` を要求します。

この判定は既存の正規終了・時計満了の契約を維持するものです。実機での結果を示すものではありません。

## 検証

- 対象HEADそのものに対するCloudローカル全件検証（Tini `-s` 子回収環境）: 1838成功、0失敗、4条件付きスキップ。これは担当から共有された実行記録です。
- GitHub Actions PR run `47494072559`: 完了・成功。GitHub run metadata の `head_sha` は対象PR HEAD `292a6da012f58c158bf515de8694725bf74661ec` です。job `145593091532` のログではテスト時checkoutが合成merge commit `91a1a605d85eab9cba0d6074a9f898817760e7a8` であり、`git log -1 --format=%H` と `dotnet test` の結果は1838成功、0失敗、4スキップでした。packet-flow job `145593093143` と full-stack acceptance job `145594050070` はskipです。
- GitHub compare `292a6da...` → `91a1a60...`: 58ファイル、全件 `.md` または `.svg`（30 `.md`、28 `.svg`）。従ってrun metadata上のPR headと、job内で試験した合成checkoutは別の識別子です。CIのテスト結果は「PRに紐づく合成版」、Tiniローカルの結果は「対象SHAそのもの」として区別します。
- これらのCI事実はGitHub APIのrun/job記録、jobログ、およびcompare結果で確認しました。ローカル全件の詳細は通常担当の実行記録に基づき、独立担当はそのTRXのSHAを再計算していません。
- 先行する公開記録: [通常再レビュー #7420521964](https://github.com/ibis-ssl/Duck/pull/217#issuecomment-7420521964)、[独立レビュー修正継続 #7431417057](https://github.com/ibis-ssl/Duck/pull/217#issuecomment-7431417057)、[通常再レビュー #7431812256](https://github.com/ibis-ssl/Duck/pull/217#issuecomment-7431812256)。これらの履歴は今回の限定再確認記録とは区別しています。
- FA780実機試験および#128の試合受入: 未実施、0/3。通常尺の実機3連続試験は未検証です。

## 未確認事項と境界

- FA780での審判終了および通常尺3連続受入は未確認です。
- 独立レビュアーはローカルTRX SHAを再計算していません。
- 本レビューと報告は、PRをReadyにすること、マージ、Issue #216 / #128 の完了を意味しません。

## 保存方式

- persistence mode: `report_attestation_commit`
- reviewed implementation HEAD / administrative parent: `292a6da012f58c158bf515de8694725bf74661ec`
- reservation identity: `duck-216-pr-217-final-00750588-20261205124435`
- 許可される変更パス: `reports/issue-216-independent-final-review-20261205124435.md` のみ
- report attestation head: チャットの外部記録で報告
- この管理用コミットはレビュー対象の実装差分に含めません。
