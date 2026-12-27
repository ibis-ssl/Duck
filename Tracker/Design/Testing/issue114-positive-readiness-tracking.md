# DCP 試合で参加サービスの準備を確かめる

Aspire が Docker コンテナを起動する DCP `match` 構成が対象です。対戦 AI、自動審判、記録サービスをそれぞれ確認します。**追跡出力が届いただけでは、AI の移動や自動審判の判定を確認したことにはなりません。** 試合中にしか起きない動作は、試合開始の条件に含めません。

## 試合全体での位置

[試合の開始から終了まで](aspire-apphost-match.md#試合の開始から終了まで)のうち、下図の上2段が対象です。
AppHost は各サービスの状態を `participant-status.json` に書き込みます。[開始時と終了時の判定結果](aspire-apphost-match.md#試合結果を読む)には、その時点で確認できた状態が残ります。

![参加サービスの状態共有から試合開始・終了判定まで](aspire-apphost-match-lifecycle.dio.svg)

## 参加サービスごとの証拠

| 参加サービス | 試合前に確認すること | それだけでは確認できないこと |
| --- | --- | --- |
| 対戦 AI（`tigers-blue`、Sumatra） | Duck が、このコンテナからの追跡出力を新たに復号した | 審判入力を処理したこと、試合中にロボットが動いたこと |
| 自動審判（`autoref-tigers`） | Duck が、自動審判自身のコンテナからの追跡出力を新たに復号した。対戦 AI の出力では代用しない | 自動審判内部のルール判定・提案。起動、`ACTIVE`、登録成功のログだけでは追跡出力も証明できない |
| 記録（`ssl-log-recorder`） | 今回のコンテナの記録で、審判・ビジョン検出・追跡の3種類を完全なレコードとして復号し、それぞれの受信時刻が新しい | 各パケットの送信元。ファイルの作成・更新・サイズ増加だけでは3種類の受信を証明できない |

## 条件と期待結果

コンテナが稼働しているだけでは準備完了になりません。

| 条件 | 期待結果 |
| --- | --- |
| 対戦 AI または自動審判の追跡出力を初めて観測した | 復号件数を基準として記録し、そのサービスはまだ準備中 |
| 同じ試行・コンテナ・ネットワーク・受信世代で送信元を一つに特定でき、新しいパケットの復号で件数が前回より増えた | そのサービスの**追跡出力の準備だけ**が成立 |
| 名前が同じでも送信元 IP が違う、候補が複数ある、世代が変わる、または件数が増えない | 以前の結果を流用せず準備中。観測時刻を読み直し時刻で更新しない |
| 現在の記録ファイルが空でなく、更新時刻が15秒以内。3種類すべてがコンテナ起動以降に受信され、各受信時刻も15秒以内 | 記録サービスは準備完了 |
| 3種類のうち一つが欠ける、コンテナ起動前の記録である、または期限を超える | 記録サービスは準備中 |

追跡出力を確かめる際は、参加サービスと Duck の実行 ID・完全なコンテナ ID・世代と所属ネットワークを観測の前後で照合します。Duck の `/health/vision` が返す送信元別の復号数が判定の根拠です。復号からの経過時間の上限と診断取得・照合にかかった時間を足し、[5秒以内](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Testing/Duck.Testing.Diagnostics/ServiceReceiveDiagnostics.cs#L17-L23)の場合だけ使用します。

記録は形式 `v1` のヘッダー、レコードの長さ、種類、ペイロードと受信時刻を確認します。書き込み途中の `gzip` でも完全なレコードは使えますが、圧縮ファイル全体の完全性は保証しません。1件のデータ部の上限は16,777,216バイトです。

## 実装との対応

- [参加サービスごとの証拠選択](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Testing/Duck.Testing.AppHost/MatchParticipantStatusProjection.cs#L570-L634)、[送信元の一意性と鮮度](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Testing/Duck.Testing.AppHost/TigersTrackerOutputReadiness.cs#L27-L54)、[世代の再照合と復号件数の比較](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Testing/Duck.Testing.AppHost/MatchParticipantStatusProjection.cs#L937-L1014)。
- [記録3種の時刻と1件の上限](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Testing/Duck.Testing.AppHost/SslLogRecordReader.cs#L21-L64)、[試合制御が使う状態の有効条件](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L41-L66)、[開始直前の再確認](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Testing/Duck.Testing.RefereeDriver.Host/MatchControllerWorker.cs#L91-L107)。

## テスト内容

- [別送信元・重複・期限切れを拒否する試験](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Tracker/Tracker.Tests/MatchParticipantStatusProjectionTests.cs#L182-L225)、[記録時刻とファイル情報の境界試験](https://github.com/ibis-ssl/Duck/blob/2cad0838f80011d12e50121f830fcb361732557f/Tracker/Tracker.Tests/MatchParticipantStatusProjectionTests.cs#L404-L416)。試合制御が開始前の不足と終了時の不足をどう扱うかは、[試合結果の設計](aspire-apphost-match.md#試合結果を読む)を参照します。
- 実コンテナでは、片方の出力を止めるとそのサービスだけが未準備になることを確認します。実サービスを実際のネットワークにつないだ状態で検証し、期限切れ時は得られた証拠と理由を残します。模擬通知だけで代用しません。試合中の動作は準備判定の範囲に含めません。[試合全体の受入試験 #50](https://github.com/ibis-ssl/Duck/issues/50)も、勝敗自体を合否条件にしません。

[実装当時の測定結果と未検証範囲](https://github.com/ibis-ssl/Duck/pull/115#issuecomment-6620409061)
