# ER-Force周期世界の選択公開・設計レビュー

対象は親PR #417（基準 `2aba50e0dd54ba5fc9c4dd4eaa2761475e3e05d6`）の次の一子。現行の周期世界への比較接続は #421/#422/#423 で確認済み。本書は実装前の選択理由と検証計画であり、試行・実装の完了報告ではない。

用語：FIFOは先入れ先出しの待ち行列。実Statusは固定AutoRefの実行から収録した受信入力・内部R（受信時刻）と世界出力。選択周期公開結果は選択世界の確定時刻・番号・世代・公式payload・送信成否を保持する値。録画開始marker（制御イベント）は、その録画で適用された世界とモデル・開始世代を識別する記録である。

## 目的と判断

従来の定期周期（既定10ms）とその設定を維持したまま、起動時にER-Forceと同じモデルを目指した比較世界を明示選択できるようにする。選択した世界の確定結果を実際のUDP配信、状態・診断表示、録画に利用する。通常の既定、既存起動方法、送信先、名前・UUID、既存録画とその再計算は維持する。実物理モデルの採用値と実機運用の採否は今回の設計から独立した判断である。

| 案 | 利点 | 欠点・判断 |
|---|---|---|
| 既存Engine/Coordinator内で起動時に選ぶ（一つの世界を利用） | 比較世界の受信・周期確定・公式変換を再利用、出力と記録の帰属が一貫 | 受信FIFO、状態と記録の結果境界を追加する必要。採用。 |
| 通常Engineを常時走らせ、シャドー比較のwireだけ差し替え | UDPだけなら変更が短い | 最新状態、通知、録画が別世界のまま。計算も二重になる。見送り。 |
| 既存TrackerFrameに選択世界を詰め替える | 読み取り側を変えずに見える | 未設定visibility/qualityを数値に偽装し、単球・旧通知も混同する。公式TrackerWrapperPacketを公開値として利用する。 |
| 録画v3全面刷新 | 型区別が容易 | 新旧互換の負担と既存channelの変更が広い。今回見送り。 |
| v2にchannelだけ追加 | 変更が少ない | 旧Readerが未知channelを無視し、誤った通常世界の再計算を可能にする。見送り。 |
| v2選択開始controlと周期channel追加 | 通常v2を保持、実際の選択・配信結果・原データを同一MCAPで確認できる | 選択拡張の再生には対応Readerが必要。同じ候補状態の再計算は履歴不足のため初版対象外。採用。 |

## 設計書

