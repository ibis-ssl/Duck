# 無効ゴール後の黄配置で試合監視を続ける検証

対象：[課題 #232](https://github.com/ibis-ssl/Duck/issues/232) · [PR #233](https://github.com/ibis-ssl/Duck/pull/233) · [試合中の再開確認の仕様](../Tracker/Design/Testing/aspire-apphost-match-settings.md#試合中に-halt-を解除した後)

## 結果

2026年12月17日、クラウドの Linux と .NET SDK 10.0.401 で実施。前後半に同じ26種類ずつ、計52系列を各版に与えました。比較に使った候補は、現行と PR の実装コミットを競合なく仮統合したツリーです。

| 比較対象 | 対象の版 | 正常20件のうち終了まで監視 | 不正32件のうち誤受理 |
| --- | --- | ---: | ---: |
| 変更前の main | `e5e94128adbac32c006fdf38e754b4d67aed1ee9` | 6 | 0 |
| #233 の実装を仮統合 | PR `5357050ce8b9ba064691aa640a0379b7a3db9f5a`、仮統合ツリー `c26d73f4b2cb4e1bf01406cb5222208989dc20f1` | 20 | 0 |

どちらの版でも `RESUME_FROM_HALT` は各系列で1回、配置操作は0回でした。投入予定の系列の SHA-256 を版間で照合し、各版を2回実行してログが一致することを確認しました。監視を打ち切った場合、後続の入力は消費されません。

差が出たのは、短い `STOP` の後の黄配置を解除確認に使う14件です。`STOP` を1パケット受信したものの、APIとの照合で次のUDPを受信した時点で黄配置に変わっていた例も含みます。既存の `STOP` と青配置を受け入れる結果は変わりません。

## 再現条件

Windows 標準試験と同じ `ComposeMatchUdp`、`UdpRefereeCommandSource`、`RecordingRefereeCommandSource`、`GameControllerStateClient`、`ComposeRefereeObservation`、`RecordingGameControllerControlClient`、`WindowsOfficialOutPlacement`、`RefereeDriverFixture` を呼びました。Docker 側から渡る審判情報をループバック UDP の protobuf で、Game Controller API をループバック WebSocket `/api/control` の分割 JSON で代替しました。実際の試合は起動していません。

1. 前半と後半それぞれで、監視に `NORMAL_START`（指令番号37）を渡します。得点は双方0。UDP に青の無効ゴールを示す `INVALID_GOAL` を入れます。
2. `HALT`（38）を送り、API の指令と状態を `HALT` にそろえます。操作一覧に `RESUME_FROM_HALT` を `UNKNOWN`、`READY_MANUAL`、阻害理由なしで提示します。
3. 基準系列では `STOP`（39）を配信せず、`BALL_PLACEMENT_YELLOW`（40）を次に送ります。API の指令と試合状態を `BALL_PLACEMENT`、対象チームを両方 `YELLOW` にそろえます。黄の直接フリーキックを次指令、配置先を UDP では (400, 300) mm、API では (0.4, 0.3) m とします。
4. `DIRECT_FREE_YELLOW`（41）を送り、API を `DIRECT` と `RUNNING` にします。最後に `POST_GAME` の `STOP`（42）を、増加するパケット時刻で2回送ります。変更前は40で例外。候補は41・42を観測して `PostGame` を返します。
5. 下表の差分を一つずつ適用し、終了までの監視、受理しない観測、解除と配置操作の回数を照合します。

通常の時刻は UTC の `2026-12-17T11:00:00Z` を基準に、`HALT` を1秒前、黄配置を0.8秒前としました。全系列で UTC だけを固定し、UDP の受信と API の読み取りには単調増加の時計を使います。5秒、5秒＋1µs、6秒前の例では、`HALT` を7秒前に置き、黄配置のパケット時刻は `HALT` より後のままにします。

| 26種類の内訳（各ハーフで1回） | 種類数 | 変更前 | 候補 |
| --- | ---: | --- | --- |
| `STOP` を照合できる2例、青配置1例 | 3 | 継続 | 継続 |
| 黄配置の基準例、`HALT` 再観測、API不一致から復帰、`STOP` を1パケットだけ受信、指令番号が1増加、送信から5秒ちょうど、黄配置再観測 | 7 | 拒否 | 継続 |
| 黄配置の指令番号が据え置き・欠落、別ハーフ、同じパケット時刻、送信から5秒＋1µs・6秒・未来 | 7 | 受理しない | 受理しない |
| APIの指令側・試合状態側の対象チームが青または不明（4例）、試合状態が競技中、試合段階不一致、得点不一致、UDPのチーム名不一致 | 8 | 受理しない | 受理しない |
| 黄配置を経ず直接フリーキック | 1 | 拒否 | 拒否 |

後半のログから、再開後の最初の一致観測と終端を抜粋します。

| 系列 | main の観測 | 仮統合の観測 |
| --- | --- | --- |
| STOP が届かない | `Halt:38, BallPlacementYellow:40` で拒否 | `Halt:38, BallPlacementYellow:40, DirectFreeYellow:41, Stop:42` で終了 |
| STOP が1パケット届くが照合できない | `Halt:38, BallPlacementYellow:40` で拒否 | `Halt:38, BallPlacementYellow:40, DirectFreeYellow:41, Stop:42` で終了 |
| 黄配置の送信から5秒ちょうど | `Halt:38, BallPlacementYellow:40` で拒否 | 黄配置を受理し `PostGame` で終了 |
| 黄配置の送信から5秒＋1µs | `Halt:38, BallPlacementYellow:40` で拒否 | 同じ観測で拒否 |

各行の最後にある `Stop:42` は `POST_GAME` の指令です。中間の `STOP`（39）ではありません。

リポジトリ内の [`RefereeDriverFixtureTests`](../Tracker/Tracker.Tests/RefereeDriverFixtureTests.cs) では、解除の成否を再確認できます。

```sh
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --filter 'FullyQualifiedName~RefereeDriverFixtureTests'
```

このコマンドは既存の回帰テスト用です。上記の UDP と WebSocket を使う52系列を実行するコマンドではありません。[PR 上の通信再現手順とログ](https://github.com/ibis-ssl/Duck/pull/233#issuecomment-7796417387) に前後半の先行確認があります。

## 未確認

- Windows 実機、Docker 内の実際の Game Controller との通信、前後半を通した試合は今回の検証に含めていません。
- 無効ゴールの後に監視を続けられることだけを確認しました。自然ゴールの成立、得点後のセンターへの配置、キックオフの再開、[親課題 #128](https://github.com/ibis-ssl/Duck/issues/128) の正式受入を示す証拠ではありません。
