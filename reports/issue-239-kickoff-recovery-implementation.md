# 初回キックオフで審判の準備完了を待つ

[課題 #239](https://github.com/ibis-ssl/Duck/issues/239) ／ [PR #270](https://github.com/ibis-ssl/Duck/pull/270) ／ [標準試合の設計](../Testing/duck-development-udp-design.md#実機記録と受入状況)

## 起きたこと

Windows 標準試合の記録では、すでに `NEXT_COMMAND` が反映されていた。
15秒の期限内に確認できた最後の `NORMAL_START` は準備残り2秒の `WAITING` で、まだ送っていない。
期限後の別読みでは残り1秒だった。開始できた証拠ではないため、期限後の読み取りを送信判断に使わない。

## 変更とレビュー対応

基準は main `6e57659`、実装は `3bded37` と `73d9c8b`。
通常15秒の期限と、同じ起点の20秒の上限を設けた。準備中を確認した場合だけ15秒側の取り消し通知を解除する。
すでに通知が実行中なら完了まで待って取り消しを確認し、期限延長として記録しない。
追加の5秒は残り2秒の事例に猶予を持たせるための上限で、完走保証ではない。

レビュー前は準備指令を基準にしていたため、準備前に審判が変わるケースを検出できなかった。
AppHost が最初に確認した試合を基準とし、継続操作の取得中に古くなった観測も送信・延長に使わないようにした。
送信後の照合期限、後半の処理、ボール配置、録画は変更していない。

独立レビュー IND270-01 では、両チームが同じでもキックオフの担当が入れ替わる場合を見落としていた。
最初の提示と直前の `STOP` の担当が異なれば `NEXT_COMMAND` を送らない。
送った後の準備指令で担当が異なれば、待ち時間を延長せず `NORMAL_START` も送らない。
青から黄、黄から青の両方向で確認し、担当が変わらない場合は両色とも17秒で1回送信できた。

## 検証

Windows、.NET SDK 10.0.405。実際の RefereeDriver と AppHost の待機処理に手動時計を注入した。
17秒で開始可能になれば1回送信、20秒到達では未送信、結果不明なら再送なしを確認した。
準備前の審判・チーム・得点の変化、待機中の審判変更、古い観測、15秒到達時の待機通知も確認した。

```text
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --no-restore --filter "(FullyQualifiedName~WindowsDevelopmentMatchTests|FullyQualifiedName~RefereeDriverFixtureTests|FullyQualifiedName~RefereeDriverNetworkAdapterTests)&FullyQualifiedName!~LegacyControlOptionStaysSilentWhileEvidenceOptionWritesPlacementReceipt"
```

上記386件成功。初回検証で除外対象の転送 CLI テストは Windows 上で失敗した。
転送プログラムの Linux 専用チェックでの PlatformNotSupportedException をイベントログで確認した。
Linux での当該テストと、実際の標準試合での復旧は未確認。
文書更新前に main を再取得し、対象2文書に差分がないことを確認した。

## 現行 main との差を再確認（2026年12月18日）

**残っているのは、初回の指令を送る前に準備待ちが15秒を超える場合だけです。**
[#239 の旧試走](https://github.com/ibis-ssl/Duck/issues/239) と同じ障害とは扱いません。

| どこで止まったか | 根拠 | 判断 |
| --- | --- | --- |
| 12月11日：`NORMAL_START` の送信後 | 旧コード `3c0b8b8` は準備から時計確認まで同じ10秒を使っていた。現行 main `6416cae` では、送信後の同一試合照合に5秒、その照合時刻から `RUNNING` 確認に10秒を別々に計る。送信7.800秒・照合10.765秒の回帰試験は main だけで成功する。 | 旧式の共通期限はもうない。送信後の期限や時計進行の条件は変更しない。 |
| 12月13日：`NORMAL_START` の送信前 | [録画](https://duck-match-replay.ableisle37.chatgpt.site/?run=cfc4014775523e443c1292e1ef148076602b92b6fdf71eda0b3bdff260afa844)に対応する試走では、15秒直前でも審判は準備中。指令は一度も送られていない。現行 main にこの待機だけを延長する処理はない。 | #270 の対象はこちら。期限前に同じ試合の新しい準備中の観測があったときだけ、同じ起点から20秒未満まで待つ。 |

### 同じ審判入力を両版に与えた結果

Linux・.NET SDK 10.0.401 で、両版の AppHost／RefereeDriver の実ソースをそれぞれビルドした。手動時計で新しい同一試合の `WAITING` を14秒に返し、次の読み取りで `READY_AUTO` を返す。下表は通常開始指令の送信回数で、先行する `NEXT_COMMAND` は含まない。青・黄双方が同じ結果だった。

| 準備開始から READY まで | 現行 main `6416cae` | #270 統合候補 |
| --- | ---: | ---: |
| 14.5秒 | 1回 | 1回 |
| 17秒 | 0回（期限切れ） | 1回 |
| 20秒ちょうど | 0回 | 0回 |

A/B 各6件に加え、実装に付属するキックオフ・時計確認の関係テストは main 40/40、統合候補63/63成功。候補では別試合、古い観測、担当色の変更、送信結果不明を含めて確認した。製品コード2ファイルは独立レビュー済みの `d6f32bf` と同一。競合は現行 main の日本語 XML コメントと試験の挿入位置だけで、両方を残した。

**実試合での限界：** [以前の FA780 短縮試走](https://github.com/ibis-ssl/Duck/pull/270#issuecomment-7737874493)は完走したが、15秒を超える待機は発生しなかった。今回 Windows 試走は実施しておらず、「実試合で17秒待って復旧した」とは判断しない。
