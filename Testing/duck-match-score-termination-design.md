# 試合自動テストの得点差による終了

## 目的

通常の前半・後半が対象です。残り時間があり、先行チームが10点以上を取り、2点以上の差がついたときは、審判が提示する終了候補を試合自動テストが選びます。得点差で終わった試合と、後半の時計が満了して終わった試合は、結果を分けて記録します。

## 10対8になったときの流れ

後半に残り時間があるとき、青が9対8からもう1点取って10対8になったとします。青は10点に達し、黄との差は2点です。「先行チームが10点以上、かつ2点差以上」という得点条件を両方満たす例です。

試合自動テストの `RefereeDriver` は、得点後の停止指令を審判UDPで受け取ります。そこで終了を決めるのではなく、管理APIからも両チームの得点と試合状態を取得して、UDPの内容と照合します。両方が一致し、審判が有効な終了候補を出していれば、送信の直前に同じ条件をもう一度確かめます。条件が変わっていなければ、終了指令を一度だけ送ります。

同じ後半でも、残り時間があり10対9なら、先行チームは10点に達していますが、差が1点なので終了候補を選びません。9対0なら、差は十分でも先行チームが10点に達していないため、同じく得点差では終了しません。

## 送信直前の確認から試合終了まで

図は、接続前にUDPと管理APIを取り直し、終了候補を選べると再判定したところから始まります。送信の直前と終了の確認時には、`WaitForNextAsync` から照合済みの新しい観測を受け取ります。Linuxでは常駐の `RefereeObservationWorker.ObserveAsync` が審判UDPと管理APIを取得・照合するので、呼び出し側はその結果を待ちます。Windowsでは `WaitForNextAsync` の呼び出し内で取得・照合します。

![終了指令の送信と終了確認](duck-match-score-termination-sequence.dio.svg)

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 常駐観測の取得と照合（Linux） | [`RefereeObservationWorker.ObserveAsync`](https://github.com/ibis-ssl/Duck/blob/292a6da012f58c158bf515de8694725bf74661ec/Testing/Duck.Testing.RefereeDriver.Host/RefereeDriverApplication.cs#L213-L221) | 審判UDPと管理APIを継続して取得・照合する。 |
| 照合済み観測の待機（Linux） | [`RefereeApiMatcher.WaitForNextAsync`](https://github.com/ibis-ssl/Duck/blob/292a6da012f58c158bf515de8694725bf74661ec/Testing/Duck.Testing.RefereeDriver/RefereeApiMatcher.cs#L84) | 常駐観測から、前回より新しい照合済み観測が届くのを待って返す。 |
| 観測の取得と照合（Windows） | [`ComposeRefereeObservation.WaitForNextAsync`](https://github.com/ibis-ssl/Duck/blob/292a6da012f58c158bf515de8694725bf74661ec/Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs#L899) | 審判UDPと管理APIを照合し、観測を返す。 |
| 送信直前の照合 | [`ValidateAtSocketBoundaryAsync`](https://github.com/ibis-ssl/Duck/blob/292a6da012f58c158bf515de8694725bf74661ec/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L882) | 送信用WebSocketの初期応答後に照合済みの観測を受け取り、状態・得点・候補を再確認する。 |
| 終了確認 | [`IsConfirmedPostGame`](https://github.com/ibis-ssl/Duck/blob/292a6da012f58c158bf515de8694725bf74661ec/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L1035) | 照合済みの観測から、新しく一致した `POST_GAME` を確認する。 |
| 結果記録（Linux） | [`PersistAsync`](https://github.com/ibis-ssl/Duck/blob/292a6da012f58c158bf515de8694725bf74661ec/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L576) | 成功・失敗の試験結果を保存する。 |
| 結果記録（Windows） | [`PersistResultAndStopAsync`](https://github.com/ibis-ssl/Duck/blob/292a6da012f58c158bf515de8694725bf74661ec/Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs#L230) | 成功・失敗の試験結果を保存する。 |

指令を送れただけでは試験を成功としません。Linux・Windowsともに、同じ試合の新しいUDPと管理APIが、試合の段階・指令・状態・両チームの得点で一致することを確認します。新しい `POST_GAME` を確認し、終了後の通信確認にも通ったら成功です。得点欠落を許す条件は、次節の時計満了に限ります。

保護付き送信では、UDPのローカル受信時刻とAPIの各フレーム解析時刻を、同じ単調時計で送信境界まで個別に確認します。Windowsではこれに加えて、SSL Game Controller仕様の送信時刻 `packet_timestamp`（UNIXマイクロ秒）もローカルUTCと照合し、未来の時刻または5秒を超えて古い時刻なら送信しません。UDPの送信元時計とWindows/Docker実行環境のUTCが同期している必要があります。ずれが5秒窓を超える場合は保護を解除せず、送信を見送ります。

## 送信と記録の判断

### 得点差で終わるとき

10対8、8対10、10対0はいずれも得点条件を満たします。ただし、得点やチームの情報が欠けている、情報が古い、得点が食い違う、または候補が無効なら、終了指令は送りません。管理APIの `goals: null` は得点欠落です。不正な型や整数の範囲外の値があれば、観測そのものを無効とします。

終了候補は、管理APIの継続操作一覧（`gcState.continueActions`）で確認します。同じ候補の種類が `END_GAME`、対象チームが `UNKNOWN`、状態が `READY_MANUAL` で、実行を妨げる項目がないことが必要です。候補を選んだときから両チームの得点が変わっていないことも、送信前に確認します。たとえば10対8が10対7へ訂正された場合は、どちらの得点も終了条件を満たしますが、今の送信は止め、次の判定で改めて選びます。

`matchState.nextCommand` は終了候補の確認には使いません。通常再開の `FORCE_START` は別の処理です。送信前に、審判UDPの次指令と、管理APIの試合状態にある次指令の種類を照合します。管理APIの対象チームは `UNKNOWN` でなければなりません。送信の直前に管理APIの継続情報を読み直し、次指令と対象チームが先に照合した試合状態と一致し、有効な再開候補がある場合だけ送ります。

### 後半の時計が満了したとき

UDPで後半の残り時間が0以下だと実測できれば、得点差による終了条件も満たしている場合でも時計満了を優先します。管理APIの表示が丸めで0秒でも、UDPに正の残り時間があれば、時計満了ではなく得点差の条件を判定します。UDPに時計値がなければ、管理APIの0秒だけでは満了とみなしません。

時計満了で有効な終了候補がある場合は、得点が欠けていても終了指令を送れます。ただし、存在する得点の不一致は許しません。実測0以下を根拠に `END_GAME` を送った後に限り、存在する得点が食い違わなければ、得点が欠けたままの `POST_GAME` でも終了を確定します。送信前の得点欠落 `POST_GAME` では、終了を確定しません。

### 結果に残す終了理由

試験側が `END_GAME` を送る前でも、同じ試合の新しい審判UDPと管理APIで `POST_GAME` と両チームの得点が一致すれば、終了を受理します。試験側からは終了理由を特定できないため、`Unknown` と記録します。送信後は、同じ試合の新しい `POST_GAME` を照合してから、送信時の理由を残します。得点差による終了と時計満了は区別して記録します。

## 制限事項

試合時間、ボール配置、審判の継続条件と設定は変更しません。

関連: [Duck #216](https://github.com/ibis-ssl/Duck/issues/216) · [SSL公式競技規則 §4.4.3](https://robocup-ssl.github.io/ssl-rules/sslrules.html)
