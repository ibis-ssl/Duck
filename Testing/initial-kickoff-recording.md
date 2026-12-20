# 最初のキックオフを MCAP で判定する

対象は標準 Windows 試合の最初の `NORMAL_START`。確定した `match-capture.mcap` の添付 `windows-match-result.json` から `kickoffSummary.preparation` を読みます。Console ログや、別ファイルの試合ループ診断は不要です。

| `decision` | 録画から分かること |
|---|---|
| `extended_sent_locally` | 新鮮な同一試合の WAITING で準備期限を延長し、READY を採用して、ローカル送信が1回完了した |
| `extended_expired_without_send` | 延長は成立したが、有効な準備期限に達して送信を開始しなかった |
| `sent_without_extension` / `expired_without_extension_or_send` | 延長なしでローカル送信が完了した／送信せずに準備期限を迎えた |
| `deadline_after_wire_start` / `wire_outcome_unproven` | 送信を開始したが、期限内に成功したとは確認できない |
| `preparation_outcome_unproven` または記録なし | 中断・旧録画・添付欠落など。送信成功にも期限切れにも数えない |

時刻は GC のパケット時刻ではなく、初回キックオフ提示を確認してからの準備窓開始を 0 とした、同じ単調時計の経過ミリ秒です。色と提示指令番号は `offeredCommand` / `offerCounter`、採用した準備指令の番号は `preparationCounter`。通常・採用期限は `ordinaryLimitMs` / `effectiveLimitMs`、開始した送信回数は `wireAttempts` です。

| 時計注入による例 | 新鮮な WAITING | 採用 READY | 送信完了 | 期限切れの観測 |
|---|---:|---:|---:|---:|
| 延長後に1回送信 | 14,000 | 17,000 | 17,000 | なし |
| 延長後に未送信 | 14,000 | なし | なし | 20,000 |

最初のログ出力中に通常期限に達し、送信を始めていない場合も、延長なしの期限切れです。ただし、呼出元の中止も観測した場合は期限切れと断定しません。

`firstFreshWaitingMs` / `lastFreshWaitingMs` は採用した WAITING の観測時刻です。`preparationDeadlineObservedMs` は担当処理が期限切れを認識した時刻で、スケジューリングにより期限を過ぎることがあります。送信完了は GC が受理したこと、審判 UDP が RUNNING になったこと、時計が進んだことを意味しません。それらは既存の別の証拠で判定します。