- [起動設定・受信／周期・リセット・図](../Tracker/Design/RuntimeHost/tracker-publication-modes.md#追跡世界の選択)
- [内部／公開状態・wire契約](../Tracker/Design/Core/Details/tracker-architecture-contracts.md#er-force周期世界を選択した場合)
- [比較部品の接続・世界所有権](../Tracker/Design/Core/Details/tracker-architecture-estimation.md)
- [録画v2追加契約／互換表](../Tracker/Design/DebugHost/match-recording-design.md#er-force周期世界を選択した録画)

## 変更範囲と型の境界

以下は実装で固定する名前・責務の案。実際の既存型・正当な失敗結果に合わせて最小調整し、同じ目的の別レイヤーや公開切替APIを増やさない。

| 境界 | 既存入口の変更・追加候補 |
|---|---|
| 設定 | RuntimeHostOptions、RuntimeTrackerOptions、RuntimeHostYaml、RuntimeTrackerConfigurationResolver、RuntimeHostServiceCollectionExtensions。起動時の `TrackerWorldMode { Current, ErForce }` と各プロファイルの `ErForceBallModel(RollingDeceleration, XyDamping, ZDamping)` を解決し、Coreの `TrackerRuntimeResolvedOptions`（選択設定がnullならCurrent）、Cloner、Comparerへ渡す。実行中の選択変更を追加しない。 |
| 受信 | RuntimeVisionReceiverService、RuntimeVisionPacketBuffer、RuntimeHostOperationLoop。選択時だけ連番つき `(packet, receiveMono, receiveUtc, generation)` のFIFOと明示欠落理由を保持。周期の束を取り出す、通常経路の振舞いはそのまま。 |
| Core | TrackerEngineのWorldComparison partialに選択受信・周期確定入口（例 `ReceiveSelectedWorld(packet, elapsedNs)`、`AdvanceSelectedWorld(elapsedNs)`）を追加。既存ErForceWorldComparison.EnqueueReceived／AdvanceReceivedCycle／UpdateGeometry、比較出力変換を使用。受理結果・時計のリセット境界を最小限明示する。旧Engine.Updateの通常追跡は選択時に実行しない。 |
| 調停・配信 | TrackerCoordinatorとDispatch。選択時の受信結果は真正な登録/制御のみ、`PublishPeriodicWithResult()`で選択結果を返す。既存voidのPublishPeriodicを委譲入口として残し、通常経路の副作用・戻り値の既存契約を維持。既存ITrackerPacketPublisherへ確定公式パケットを渡す。 |
| 公開 | `PublishedTrackerOutput` 相当の読み取り専用値（公式payload、周期/フレーム、内部・公開時刻、世代、送信結果）。TrackedSnapshotStore/TrackedSnapshot/RuntimeVisionDiagnosticsHttpServiceが同一結果を読む。旧TrackerFrameが存在するように装わない。選択の未確定・正常・リセット・障害を状態として区別。外部表示がvisibilityの未設定を0として扱う場合だけ既存表示境界を修正する。 |
| 録画 | RuntimeMatchRecordingSession、RecordingMcapWriter/Reader、必要な既存記録・再生検査型、CaptureReplayCommand。選択開始controlと周期出力を既存MCAPに追加し、既存6channel・通常再生を維持。保存した公式周期結果を直接再生する。原入力を旧世界で再計算しない。 |

通常のフィルタ、ボール・機体の推定式、既存の比較APIの既定値、外部プロトコルの独自拡張、別形式のログ追加、シミュレータ・Crane側の変更、実機導入をこの子の変更範囲に含めない。

## 完了条件・検証行列

既存Contractテスト・正式.NET CI、選択の実配信・実録画を機能単位で検証する。既存仕様に対する回帰と、選択モードの新しい機能を分けて記録する。

| ID | 実行条件 | 合格条件 |
|---|---|---|
| SW-01 設定 | RuntimeHostYamlTests／TrackerConfigurationBindingTestsなどに、現行YAML、ErForceの定期/到着、未知値、係数欠落・NaN/∞・負値/倍率外・単精度外、不正直接設定、整数0と小数0.0、実行中変更を追加 | 省略＝通常既定、正規明示選択のみ起動、3係数0も診断として指定可能。既存起動・配信先維持、選択変更は適用値を保って再起動案内。 |
| SW-02 FIFOと過負荷 | RuntimeVisionReceiverDiagnosticsTddTests／RuntimeHostOperationLoopTests等で制御可能な時計と実受信。1束の同cam2着、Geometryのみ2着、同単調時刻、UTC逆行、周期通知と受信通知の競合、束取り出し直後の到着、録画制御の登録と周期の分離、64/65件、古さ閾値同値/+1論理ns、実時計最小刻み、長tickで空、処理中の再超過・送信確定競合 | 正常束の入力順・payload・単調受信時刻・件数に欠落なし。受信通知では世界進行0回、atomic detach後・同lockで照会時刻確定。同一tick世界照会1回、64件まで受理、超過/古さ超過で破棄理由・世代を記録、TOCTOU競合では超過先なら旧世代未送信、送信先なら既送取消なし。処理済prefixの順と未処理suffixの各一意なcontextを照合。空tickは失効を進める。再初期化後の正常検出と校正で自動復帰。 |
| SW-03 時計・Geometry | ErForceWorldComparisonTests／PeriodicPublicationTests.RobotClock等で必須欠落、正常Geometry＋時計不正、同cam逆行、完全・不完全同寸校正、寸法/ゴール変更、±100ms時計ずれ、3件/250ms前後、正常を挟む・逆方向・範囲外・250ms超空白・同cam重複、範囲外longと演算overflow、過負荷後／寸法変化後の原点、欠測・再捕捉 | wrapper全体/検出のみの棄却区別、候補と最新完全校正の保持、既存寸法条件に限るGeometryリセット。断絶確定/過負荷で内部原点を再対応、寸法変化だけでは維持。途中候補の無条件resetなし、無効検出のみ拒否＋正常Geometry適用。配信時計/番号単調、同tick重複も不正な未来観測も0。 |
| SW-04 実公開 | 実UDP loopback＋RuntimeHost、同一周期確定値・read-side・録画のprotobufを比較。単球・原点・空・無設定visibility・非有限・負高さ、UDP無効/失敗/成功・世代抑止、旧方式反証。既存固定Craneの通常先頭・練習複球選択、真の原点、空リスト送信、未送信をwire/受信側契約のfixtureで分離 | 選択された一つの世界の同一バイト、成功・無効・例外・世代抑止を区別。無効/例外でも確定値を状態・録画に保存、抑止ならpayloadなし。外部消失を内部状態のみから保証しない。無設定は不明、原点を削らず、内部非有限/負高を外へ出さない。能力は固定元の公式意味。通常の複球・従来の通知を維持。旧世界を新規計算せず、選択の状態・通知・録画は確定結果のみ。 |
| SW-05 録画 | RuntimeMatchRecordingTests／RuntimeMatchRecordingReviewRegressionTests／TrackerDiagnosticsMcapReaderTests／CaptureReplayTests。通常v2、選択v2の新旧Reader、録画途中開始/終了とUTC逆行前後に同じfixtureで受信・録画、admission競合、破棄原入力、control/update結果の一対一、周期結果/欠落/重複/不整合、実録画の再生、raw抽出、UDP無効/失敗/世代抑止 | 通常v2は旧・新Readerとも可、選択v2は旧Readerで新controlを明示拒否、新Readerで保存周期をそのまま再生。録画対象全rawのpayload/元UTC値一致かつ欠落なし、選択録画の連続記録時刻は開始終了境界内。通常v2の元規約維持。非採用に偽orderなし。開始markerは一度、reset理由/世代も一度ずつ、prefix/suffixの対応と送信成否を照合。選択の完全再計算は対象外理由と保存再生を案内し、通常再計算・SSL/帰還ログを維持。 |
| SW-06 回帰・実ログ | 既存239関連契約、12ストリーム50,209パケットの通常出力バイト照合および公式lint・Release/CI。JO5窓・2024陽性の既存比較証拠と固定入力を再利用し、選択Hostの実受信を短いUDP試走で検証 | 通常の既存入力/設定/公開バイト差0。既存同一実Status比較の精度を退行させない。選択Hostは同じ周期確定値と公開/録画が一致。公式実Statusと10ms通常運転の位相を混同せず、実機の物理真値や完全一致と主張しない。 |
| SW-07 受信余裕 | 同じ保存済み6窓、1/2/4camや機体数増加の制御負荷で測定。周期処理時間・待機時間・FIFO高水位、意図しない欠落、reset数、メモリを保存 | 既存観測母集団の通常負荷では意図しない欠落0。64件・待機閾値の境界を正しく処理し、超過時は確定状態を混在させない。想定外負荷を隠さず件数・時系列を記録する。実機性能は別ゲート。 |

実装後は新規・変更C#宣言の日本語XML summaryと固定CodexSkillのKCS0043（新規指摘0）、対象プロジェクトRelease、関連契約、通常・独立レビュー、親PRをbaseとした子の正式CIを確認する。選択動作の検証・証拠保全ができた段階でその一子を親へ集約する。初版の通常既定を自動変更することはこの子の完了条件ではない。

## 設計値の根拠と制約

既存公式Statusの内部受信Rを整数nsで走査した容量根拠はJO28,780と2024短窓696 wrapperの計29,476件。10/100/250msの最大件数3/16/37件、250ms最大18,302B、単一payload最大964B。内部時刻の±1ns fixtureは整数論理時計、実時計の精度は別に記録する。64件の初期上限と待機閾値の検証根拠であり、他のカメラ台数・遅いCPU・負荷・周期の性能を既測定とは扱わない。SDKの既存依存に脆弱性警告が出たが容量の計数は実行済みであり、今回の設計で製品依存は変更していない。

固定モデルの配布設定は .26/.69/.43、従来比較の標準モデルは .33/.60/.70。固定実行の実効モデルは未測定である。[時計整合](issue413-erforce-first-flight-replay-investigation.md)・実バッチ同条件の一致はモデルを選ぶ根拠と区別する。比較対象3係数0は診断用の明示プロファイルとして可能とし、自動設定の根拠にしない。運用採用は実機・設定の測定と独立レビューが必要。
