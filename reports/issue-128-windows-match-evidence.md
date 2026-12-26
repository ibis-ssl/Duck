# Duck #128｜Windows 試合構成に関する公開実測の整理

## 目的と範囲

本稿は、公開済みの PR #160・#204 と、それらが参照する固定版の起動設定・通信設計に基づき、試合の実測結果を整理するものです。結果ごとに対象コミットと試行を区別し、確認できた範囲と未確認事項を記します。

Issue #128 が扱う A〜F の構成比較全体と、G1 の固定版通信契約の詳細調査は本稿の対象に含めません。構成案と調査範囲は [Issue #128](https://github.com/ibis-ssl/Duck/issues/128)、G1 の一次調査は[固定版ブリッジ契約の報告](https://github.com/ibis-ssl/Duck/blob/f1d8ead6509e8abef7302b2e920b46fb5e2b336a/reports/issue81-bridge-contract-investigation-20261022.md#L66-L77)を参照してください。本稿は Issue 全体の調査完了やクローズを示すものではありません。

## 現行構成について

公開設計では、Windows と Docker の境界を UDP ユニキャストで接続し、Vision と Tracker はそれぞれの環境内でマルチキャストを使います。[固定版の UDP 設計](https://github.com/ibis-ssl/Duck/blob/f1d8ead6509e8abef7302b2e920b46fb5e2b336a/Testing/duck-development-udp-design.md#L9-L27)

現行 Compose 構成では CM4 がネットワーク名前空間を持ち、Simulator などがその名前空間を共有します。この構成は CM4 の既存ループバック通信を利用します。CM4 再作成後の現行版での受入確認は未了です。[CM4 の登録と Compose 条件](https://github.com/ibis-ssl/Duck/blob/f1d8ead6509e8abef7302b2e920b46fb5e2b336a/Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs#L418-L449) · [Compose の共有設定](https://github.com/ibis-ssl/Duck/blob/f1d8ead6509e8abef7302b2e920b46fb5e2b336a/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L352-L355)

## 公開実測

### 2026年11月26日の完走記録

11月26日は、`5be1077` のビルド済み AppHost を Windows で直接起動し、旧DCPの `match` 構成で固定イメージを使いました。Duck RuntimeHost は Docker 内で動作しました。固定設定は前後半各45秒、休憩2秒で、公開コメントには各試行の実測時間の記載はありません。2試合とも `POST_GAME` に達し、2試合目では得点後の青キックオフ、`NormalStart`、時計進行も確認しました。[公開コメント](https://github.com/ibis-ssl/Duck/pull/160#issuecomment-7193099676) · [固定版の起動分岐](https://github.com/ibis-ssl/Duck/blob/5be1077feda43c675e5c6df9b274b201e727b4ba/Testing/Duck.Testing.AppHost/Program.cs#L881-L947) · [固定試合設定](https://github.com/ibis-ssl/Duck/blob/5be1077feda43c675e5c6df9b274b201e727b4ba/Testing/Duck.Testing.AppHost/Fixtures/match/ssl-game-controller-match.yaml#L13-L19)

### PR #160 に記載された前後半各5分の未完了試行

PR #160 本文に記載された別候補の試行は、前後半各5分の設定で前半残り3分47秒、青0–1黄の時点に停止しました。黄の配置後、青の機体がボールに近く、審判が再開を拒否したため、運用者の指示で止めています。完走結果ではありません。この試行を11月26日の2試合や PR #204 の試行と同一扱いにはしません。[PR #160](https://github.com/ibis-ssl/Duck/pull/160)

### PR #204 の完走・配置比較記録

独立再現は各半10秒で実施しました。設定切り替えを比較した各試行の長さは公開本文に記載がありません。センター戻しオフ・公式配置オンの得点例は次のキックオフ前に時間上限に達し、別試行は得点後に再開した後、`NO_PROGRESS` で停止しました。生 Vision による公式指定位置の直接照合は未実施でした。[Draft PR #204](https://github.com/ibis-ssl/Duck/pull/204) · [固定版の起動手順](https://github.com/ibis-ssl/Duck/blob/e6ea2f684d46cb26ed9060879420c1a3fc803605/Testing/README.md#L120-L133)

同じ PR 本文は、修正版の別試行で0–0の完走と診断 MCAP 66件の読み戻しを報告しています。これは診断記録の件数であり、MCAP のファイル容量ではありません。公開手順の得点後センター置き直しの既定値はONです。また、別の複数試行でセンター復帰と再開を観測していますが、観測した各試行の設定値は公開記録から確認できません。これらの観測は、この0–0完走とは別の試行です。[Draft PR #204](https://github.com/ibis-ssl/Duck/pull/204)

### 試験候補 `58600e92` での追加試行

この候補 SHA は Windows 比較試験用の統合候補です。`main` の状態を示すものでも、関連する既存 PR の差分をすべて含む成果物でもありません。第三者が公開情報から独立に確認できるのは、[候補コミットの SHA](https://github.com/ibis-ssl/Duck/commit/58600e92eed95e4173754273e94f66f45fdedc23) と、[公開起動手順にある設定定義](https://github.com/ibis-ssl/Duck/blob/58600e92eed95e4173754273e94f66f45fdedc23/Testing/README.md) です。個別試行の実施、結果、審判観測、読み戻し件数は、実行担当が保存した試験結果・審判の観測・実行後の MCAP 読み戻しに基づく記録であり、公開ログによる第三者の独立確認ではありません。試行 ID は保存結果を識別する値です。ここでは公開されていないログへのリンクや端末固有名を記しません。

公開起動手順では、得点後センター置き直しの既定値はONで、公式のボール配置補助とは独立しています。既定値は各試行の設定値や、実際にボールが戻ったという観測を示すものではありません。表のON/OFFは公式のボール配置補助だけを表します。追加5試行について、保存結果が得点後センター置き直しの設定値を直接示していない行は「未確認」とし、実行時ONや動作成立を既定値から推定しません。

| 尺 | 公式ボール配置補助 | 試行ID | 得点後センター置き直しの保存設定値 | 得点後の実際のボール復帰観測 | 保存された試験結果（停止時点） | その他の観測・審判判断 | 実行後のMCAP読み戻し |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 通常尺 | ON | `local-20261202T172548Z-79e99636ce7e4358af65e7cb2165b967` | 未確認 | 未確認 | 前後半各300秒、休憩0秒、実時間上限30分。未完走。後半の時計は残り3分29秒で停止。 | この試行について停止時点以外の追加観測は記載しない。 | 診断記録456件。 |
| 通常尺 | OFF | `local-20261202T180224Z-9a147ade4e6343b19f8752392ecb7ba8` | 未確認 | 未確認 | 前後半各300秒、休憩0秒、実時間上限30分。未完走。前半の時計は残り4分47.9秒で停止。 | この試行について停止時点以外の追加観測は記載しない。 | 診断記録456件。 |
| 短時間 | ON | `local-20261202T190638Z-53aed0161a094e0d9e6ad196f367af19`、`local-20261202T191943Z-57bf7435f79c4637af80868431dbbad1` | 未確認 | 未確認 | 前後半各45秒、休憩0秒。2試行とも未完走。停止記録は、後半残り約19秒が1件、前半残り約13秒が1件。どのIDに対応するかは確定できない。 | 黄4台と黄8台が別々の観測として各1件記録されている。試行IDとの対応および停止時点との時間的な対応は確定できない。 | 各試行で診断記録81件。 |
| 短時間 | OFF | `local-20261202T185822Z-0f9d6ea43c7c43bba636a4ed76fbc3a0` | 未確認 | 未確認 | 前後半各45秒、休憩0秒。未完走。停止時点の時計値は未確認。 | 距離観測: 目標位置から1.16 m。停止時点との対応は確認できない。審判観測: 競技場外。審判判断: 再開拒否。各観測・判断の同時点性や因果関係は未確認。 | MCAPの内容は未確認。 |

通常尺は2試行とも未完走（0/2）、短時間は3試行とも未完走（0/3）です。停止時点の時計、黄ロボット台数の観測、配置距離、審判の場外観測と再開拒否は、異なる種類の記録として扱い、同時点または因果関係が確認できないものを結び付けていません。表の456件・81件は診断記録の実行後読み戻し件数で、実機上の配置やボール座標の測定値ではありません。読み戻した診断記録からボール座標や Crane の退避指示は確認できません。短時間OFFの MCAP 内容は未確認です。

## まとめと未確認事項

公開記録では、異なる対象コミット・構成のもとで短時間試合の完走、得点後の再開、配置設定の比較がそれぞれ報告されています。これらは別々の実測です。前後半各5分の未完了試行も記録されているため、ここに挙げた結果から現行 `main` の通常尺完走を確認したとはいえません。

試験候補 `58600e92` で追加した通常尺2試行・短時間3試行も、いずれも完走していません。この追加結果は各条件での比較記録を増やしますが、Issue #128 の完了条件を満たすものではありません。A〜F の構成比較と G1 の固定版通信契約の照合、選択肢・互換性・未検証を含む調査報告と次の判断の提示は引き続き未完了です。

11月19日の Crane 未受信については、同一試行内の各通信区間の記録が不足しており、原因は特定できていません。後日の成功試行を当時の原因の説明には使いません。現行版での CM4 再作成後の受入も未確認です。

Issue #128 には、11月19日の未受信を原因特定前に完了扱いしない条件があります。同一起動で Simulator Vision、Duck の受信・復号と Tracker 送信、Docker 内配信、Crane の受信とワールドモデルを照合する証拠は、この追加試行からは得られていません。したがって、その原条件と CM4 再作成後の受入条件は未達のままです。本報告を提出する Draft PR #207 は #128 を閉じず、クローズ済みの #129 を再オープンするものでもありません。

## 根拠一覧

- [Issue #128](https://github.com/ibis-ssl/Duck/issues/128) — A〜F の構成調査課題と全体の調査範囲。
- [G1 固定版ブリッジ契約の報告](https://github.com/ibis-ssl/Duck/blob/f1d8ead6509e8abef7302b2e920b46fb5e2b336a/reports/issue81-bridge-contract-investigation-20261022.md#L66-L77) — 固定版の通信制約。
- [PR #160](https://github.com/ibis-ssl/Duck/pull/160) — 前後半各5分の未完了試行を含む試験背景。
- [PR #160 の11月26日記録](https://github.com/ibis-ssl/Duck/pull/160#issuecomment-7193099676) — 旧DCP `match` 構成での2試合完走と得点後再開。
- [PR #204](https://github.com/ibis-ssl/Duck/pull/204) — 10秒の独立再現、完走試行、診断 MCAP の読み戻し、配置比較の記録。
- [固定版の Windows 起動手順](https://github.com/ibis-ssl/Duck/blob/e6ea2f684d46cb26ed9060879420c1a3fc803605/Testing/README.md#L120-L133) — 起動条件と標準ランチャーの設定。
- [固定版の UDP 設計](https://github.com/ibis-ssl/Duck/blob/f1d8ead6509e8abef7302b2e920b46fb5e2b336a/Testing/duck-development-udp-design.md#L9-L27) — Windows／Docker 境界と各環境内の通信方式。
- [CM4 Compose 登録条件](https://github.com/ibis-ssl/Duck/blob/f1d8ead6509e8abef7302b2e920b46fb5e2b336a/Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs#L418-L449) · [Compose のネットワーク名前空間共有](https://github.com/ibis-ssl/Duck/blob/f1d8ead6509e8abef7302b2e920b46fb5e2b336a/Testing/Duck.Testing.AppHost/ComposeSimulationStack.cs#L352-L355) — 現行 Compose の構成。
