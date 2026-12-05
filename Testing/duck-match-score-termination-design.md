# 試合自動テストの得点差による終了

## 目的

試合中に先行チームが10点以上、かつ2点差以上になった場合は、審判が提示した終了候補を選択する。時計満了による終了と区別して試験結果を記録する。

## 判定と確認

判定は試合自動テストの `RefereeDriver` が行う。得点後に審判から停止指令を受け、その時点の得点と試合状態を審判の管理APIに照合する。

| 入力例 | 試験側の動作 |
| --- | --- |
| 通常の前半または後半の得点後、10–8、8–10、10–0 | 両チームの得点と試合状態が一致し、審判が有効な終了候補を提示した場合にだけ一度選択する。 |
| 残り時間あり、9–0または10–9 | 得点差による終了を選択しない。 |
| 得点差による終了で得点またはチーム情報が欠落、受信情報が古い、得点が食い違う、候補が無効 | 早期終了を選択しない。APIの `goals: null` は得点欠落として扱い、不正な型や整数範囲外の数値は観測全体を無効にする。 |
| 後半の時計満了 | 審判UDPで残時間0以下を実測した場合は、得点が欠けていても既存の時計満了による終了を選択する。管理APIが秒丸めで0秒を返しても、UDPの残時間が正なら得点差を判定し、得点条件も成立する場合は時計満了を優先する。UDPの時計値が欠落し、管理APIが0秒の場合は満了とみなさない。 |

![終了指令の送信と終了確認](duck-match-score-termination-sequence.dio.svg)

図は接続前に審判UDPと管理APIを取り直して再判定した後から示す。送信直前と送信後の終了確認では、`RefereeDriver` は観測担当の `WaitForNextAsync` から、審判UDPと管理APIを照合した観測を受け取る。

新しい `POST_GAME` を確認し、終了後の通信確認にも通ったときに試験を成功とする。

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 観測の取得と照合 | Linux の [`RefereeApiMatcher.WaitForNextAsync`](https://github.com/ibis-ssl/Duck/blob/292a6da012f58c158bf515de8694725bf74661ec/Testing/Duck.Testing.RefereeDriver/RefereeApiMatcher.cs#L84)、Windows の [`ComposeRefereeObservation.WaitForNextAsync`](https://github.com/ibis-ssl/Duck/blob/292a6da012f58c158bf515de8694725bf74661ec/Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs#L899) | 審判UDPと管理APIを照合し、観測を返す。 |
| 送信直前の照合 | [`ValidateAtSocketBoundaryAsync`](https://github.com/ibis-ssl/Duck/blob/292a6da012f58c158bf515de8694725bf74661ec/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L882) | 送信用WebSocketの初期応答後に照合済みの観測を受け取り、状態・得点・候補を再確認する。 |
| 終了確認 | [`IsConfirmedPostGame`](https://github.com/ibis-ssl/Duck/blob/292a6da012f58c158bf515de8694725bf74661ec/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L1035) | 照合済みの観測から、新しく一致した `POST_GAME` を確認する。 |
| 結果記録（Linux） | [`PersistAsync`](https://github.com/ibis-ssl/Duck/blob/292a6da012f58c158bf515de8694725bf74661ec/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L576) | 成功・失敗の試験結果を保存する。 |
| 結果記録（Windows） | [`PersistResultAndStopAsync`](https://github.com/ibis-ssl/Duck/blob/292a6da012f58c158bf515de8694725bf74661ec/Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs#L230) | 成功・失敗の試験結果を保存する。 |

### 送信条件

- 得点差による終了では両チームの得点が存在し、選択時から得点が変わらずUDPと管理APIで一致し、かつ `gcState.continueActions` に `END_GAME` / `UNKNOWN` / `READY_MANUAL` が阻害項目なしで含まれるときだけ送る。どちらも終了条件を満たす得点への訂正でも、現在の送信試行は止めて次の判定周期に回す。
- 実測0秒で有効な終了候補がある時計満了では得点の欠落を許すが、存在する得点の不一致は例外にしない。UDP時計が正のままAPIが0秒に丸めた場合は時計満了とみなさない。
- `matchState.nextCommand` は終了候補の判定に使わない。通常再開の `FORCE_START` は、送信前の再判定でもUDPの次指令と管理APIの次指令・担当チームが一致するときだけ選ぶ。

### 終了の確認

- LinuxとWindowsの両方で、同じ試合の新しい審判UDPと管理APIが段階・指令・状態・両得点で一致することを確認する。
- 実測残時間0以下で時計満了の `END_GAME` を送信した後に限り、存在する得点が食い違わなければ、得点が欠けたままでも終了を確定する。送信前の得点欠落 `POST_GAME` では終了を確定しない。
- 自身の `END_GAME` を送信する前に得点が揃った `POST_GAME` を受信した場合は従来どおり終了を受理するが、終了理由は `Unknown` とする。自身の送信後に受け取った `POST_GAME` では、送信時の終了理由を記録する。得点差による終了は時計満了とは別に集計する。

## 制限事項

試合時間、ボール配置、審判の継続条件と設定は変更しない。

関連: [Duck #216](https://github.com/ibis-ssl/Duck/issues/216) · [SSL公式競技規則 §4.4.3](https://robocup-ssl.github.io/ssl-rules/sslrules.html)
