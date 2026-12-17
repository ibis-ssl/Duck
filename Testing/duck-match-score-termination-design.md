# 得点差で試合を終える条件

通常の前半・後半で時間が残っていても、**どちらかが10点以上、かつ2点差以上**なら、Duck の試合自動テストは試合終了を要求できます。
得点だけでは終了しません。試合が停止中（`STOP`）で、Game Controller（GC）が終了操作を許可していることも必要です。

| 青対黄 | 得点による判定 | 理由 |
| --- | --- | --- |
| 9対0 | 続行 | 青が10点に届いていない |
| 10対9 | 続行 | 1点差しかない |
| 10対8 | 終了候補を確認 | 青が10点で2点差 |
| 9対11 | 終了候補を確認 | 黄が11点で2点差 |

## 10対8で停止してから終了するまで

1. **得点を照合する**
   Duck の `RefereeDriver` が審判の UDP 通知と GC の管理 API を読みます。どちらも同じ試合の `STOP` で、青10点・黄8点を示すことを確認します。
2. **終了候補を選ぶ**
   GC が提示する操作一覧（`gcState.continueActions`）から、チーム指定なし（`UNKNOWN`）で実行可能（`READY_MANUAL`、阻害要因なし）の `END_GAME` を探します。次の審判指令（`matchState.nextCommand`）とは別です。
3. **送信直前に再確認する**
   試合状態・得点・終了候補を読み直し、条件が変わらなければ `END_GAME` を一度送ります。たとえば10対7に訂正されたら、点差が十分でも送信を見送り、新しい得点で判定し直します。
4. **終了を確認する**
   同じ試合の新しい `POST_GAME` を受け取り、青・黄それぞれの得点が審判 UDP と管理 API で一致することを確認します。試験の合格には、終了後の通信確認も必要です。

![送信直前の再確認から終了結果の記録まで](duck-match-score-termination-sequence.dio.svg)

## 結果の読み方

試合の終了理由と試験の合否は別です。Windows では `windows-match-result.json` の `termination.cause`、Docker では `match-result.json` の `terminationCause` を確認します。合否はどちらも `status` に残ります。

### 試合終了を確認できた場合

| Windows | Docker | 終了理由 |
| --- | --- | --- |
| `1` | `ScoreDifference` | 残り時間があるうちに得点差で終了を要求した |
| `2` | `ClockExpiry` | 後半の時計が満了したため終了を要求した |
| `0` | `Unknown` | Duck が終了を要求する前に新しい `POST_GAME` を確認し、青・黄それぞれの得点が審判 UDP と管理 API で一致した |

**時計と得点差が同時に条件を満たした場合は、後半の時計満了を優先します。**
例えば10対8で管理 API が残り0秒を示しても、UDP に残り時間があれば得点差で判定します。UDP に時計の値がなく、管理 API の表示だけが0秒の場合は満了と断定しません。前半の時間切れは次の段階へ進む合図です。

### 試験の時間上限に達した場合

`3`（`MaximumDuration`）は、試合終了を確認できないまま監視を打ち切ったことを示します。試合の終了理由ではありません。

## 制限事項

- 得点差での終了には、両チームの情報と得点が必要です。古い情報、得点の欠落（`goals: null` を含む）や不一致では送信しません。不正な型や範囲外の値は読み取り失敗として扱います。
- 後半の残り時間が UDP で0以下と確認できた場合に限り、得点が欠けていても終了を要求し、その後の `POST_GAME` を受理できます。取得できた得点の不一致は許容しません。
- Windows では、UDP の送信時刻（`packet_timestamp`）が未来か、5秒を超えて古い場合は送信を見送ります。GC と実行環境の時計を合わせてください。

<details>
<summary>図と実装の対応</summary>

Linux では常駐処理が UDP と管理 API を照合し、Windows では観測のたびに取得して照合します。送信直前まで、UDP の受信と API の各応答の解析からの経過時間をそれぞれ単調時計で確認します。

| 処理名 | 関数名 | 短い説明 |
| --- | --- | --- |
| 常駐観測の取得と照合（Linux） | [`RefereeObservationWorker.ObserveAsync`](https://github.com/ibis-ssl/Duck/blob/1b64afb15f9f7baf9c2ff04959cf0b47e64739b9/Testing/Duck.Testing.RefereeDriver.Host/RefereeDriverApplication.cs#L214-L222) | 審判UDPと管理APIを継続して取得・照合する。 |
| 照合済み観測の待機（Linux） | [`RefereeApiMatcher.WaitForNextAsync`](https://github.com/ibis-ssl/Duck/blob/1b64afb15f9f7baf9c2ff04959cf0b47e64739b9/Testing/Duck.Testing.RefereeDriver/RefereeApiMatcher.cs#L86) | 常駐観測から、前回より新しい照合済み観測が届くのを待って返す。 |
| 観測の取得と照合（Windows） | [`ComposeRefereeObservation.WaitForNextAsync`](https://github.com/ibis-ssl/Duck/blob/1b64afb15f9f7baf9c2ff04959cf0b47e64739b9/Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs#L1666) | 審判UDPと管理APIを照合し、観測を返す。 |
| 送信直前の照合 | [`ValidateAtSocketBoundaryAsync`](https://github.com/ibis-ssl/Duck/blob/1b64afb15f9f7baf9c2ff04959cf0b47e64739b9/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L999) | 送信用WebSocketの初期応答後に照合済みの観測を受け取り、状態・得点・候補を再確認する。 |
| 終了確認 | [`IsConfirmedPostGame`](https://github.com/ibis-ssl/Duck/blob/1b64afb15f9f7baf9c2ff04959cf0b47e64739b9/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L1221) | 照合済みの観測から、新しく一致した `POST_GAME` を確認する。 |
| 結果記録（Linux） | [`PersistAsync`](https://github.com/ibis-ssl/Duck/blob/1b64afb15f9f7baf9c2ff04959cf0b47e64739b9/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L576) | 成功・失敗の試験結果を保存する。 |
| 結果記録（Windows） | [`PersistResultAndStopAsync`](https://github.com/ibis-ssl/Duck/blob/1b64afb15f9f7baf9c2ff04959cf0b47e64739b9/Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs#L453) | 成功・失敗の試験結果を保存する。 |

</details>

関連: [Duck #216](https://github.com/ibis-ssl/Duck/issues/216) · [SSL公式競技規則 §4.4.3](https://robocup-ssl.github.io/ssl-rules/sslrules.html)
