# 得点差終了の送信記録（#237）

#289 は、得点差終了と終了後通信の証拠を同じ Windows 隔離試合で確認します。検証専用分岐（`DUCK237_SCORE_VERIFICATION=1`）と標準 Windows 試合の追加観測（`DUCK237_POST_GAME_TRANSPORT=1`）では、試合中の再確認付き送信を記録します。通常試合は従来の結果ファイル形式を使います。[前回の得点差終了](https://github.com/ibis-ssl/Duck/issues/237#issuecomment-7607479270)は、その試行の実績として区別します。

## 最新の Windows 試走と周期配信の照合修正（2026-12-25 JST）

[公開コミット `97892c93`](https://github.com/ibis-ssl/Duck/commit/97892c935c529340afd33565dc3c3cef465178bf)（tree `d382de48`）を、FA780 の正本1リポジトリで前後半45秒に設定して1回検証しました。3サブモジュール、固定5イメージ、同じ Docker Engine を照合しています。得点差終了と終了後通信を同じ Run で確認し、16/16項目が合格しました。

| 確認項目 | 修正前の仮統合 `d8d1aad5` | 修正後の公開 HEAD `97892c93` |
| --- | --- | --- |
| Run | `local-20261224T222823Z-734e5d9cbc7f4c599f6f3174edc05893` | `local-20261224T225416Z-990c4ac5b27b4d3a8767c09a6b0f107f` |
| 得点差終了 | 青10–黄8、END_GAME正常送信1件、結果不明0件、新POST_GAME | 青10–黄8、END_GAME正常送信1件、結果不明0件、新POST_GAME |
| 終了後通信 | `transport_failed`。録画上の Vision・ibis の前進と Crane の世界モデルを確認。照合失敗のため受入証拠は未確定 | `verified`。Vision → ibis Tracker → Crane → 後続 Vision を同じ試行で照合 |
| 終了コード | 準備0、ランチャー1 | 準備0、ランチャー0 |
| 片付け | 専用コンテナ・ネットワーク・ボリューム残存0件 | 専用コンテナ・ネットワーク・ボリューム残存0件 |

周期配信では、観測確定番号と公式 UDP パケット番号は別系列です。修正前の試行は HTTP 診断で観測確定番号6523、Linux 側の最後の受信で公式パケット番号3306を記録していました。旧判定は異なる系列の番号を比較したため、終了後通信の検証を見送りました。録画では終了後も Vision と ibis の受信が続いていた一方、初回の照合境界は結果 JSON に未保存です。このため修正前の試行は通信検証失敗として保存しています。

修正後は観測確定番号・時刻に加え、UDP 送信に成功した公式パケット番号・時刻を HTTP 診断に記録します。Linux で受信した番号の照合先は公式送信番号です。従来の `PublishSuccessCount` の意味は維持し、UDP 無効時は新しい送信番号・時刻を更新しないため、有効な実送信の証跡と区別できます。

| 修正後の同じ試行の記録 | 値 |
| --- | --- |
| 得点確定 STOP → 製品が確認した POST_GAME（µs） | 1798152918679069 → 1798152927847584 |
| Windows の生 Vision 受信累計 | 5650 → 6312 |
| 観測確定番号 | 5546 → 6206 |
| 成功した公式送信番号 | 2969 → 3312 |
| Linux で受信した公式パケット番号 | 3014 → 3068 |
| Crane の同一単調時計上の受信（ns） | 194094385403 |
| Crane の受信から解析、WorldModel 公開まで（µs） | 8241、11387 |

成功した送信番号の区間 `2969 ≤ 3014 < 3068 ≤ 3312` と、Crane の受信・解析・公開時刻の観測区間を確認しました。生 Vision の受信累計も前進しています。検証の手順と判定条件は[手順書](../Testing/issue237-windows-score-verification.md)を参照してください。

両試行の ZIP と MCAP 原本は NAS に保全し、SHA-256 の一致を確認しました。FA780 は正本の main（`502343e4`）へ復帰し、作業木が clean であることを確認しました。原本を識別する SHA-256 は次のとおりです。

| 試行 | ZIP | MCAP |
| --- | --- | --- |
| 修正前 | `c58016bf67f99a645a76b7644fca8e9f3f2a83bca4e11de738e6cb32839b5744` | `020f4750fc5f555f8138252ee84b8e9aecdb3e8300ef19adcf1b02e9384ae1a1` |
| 修正後 | `d5737506d0048a8f5c1ca87ff1e213b6325a9ca787e847a0dc4477d1821dd62a` | `7c9640d88422bb6923e624b7045d8c9ff5d56b6ee8808d9b601b036b83c4260a` |

修正候補は Linux Release の回帰690/690件（UDP の有効・無効と配信方式の組合せ4/4件を含む）が成功し、独立再レビューの必須指摘は0件でした。公開 `97892c93` の CI は4ワークフロー成功です。[.NET テスト](https://github.com/ibis-ssl/Duck/actions/runs/51681396997)の初回は既存の時間依存試験1件が失敗し、再実行後は2942件成功・失敗0件・スキップ4件でした。当該試験の0msの終了待ちと子プロセス終了の競合については [#406](https://github.com/ibis-ssl/Duck/issues/406) で扱い、本PRの範囲は得点差終了と終了後通信の検証に限定しています。

## 得点検証入口の Windows 試走（2026-12-23 JST）

[公開コミット `9ba35ff5`](https://github.com/ibis-ssl/Duck/commit/9ba35ff594a1668665a888dc894e780a9f18b9d9) を FA780 で前後半45秒に設定して1回検証しました。Run は `local-20261223T092819Z-1dc41fa262b0445fbe24fb070788f139` です。青10–黄8で製品の END_GAME がローカル送信完了1件・結果不明0件となり、準備時の STOP より新しい POST_GAME を受信しました。同じ試行で Vision → ibis Tracker → Crane → 次の Vision がそろい、終了コード0、試行専用のコンテナ・ネットワーク・ボリューム残存0件でした。

2文書を修正した旧公開コミット [`b6c08e0e`](https://github.com/ibis-ssl/Duck/commit/b6c08e0e021e893985deabfd9bc593d504d3bc87)（tree `1c4a081b`）でも同条件の1試行を実施し、青10–黄8、END_GAME正常送信1件・結果不明0件、新POST_GAME、終了後通信 `verified`、16/16項目合格、専用資源残存0件を確認しました。これらは12月23日時点の各公開 HEAD に対する実績です。

## 以前の Windows 標準試走（2026-12-18 JST）

[`fa81acc` の同一試走の記録](https://kero-todo-sync-pilot.ableisle37.chatgpt.site/todo?view=board#work-todo-7a176e40-4af7-403d-8093-d6c61cb224bd)です。専用審判で0–8から10–8に設定した後、青8番のゴールで11–8になりました。

| 確認箇所 | 同じ試走の結果 |
| --- | --- |
| 得点差終了 | 前半残り34.84秒の `STOP` で製品が `END_GAME` を1回送信。新しい `POST_GAME` を受信 |
| 終了後の通信 | Vision → ibis Tracker → Crane → 新しい Vision の順で同じ試走中に観測 |
| 終了と片付け | 終了コード0、試走専用資源の残留0。同一公開版の関連回帰191/191成功 |

12月18日時点の実績は得点設定を含む隔離試走です。自然得点だけでの得点差終了と、その後の main を統合した版の試走は当時未確認でした。

## 送信結果の分類

#217 の終了判定と送信処理を使い、#238 の再確認付き送信の分類を記録します。起動時の記録は時計が進むと確定し、その後の送信は結果 JSON の `guardedSends` に分けて記録します。検証専用分岐の結果ファイルは `windows-score-verification-result.json`、標準 Windows 試合の追加観測では `windows-match-result.json` です。

| 製品の再確認付き送信が返した結果 | `localSendOutcome` | 読み方 |
|---|---|---|
| `true` | `send_completed_locally` | ローカルで送信完了。GC の終了状態は新しい POST_GAME で確認する |
| `false` | `send_skipped_after_socket_recheck` | 初回応答後の再確認で見送り。送信の実績は0回 |
| 取り消し／例外 | `send_canceled_outcome_unknown`／`send_failed_outcome_unknown` | 送信前の例外も安全側で結果不明に分類し、元の例外を返す |

`commandName` は GC の操作名、`resultAtUtc` は呼び出しから戻った時刻です。実際の送信時刻と GC 側の時計は別に扱います。試合中の再確認付き操作をすべて記録し、同じ指令が複数回あればその回数を残します。

## 同一試行での確認

以下は集計のみの例です。jq 1.7 を使います。3つの記録配列がそろう結果 JSON を指定し、欠落時は集計エラーとして扱います。

```sh
jq '
[.startDiagnostics[], .lateKickoffActions[], .guardedSends[]] as $all
| {runId, sourceCommit, status, cause: .termination.cause,
   verificationScope, postGameTransport,
   endGameCompleted: ([.guardedSends[] | select(.commandName == "END_GAME" and
                        .localSendOutcome == "send_completed_locally")] | length),
   endGameSkipped: ([.guardedSends[] | select(.commandName == "END_GAME" and
                      .localSendOutcome == "send_skipped_after_socket_recheck")] | length),
   unknown: ([$all[] | select(.localSendOutcome | endswith("_outcome_unknown"))] | length),
   pending: ([$all[] | select(.localSendOutcome == "send_in_progress")] | length),
   postGamePacket: .postGameTransportEvidence.referee.postGamePacketTimestamp}
' windows-score-verification-result.json
```

標準 Windows 試合の追加観測を集計する場合は `windows-match-result.json` を指定します。

1. 対象の試行 ID・コミット・実行イメージを照合し、`status = passed`、得点が10対8などの適格条件、`termination.isSuccess = true`、`cause = 1`（`ScoreDifference`）を確認します。時計満了や理由不明は別の終了理由として扱います。
2. `endGameCompleted = 1`、`unknown = 0`、`pending = 0` を確認します。不明と進行中は、起動・期限後の記録も含めて数えます。見送りと再送は別々に数えます。
3. 直前の得点 STOP より新しい `POST_GAME` を審判記録で照合します。終了後通信も検証する場合は、`postGameTransportEvidence` と終了時のパケット時刻の一致、および Vision → ibis Tracker → Crane → 後続 Vision が同じ試行で成立したことを確認します。合格には終了結果と観測証跡の両方が必要です。
4. 同じ Docker Engine の試行専用プロジェクト全体で、停止済みを含む資源の片付けを確認します。所有が判別できた資源だけを処理します。

得点操作は検証専用の準備クライアントが担当します。製品は準備済みの得点条件を再確認し、終了判定と終了指示を行います。

## Windows での得点差終了（計時修正前）

**得点差終了を確認しました。終了後の Crane 受信は未確認です。** [`3fe2a75`](https://github.com/ibis-ssl/Duck/commit/3fe2a7542eea8626d62f8c7c1a18d29f0fa5be05) の試行 `local-20261217T071017Z-017dc595a7294743a722aa312bfa695c` を標準 Windows 試合（各60秒・休憩2秒）で1回実行しました。専用 GC への補助操作は前半進行中の得点設定2回（青–黄 0–0 → 0–8 → 10–8）です。

| 同じ試行の記録 | 確認結果 |
|---|---|
| 前半残り39.678秒 | 10–8 で GC が STOP。製品の `END_GAME` はローカル送信完了1回。起動2件・期限後0件・再確認付き1件を通して結果不明・進行中・見送りはすべて0件 |
| MCAP の `/match/referee` | 同じ審判・両チームの10–8。最終 STOP → 初回 POST_GAME → 製品が確認した POST_GAME のパケット時刻は1797491507092230 → 1797491507097064 → 1797491508532005 µs。終了理由は `ScoreDifference` |
| 初回 POST_GAME の後 | 録画に Vision 1,236件・ibis 264フレーム（1427〜1690）。結果 JSON の `finalTracker` は1541 |
| 終了後の観測 | [中継と Crane の時計の照合](https://github.com/ibis-ssl/Duck/blob/3fe2a7542eea8626d62f8c7c1a18d29f0fa5be05/Testing/Duck.Testing.AppHost/PostGameTransport.cs#L106-L111)で停止。終了コード1、`postGameTransportEvidence` なし。Crane 受信は未確認 |
| 片付け | 10サービスの実行イメージを照合。専用コンテナ・ネットワーク・ボリューム・イメージ残存0件。試行前の他のコンテナ、ネットワーク、ボリュームは不変 |

原本を照合するときの SHA-256 は次のとおりです。

- `windows-match-result.json`（全イメージ ID は `runningImages`）: `1ffa471c94461ab0893d22d7e604a93412da49e7c837732ba71c256d87f904b2`
- `match-capture.mcap`（69,327,583 バイト）: `b3dd7e40b393bbcc930239bed56eb7683d7686c8bcb8d30d12e042eb2ed3a50f`

## Crane の受信を測る時計の修正

通信のネットワークを共有するコンテナでも、時刻名前空間が異なる場合があります。ibis の観測後に Crane コンテナ内で単調時計を読み、同じコンテナの世界モデルを取得してから、もう一度そこで時計を読みます。既存イメージの `/usr/bin/perl` と `Time::HiRes` で Linux の `CLOCK_MONOTONIC` を取得します。時計の読み取り成功と時刻名前空間の一致を受入条件とします。中継の時計や壁時計との代替照合は行いません。

[試行時の Crane](https://github.com/ibis-ssl/crane/blob/a2e3aefdb58123ed88fbe24ba327e0186aa1fe75/crane_world_model_publisher/src/world_model_data_provider.cpp#L391-L407) は、新着の Tracker 受信を処理した周期に受信・解析の印を付けます。最新の受信時刻が観測開始より後で、解析と[公開直前の記録](https://github.com/ibis-ssl/crane/blob/a2e3aefdb58123ed88fbe24ba327e0186aa1fe75/crane_world_model_publisher/src/world_model_publisher.cpp#L115-L140)までが観測区間に収まることを確認します。合格には Tracker の新着を示すチェックポイントが必要です。

| 計測用の対照 | 結果 |
|---|---|
| 同じ Crane イメージ（`sha256:07bde37bc10b43232a4c7d0490b658f6d947bfbe499b683e072158a7ffd0aa75`）をネットワークなしで使用 | 新しい時計2回の間に C++ の `steady_clock` が入ることを10/10件確認。別々の実行で読んだ両境界と観測シェルの時刻名前空間も一致 |
| 保存済み世界モデル3本。名前空間と境界だけを模擬 | 別試行 [#217](https://github.com/ibis-ssl/Duck/pull/217) の受信時刻443578183824 nsは開始をその1 ns前にすると採用、1 ns後または別時計では拒否。#217 の最後と当時の試行の最初は Vision 始まりのため不採用。5/5件が期待どおり |
| Windows 関連4クラス | 464件成功・1件失敗。失敗は Linux 専用の中継コマンドを Windows で起動する既存試験。試験と同一の DLL を隔離した Linux で実行すると従来コマンドの出力0バイト、記録付きは送信完了3バイト。両方とも終了コード0 |

この対照は時計と受信記録の照合を検証したものです。試合実測は12月18日以降の各記録に分けて掲載しています。終了後通信を判定するときは同じ試行の世界モデルを使い、観測区間内の新着を確かめます。個々の UDP パケットの同一性や別の発行者の識別は検証範囲外です。

## 合成対照の結果（送信記録の初期実装）

基準は #289 の `d6ac656`、実装は [`ea2aa94`](https://github.com/ibis-ssl/Duck/commit/ea2aa94c859a4969cbc5abc4d22308b5bf8fa5d2) です。Linux で .NET SDK 10.0.401／ランタイム10.0.12を使用しました。審判の観測値とソケットを模擬し、得点差判定から送信内容の組み立てまで製品の処理を通しました。

| 条件 | 模擬ソケットでの観測 | 結果 |
|---|---|---|
| 10–8 のまま | `END_GAME` の本文を1回送信 | `ScoreDifference`、記録ありで完了1件・不明0件 |
| 初回応答後の再確認で10–8 → 11–8 | 送信0回 | 見送り1件。その後の `POST_GAME` は得点差終了の証拠から除外 |
| `FORCE_START` 取り消し、`END_GAME` 送信例外 | それぞれ1回呼び出し、再試行0回 | それぞれ不明1件。元の例外を呼び出し側へ返す |

上2行は記録なしでも同じ送信回数と終了理由でした。既存の古い UDP・試合状態・操作候補の拒否も通過しました。集計例は合成 JSON で完了、見送り、複数の不明、二重送信、配列欠落を確認しました。

- AppHost を Release でビルドし、既存の依存 DLL と SDK の C# コンパイラーを使って関連4クラスを抜き出し、VSTest と xUnit で465件成功・失敗0件・スキップ0件。内訳は `RefereeDriverFixtureTests` 134件、`RefereeDriverNetworkAdapterTests` 32件、`WindowsDevelopmentMatchTests` 242件、`PostGameTransportTests` 57件です。
- 当時のクラウド全体コンパイルは終了コード137で停止したため、これは関連4クラスの隔離結果です。初回の隔離実行では試験用設定ファイルが不足して13件失敗しました。同じ DLL に AppHost 出力の `Fixtures` と設定を加えた後の結果を上記に記録しています。

通常の開発環境での再検査は以下のコマンドを使います。

```sh
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj -c Release --filter 'FullyQualifiedName~RefereeDriverFixtureTests|FullyQualifiedName~RefereeDriverNetworkAdapterTests|FullyQualifiedName~WindowsDevelopmentMatchTests|FullyQualifiedName~PostGameTransportTests'
```
