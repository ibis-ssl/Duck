# 得点差終了の送信記録（#237）

[前回の得点差終了](https://github.com/ibis-ssl/Duck/issues/237#issuecomment-7607479270)と別の試行の終了後通信を合算することはできません。#289 の標準 Windows 試合の追加観測（`DUCK237_POST_GAME_TRANSPORT=1`）に、試合中の送信結果を加えます。通常の試合では結果ファイルの形式を変えません。

## 現行の得点検証入口での Windows 試走（2026-12-23 JST）

[公開コミット `9ba35ff5`](https://github.com/ibis-ssl/Duck/commit/9ba35ff594a1668665a888dc894e780a9f18b9d9) を FA780 で前後半45秒に設定して1回検証しました。Run は `local-20261223T092819Z-1dc41fa262b0445fbe24fb070788f139` です。青10–黄8で製品の `END_GAME` がローカル送信完了1件・結果不明0件となり、準備時の STOP より新しい `POST_GAME` を受信。同じ試行で Vision → ibis Tracker → Crane → 次の Vision がそろい、終了コード0、試行専用のコンテナ・ネットワーク・ボリューム残存0件でした。[手順と結果 JSON の読み方](../Testing/issue237-windows-score-verification.md)を参照してください。

## 以前の Windows 標準試走（2026-12-18 JST）

[`fa81acc` の同一試走の記録](https://kero-todo-sync-pilot.ableisle37.chatgpt.site/todo?view=board#work-todo-7a176e40-4af7-403d-8093-d6c61cb224bd)です。専用審判で0–8から10–8に設定した後、青8番のゴールで11–8になりました。

| 確認箇所 | 同じ試走の結果 |
| --- | --- |
| 得点差終了 | 前半残り34.84秒の `STOP` で製品が `END_GAME` を1回送信。新しい `POST_GAME` を受信 |
| 終了後の通信 | Vision → ibis Tracker → Crane → 新しい Vision の順で同じ試走中に観測 |
| 終了と片付け | 終了コード0、試走専用資源の残留0。同一公開版の関連回帰191/191成功 |

12月18日時点では、自然得点だけでの得点差終了と、その後の main を統合した版の試走は未確認でした。

## 何を数えるか

#217 の終了判定と送信は変えず、#238 の再確認付き送信の分類を使います。起動時の記録は時計が進むと凍結するため、その後の送信は同じ `windows-match-result.json` の `guardedSends` に分けて記録します。

| 製品の再確認付き送信が返した結果 | `localSendOutcome` | 読み方 |
|---|---|---|
| `true` | `send_completed_locally` | ローカルで送信完了。GC が受理した証明ではない |
| `false` | `send_skipped_after_socket_recheck` | 初回応答後の再確認で見送り。送信回数に加えない |
| 取り消し／例外 | `send_canceled_outcome_unknown`／`send_failed_outcome_unknown` | 送信前の例外も安全側で結果不明に含め、元の例外を返す |

`commandName` は GC の操作名、`resultAtUtc` は呼び出しから戻った時刻です。実際に送信した瞬間や GC 側の時計とは区別します。記録は重複を除かず、試合中の再確認付き操作をすべて対象にします。

## 同一試行での確認

以下は **集計のみ** の例です（jq 1.7、シェルで実行）。ファイルや配列が欠けている場合は、未送信や不明ゼロと読み替えません。

```sh
jq '
[.startDiagnostics[], .lateKickoffActions[], .guardedSends[]] as $all
| {runId, sourceCommit, status, cause: .termination.cause,
   endGameCompleted: ([.guardedSends[] | select(.commandName == "END_GAME" and
                        .localSendOutcome == "send_completed_locally")] | length),
   endGameSkipped: ([.guardedSends[] | select(.commandName == "END_GAME" and
                      .localSendOutcome == "send_skipped_after_socket_recheck")] | length),
   unknown: ([$all[] | select(.localSendOutcome | endswith("_outcome_unknown"))] | length),
   pending: ([$all[] | select(.localSendOutcome == "send_in_progress")] | length),
   postGamePacket: .postGameTransportEvidence.referee.postGamePacketTimestamp}
' windows-match-result.json
```

1. 対象の試行 ID・コミット・実行イメージを照合し、`status = passed`、得点が 10 対 8 などの適格条件、`termination.isSuccess = true`、`cause = 1`（`ScoreDifference`）を確認します。時計満了や理由不明は対象外です。
2. `endGameCompleted = 1`、`unknown = 0`、`pending = 0` を確認します。不明と進行中は、起動・期限後の記録も含めて数えます。見送りと再送を混同しません。
3. 直前の得点 STOP より新しい `POST_GAME` を審判記録で照合し、#289 の `postGameTransportEvidence` と終了時のパケット時刻が一致すること、終了後の Vision → ibis Tracker → Crane → 後続 Vision を同じ試行で確認します。試合中に例外があっても送信記録だけが残る場合があり、送信記録だけでは合格になりません。
4. 同じ Docker Engine の試行専用プロジェクト全体で、停止済みを含む資源の片付けを確認します。所有が判別できない資源は操作しません。

今回の追加は観測のみです。試験用審判の隔離設定や得点操作を製品に組み込んではいません。

## Windows での得点差終了（計時修正前）

**得点差終了を確認しました。終了後の Crane 受信は未確認です。** [`3fe2a75`](https://github.com/ibis-ssl/Duck/commit/3fe2a7542eea8626d62f8c7c1a18d29f0fa5be05) の試行 `local-20261217T071017Z-017dc595a7294743a722aa312bfa695c` を標準 Windows 試合（各60秒・休憩2秒）で1回実行しました。専用 GC への補助操作は前半進行中の得点設定2回（青–黄 0–0 → 0–8 → 10–8）だけです。

| 同じ試行の記録 | 確認結果 |
|---|---|
| 前半残り39.678秒 | 10–8 で GC が STOP。製品の `END_GAME` はローカル送信完了1回。起動2件・期限後0件・再確認付き1件を通して結果不明・進行中・見送りはすべて0件 |
| MCAP の `/match/referee` | 同じ審判・両チームの 10–8。最終 STOP → 初回 POST_GAME → 製品が確認した POST_GAME のパケット時刻は 1797491507092230 → 1797491507097064 → 1797491508532005 µs。終了理由は `ScoreDifference` |
| 初回 POST_GAME の後 | 録画に Vision 1,236件・ibis 264フレーム（1427〜1690）。結果 JSON の `finalTracker` は1541 |
| 終了後の観測 | [中継と Crane の時計の照合](https://github.com/ibis-ssl/Duck/blob/3fe2a7542eea8626d62f8c7c1a18d29f0fa5be05/Testing/Duck.Testing.AppHost/PostGameTransport.cs#L106-L111)で停止。終了コード1、`postGameTransportEvidence` なし。受信がなかったという証明ではない |
| 後始末 | 10サービスの実行イメージを照合。専用コンテナ・ネットワーク・ボリューム・イメージ残存0件。試行前の他のコンテナ、ネットワーク、ボリュームは不変 |

原本を照合するときの SHA-256：

- `windows-match-result.json`（全イメージ ID は `runningImages`）: `1ffa471c94461ab0893d22d7e604a93412da49e7c837732ba71c256d87f904b2`
- `match-capture.mcap`（69,327,583 バイト）: `b3dd7e40b393bbcc930239bed56eb7683d7686c8bcb8d30d12e042eb2ed3a50f`

## Crane の受信を測る時計の修正

通信のネットワークを共有していても、コンテナ間で同じ時刻名前空間を使うとは限りません。ibis の観測後に **Crane コンテナ内** で単調時計を読み、同じコンテナの世界モデルを取得してから、もう一度そこで時計を読みます。時計は既存イメージの `/usr/bin/perl` と `Time::HiRes` で Linux の `CLOCK_MONOTONIC` を読みます。時計が読めない場合、途中で時刻名前空間が変わった場合は不合格です。中継の時計や壁時計に代替しません。

[試行時の Crane](https://github.com/ibis-ssl/crane/blob/a2e3aefdb58123ed88fbe24ba327e0186aa1fe75/crane_world_model_publisher/src/world_model_data_provider.cpp#L391-L407) は、新着の Tracker 受信を処理した周期だけ受信・解析の印を付けます。最新の受信時刻が観測開始より後で、解析と[公開直前の記録](https://github.com/ibis-ssl/crane/blob/a2e3aefdb58123ed88fbe24ba327e0186aa1fe75/crane_world_model_publisher/src/world_model_publisher.cpp#L115-L140)までが観測区間に収まる必要があります。利用可能の表示や Vision だけの周期では合格にしません。

| 試合を起動しない対照 | 結果 |
|---|---|
| 同じ Crane イメージ（`sha256:07bde37bc10b43232a4c7d0490b658f6d947bfbe499b683e072158a7ffd0aa75`）をネットワークなしで使用 | 新しい時計2回の間に C++ の `steady_clock` が入ることを10/10件確認。別々の実行で読んだ両境界と観測シェルの時刻名前空間も一致 |
| 保存済み世界モデル3本。名前空間と境界だけを模擬 | 別試行 [#217](https://github.com/ibis-ssl/Duck/pull/217) の受信時刻 443578183824 ns は開始をその1 ns 前にすると採用、1 ns 後または別時計では拒否。#217 の最後と今回の最初は Vision 始まりのため不採用。5/5件が期待どおり |
| Windows 関連4クラス | 464件成功・1件失敗。失敗は Linux 専用の中継コマンドを Windows で起動する既存試験。試験と同一の DLL を隔離した Linux で実行すると従来コマンドの出力0バイト、記録付きは送信完了3バイト。両方とも終了コード0 |

これは計測の検証です。**この計測対照には試合を含めていません。** この時計修正後の試合は12月18日の記録です。 別試行の世界モデルを今回の受信証拠に足すことはできません。また、観測区間内の新着を確認するもので、個々の UDP パケットの同一性や別の発行者まで証明するものではありません。

## 合成対照の結果

基準は #289 の `d6ac656`、実装は [`ea2aa94`](https://github.com/ibis-ssl/Duck/commit/ea2aa94c859a4969cbc5abc4d22308b5bf8fa5d2) です。Linux で .NET SDK 10.0.401／ランタイム 10.0.12 を使用しました。審判の観測値とソケットだけを模擬し、得点差判定から送信内容の組み立てまでは製品の処理を通しました。

| 条件 | 模擬ソケットでの観測 | 結果 |
|---|---|---|
| 10–8 のまま | `END_GAME` の本文を1回送信 | `ScoreDifference`、記録ありで完了1件・不明0件 |
| 初回応答後の再確認で 10–8 → 11–8 | 送信0回 | 見送り1件。その後の `POST_GAME` を得点差終了と推定しない |
| `FORCE_START` 取り消し、`END_GAME` 送信例外 | それぞれ1回呼び出し、再試行なし | それぞれ不明1件。元の例外を呼び出し側へ返す |

上2行は記録なしでも同じ送信回数と終了理由でした。既存の古い UDP・試合状態・操作候補の拒否も通過しました。集計例は合成 JSON で完了、見送り、複数の不明、二重送信、配列欠落を確認しました。

- AppHost を Release でビルドし、既存の依存 DLL と SDK の C# コンパイラーを使って関連4クラスを抜き出し、VSTest と xUnit で **465件成功・失敗0件・スキップ0件**。内訳は `RefereeDriverFixtureTests` 134件、`RefereeDriverNetworkAdapterTests` 32件、`WindowsDevelopmentMatchTests` 242件、`PostGameTransportTests` 57件です。
- クラウドの全体コンパイルが終了コード137で止まったため、上記は全件 CI の結果ではありません。初回の隔離実行では試験用設定ファイルが不足して13件失敗しました。同じ DLL に AppHost 出力の `Fixtures` と設定を加えて再実行した結果です。

通常の開発環境での再検査：

```sh
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj -c Release --filter 'FullyQualifiedName~RefereeDriverFixtureTests|FullyQualifiedName~RefereeDriverNetworkAdapterTests|FullyQualifiedName~WindowsDevelopmentMatchTests|FullyQualifiedName~PostGameTransportTests'
```
