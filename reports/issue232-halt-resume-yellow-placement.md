# 無効ゴール後の黄配置で試合監視を続ける検証

対象：[課題 #232](https://github.com/ibis-ssl/Duck/issues/232) · [PR #233](https://github.com/ibis-ssl/Duck/pull/233) · [試合中の再開確認の仕様](../Tracker/Design/Testing/aspire-apphost-match-settings.md#試合中に-halt-を解除した後)

## 公開版 `4f1c9670` の結論（標準Windows短縮試合）

**青の無効ゴール後も監視が続き、0–0で時計満了、`POST_GAME`、終了コード0でした。** 45秒×2の試合で、試験役が入力したのは前半の青のゴール候補1回だけです。公式GCは出場17台（上限16台）のため得点を認めませんでした。

GCの中間 `STOP` から黄配置までは26.938 ms。Duckはこの `STOP` ではなく、黄配置の審判UDPとAPIで指令・状態・両チームの得点が一致したことで、`HALT` 解除を確認しました。これは試合再開の判定ではなく、実際の再開は黄の直接フリーキックを経た後です。解除は実行分岐と再送防止から論理上1回で、通信フレームを直接数えた結果ではありません。

[公開版のWindows試走記録（実行ID・結果のSHA-256・分岐の確認方法）](https://kero-todo-sync-pilot.ableisle37.chatgpt.site/todo?view=board#work-todo-8ca207cf-28b3-45a3-a53e-9bfc9f0b48a0)。末尾の「試合全体は完走していません」は、診断を追加した**別の先行試走**を指します。今回も自然発生の無効ゴール、通常尺の試合、親課題 #128 の正式受入は確認対象外です。

## 公開候補 `cadc57ea` の短縮後半と別の Crane 試合

- **隔離 Linux の短縮後半（8秒）**：Duck は中間の `STOP #5` を照合せず、黄配置 `#6` で `HALT` 解除を確認しました。試験器が球を指定位置に直接置き、配置指令から **3.929秒**後に公式 GC が AutoRef の配置成功を採用しました。その後、黄の直接フリーキックを経て時計満了の `POST_GAME` まで監視が続きました（青0–黄1、終了コード0）。[この試行の審判・追跡記録](https://kero-todo-sync-pilot.ableisle37.chatgpt.site/todo?view=board#work-todo-8ca207cf-28b3-45a3-a53e-9bfc9f0b48a0)
- **別の Crane 試合（黄 ibis、青 TIGERs）**：[試合ログ](https://github.com/ibis-ssl/crane/actions/runs/50505445452/artifacts/17318400175)では、黄の配置指令 **8件すべて**で、[試験器](https://github.com/ibis-ssl/crane/blob/a5c7acbda94922cd28ee30d90195ee6a2084ed78/docker/match-vs-tigers/scripts/match_controller_pb.py#L150-L191)が球を指定位置に直接置いた後に、GC が配置成功を記録して `STOP` を配信しました。

黄配置の受理は `HALT` の解除確認であり、配置成功やプレー再開の判定ではありません。上の2つの記録はいずれも試験器が球を置いた結果で、黄 Crane の自律配置を示すものではありません。

## 得点の欠落と明示0点を分ける追試（12月18日）

無効ゴール後、UDP で得点を省略すると読み取り値は 0 になります。旧版 `0385fd9` は API の明示0点と区別できず、黄配置で解除を確認していました。修正は **試合中の HALT 解除を黄配置で確認する場面だけ**です。ほかの条件が正しくても、青・黄両方の得点を UDP と API で照合できるまでは確認しません。

| 模擬GCへの入力（前半・後半） | 旧版 | 修正版 |
| --- | --- | --- |
| UDP の青のみ、黄のみ、両方の得点を省略。API は0対0のまま。そのまま直接フリーキックへ | 6件すべてで誤受理 | 誤受理0件。配置を確認できないまま進んだ直接フリーキックを拒否 |
| UDP と API とも明示0対0、または3対2 | 4件とも終了まで監視 | 同じ4件とも終了まで監視 |
| 得点欠落 → 次のパケットで明示0対0（指令番号は40のまま） | 欠落と完全な両方を監視へ渡した | 2件とも完全なパケットだけを監視へ渡し、終了まで継続 |
| 通常の STOP、青配置、中間 STOP も照合できた黄配置 | 6件とも終了まで監視 | 同じ6件とも終了まで監視 |

各ハーフ19種類、計38系列。旧版と修正版で投入した UDP＋WebSocket 入力の SHA-256 をすべて照合しました。終端が変わったのは誤受理の6件だけです。両版とも全系列で解除送信1回、配置送信0回。別途、審判・配置に関わる18テストクラスの392件が成功しました。リポジトリの `RefereeDriverFixtureTests` には欠落・不一致・同じ指令番号での回復を追加しています。

この追試は隔離した Linux のループバック通信で、欠落を含む審判パケットと模擬GCのAPIを与えたものです。以下の実GC試験は別の、表中に示す版での結果です。

## 公式Game Controllerでの前後比較（12月18日）

後半に発生する無効ゴールを[公式GC v3.20.3](https://github.com/RoboCup-SSL/ssl-game-controller/releases/tag/v3.20.3)に判定させました。GCは途中に`STOP`を出します。Duckがそのパケットだけを見逃しても、PRの監視は黄配置を受け入れ、次のフリーキックと終了まで追跡しました。

| 試合監視の比較対象 | 同じ条件での結果 | Duckが送った解除 |
| --- | --- | --- |
| main `6416cae` | 1試行中1回、正式な黄配置で「解除後の状態を確認できない」という例外 | 1回 |
| #233 `94976c6` | 3試行すべてで黄配置 → 黄の直接フリーキック → `POST_GAME`を観測 | 毎試行1回 |

**入力と観測を分ける。** テスト側は新規の公式GCに、後半の`FORCE_START`から青の`POSSIBLE_GOAL`を入力します。出場数17、設定上限16なので、GC自身が`INVALID_GOAL`を生成し、得点を0対0に保ち、次指令を黄の直接フリーキックにしました。Duckが`RESUME_FROM_HALT`を送った後、試験用の操作役がGCの正式な黄配置操作を選択。フリーキックと試合終了も試験側からGCに入力しています。自然な得点・配置の完遂や、時計による試合終了の証明ではありません。

| GCが生成した審判情報 | Duckが観測したもの |
| --- | --- |
| `HALT #4 → STOP #5 → BALL_PLACEMENT_YELLOW #6` | 途中の`STOP #5`のみ受信境界で除外。候補3試行で各2、1、1パケット。`HALT #4`の次は黄配置`#6` |
| 黄配置：指令も状態も`YELLOW`、配置先 (5.0, 4.3) m、次指令は`DIRECT/YELLOW` | 候補は同じGCのパケットとWebSocket状態を照合し、黄配置を解除済みの証拠として受理 |
| `DIRECT_FREE_YELLOW #7 → POST_GAME / HALT #8` | 候補は両方を観測し`PostGame`を返した。mainは`#6`で打ち切り |

**検証経路。** 試行ごとにLinux版公式GCを新規起動（配布バイナリ SHA-256 `d7ccc71206648c17b04026d455a4cd402a2d67aef56912227efc68bc036c7b89`）。クラウドではOSのインターフェース一覧を取得できないため、[GCのローカル試験プロトコル](https://github.com/RoboCup-SSL/ssl-game-controller/blob/v3.20.3/proto/ci/ssl_gc_ci.proto)が返す`CiOutput.referee_msg`のバイト列を変更せずループバックUDPへ転送しました。`/api/control`はGCへ直接接続しています。これは実GCのパケットとAPIの検証であり、GC標準のUDP配信経路やWindows/Dockerを通す試験ではありません。

比較した`RefereeDriver.cs`のGit blobはmain `6173b50`、PR `34ed726`。これだけを替え、共通の受信・照合・WebSocket送信実装と同一の試験条件でビルドしました。GitHub Actionsの手動起動やFA780の既存試合は使っていません。

## 模擬GCによる52系列の結果

2026年12月17日、クラウドの Linux と .NET SDK 10.0.401 で実施。前後半に同じ26種類ずつ、計52系列を各版に与えました。比較に使った候補は、現行と PR の実装コミットを競合なく仮統合したツリーです。

| 比較対象 | 対象の版 | 正常20件のうち終了まで監視 | 不正32件のうち誤受理 |
| --- | --- | ---: | ---: |
| 変更前の main | `e5e94128adbac32c006fdf38e754b4d67aed1ee9` | 6 | 0 |
| #233 の実装を仮統合 | PR `5357050ce8b9ba064691aa640a0379b7a3db9f5a`、仮統合ツリー `c26d73f4b2cb4e1bf01406cb5222208989dc20f1` | 20 | 0 |

どちらの版でも `RESUME_FROM_HALT` は各系列で1回、配置操作は0回でした。投入予定の系列の SHA-256 を版間で照合し、各版を2回実行してログが一致することを確認しました。監視を打ち切った場合、後続の入力は消費されません。

差が出たのは、短い `STOP` の後の黄配置を解除確認に使う14件です。`STOP` を1パケット受信したものの、APIとの照合で次のUDPを受信した時点で黄配置に変わっていた例も含みます。既存の `STOP` と青配置を受け入れる結果は変わりません。

## 模擬GCの再現条件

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

## 標準Windows試合での追試（12月18日）

**無効ゴール後の黄配置を正規の審判通信で受理し、後半まで試合を続けました。試合全体は完走していません。**

FA780 の Windows AppHost と Docker Desktop で `--play-match --half-seconds 45 --half-time-seconds 2` を実行しました。対象は `main` の `dc5024f` と PR 実装 `bc78736` の競合なし統合です。変更していない統合版で `RefereeDriverFixtureTests` は **147/147 成功**。試合に限り、解除送信後と確認成立時に既存の診断へ記録する6行を追加しました。判定式、送信処理、観測周期は同じです。

試験役は前半に公式 Game Controller 3.20.3 へ `POSSIBLE_GOAL`（青、上限16台に対して17台）を1回送りました。以後の無効判定、配置、再開は試験役から指示していません。Linux の先行試験と異なり、途中の `STOP` を取り除かず、標準の審判 UDP と API を使っています。

| 確認先 | 同じ無効ゴールの経過 |
| --- | --- |
| Game Controller の履歴 | 0–0のまま `INVALID_GOAL`。`HALT → STOP → BALL_PLACEMENT(YELLOW)`。`STOP` の発行から黄配置の発行までは **27.064 ms**。 |
| Duck の診断 | `HALT #9` に対して `RESUME_FROM_HALT` を1回送信。途中の `STOP #10` ではなく、`BallPlacementYellow #11` で解除を確認。前半、UDPの両得点は明示0、APIも両得点0かつ指令・状態とも黄配置。 |
| その後 | 両チームの配置失敗を経て、GCは黄の直接フリーキックを発行。後半まで進行した。 |

その後、青1–0で後半残り16.635秒の時点の `STOP #36` が最後の観測です。試合は300秒の上限で `maximum_duration`（終了コード1）となりました。元の黄配置で打ち切ったのではありませんが、別の停止の原因や `POST_GAME` への到達をこの結果からは主張しません。

実行ID：`local-20261217T211520Z-57677630828642da9906eb81514fa972`。同じ実行の `windows-match-result.json`（SHA-256 `26a1d944271715aca2c560aac5c5fcfedeebee2b5ff9bc1d05147b2bf5f567fe`）の `continuationDiagnostics` を、GCの `state-store.json.stream` の履歴 `17–27` と照合しました。

## 未確認

- Windows の標準経路で黄配置を受理するところまでは確認済みです。後半の別の停止からの復旧と、Windows での `POST_GAME` 到達は、この試走では確認できていません。
- 無効ゴールの後に監視を続けられることだけを確認しました。自然ゴールの成立、得点後のセンターへの配置、キックオフの再開、[親課題 #128](https://github.com/ibis-ssl/Duck/issues/128) の正式受入を示す証拠ではありません。
