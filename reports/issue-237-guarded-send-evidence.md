# 得点差終了の送信記録（#237）

[前回の得点差終了](https://github.com/ibis-ssl/Duck/issues/237#issuecomment-7607479270)と別の試行の終了後通信を合算することはできません。#289 の標準 Windows 試合の追加観測（`DUCK237_POST_GAME_TRANSPORT=1`）に、試合中の送信結果を加えます。通常の試合では結果ファイルの形式を変えません。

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

今回の追加は観測のみです。試験用審判の隔離と得点操作は含みません。正式な Windows 試走とその後始末は未実施です。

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
