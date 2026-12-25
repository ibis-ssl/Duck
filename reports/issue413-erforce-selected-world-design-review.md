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

## 実装結果

#425の一子に、明示モデルの起動設定、選択専用FIFO、原受信時計と公開時計、比較世界の周期確定、既存UDP配信、選択状態・診断、MCAP v2拡張とCaptureReplayの保存結果再生を実装した。通常の起動時選択はCurrent、配信契機は従来の定期周期のままである。モデル3係数の暗黙採用・通常世界への自動切替・Crane側変更を導入していない。

### 実行結果と検証境界

| 検証 | 実測・結果 | 未確認・別の検証条件 |
|---|---|---|
| SW-01 設定 | 実YAML合成＋DI、整数0・小数係数、明示モデル欠落、非有限・範囲外、到着時配信との不正な組合せを確認。 | 実行中の設定再読込全組合せは正式CI・追加運用試験対象。 |
| SW-02 FIFO | 64/65件、250msと+1論理ns、長い空tick、同カメラ2着・UTC逆行、受信束分離、古世代の送信抑止、75raw中65破棄と復帰の完成録画を確認。実Vision UDP受信ソケットで受信単調時刻と逆行UTC原値を確認。 | 並行負荷の長時間競合試験は未実施。バッファロック内で世代検査と同期送信を直列化する構造と論理境界を確認した。 |
| SW-03 時計・形状 | 正常試料による断絶候補解消、重複を除く3観測・250msの確認、公開原点維持、無効時計、required欠落のwrapper全体棄却を検証。既存比較・形状・時計契約は関連テストに含む。 | 全断絶方向・時間分布、実際の時刻較正と受信不能からの実機復帰は別検証。 |
| SW-04 公開 | 選択時の出力単球・真の原点・visibility未提供・能力、UDP無効/成功/例外、同一tick再送なし、旧観測frameを生成しないことを確認。実UDP9周期のバイトと同じ確定値・保存結果が一致。過負荷復帰の同一source name・UUID、新しいframe番号/公開時刻、球の存在も確認。 | 実際のCraneの受理・world適用は未実施。公式packetの有限性・候補の意味と外部の保持/期限を区別する。 |
| SW-05 録画／再生 | 原入力11件の原bytes/UTC（逆行含む）一致、選択開始control一度、周期9件の公式payload一致、保存再生のCLI出力header＋9件、完全再計算のCLI終了2。別fixtureで75raw中65破棄、世代初期化一度、通常v2完成／再生。変更前の固定Readerを別実行し通常v2 raw1受理、選択v2の開始controlを未知kindとして明示拒否。両方式の未知kind拒否も確認。 | 選択の完全な候補再計算は初版の対応範囲外。実機長時間録画の性能・保存容量、破損全組合せの検証は継続対象。 |
| SW-06 通常回帰 | 関連契約263件成功（選択14、既存249、失敗・skip0）。通常公開のJO5窓＋合成、到着／定期計12ストリーム50,209パケットについて#423固定出力と全ファイルbyte一致。 | 実行はSDK直接コンパイル・関連契約ハーネスであり、正式全Tracker.Tests、Razorプロジェクト全体、公開CIの成功と同一ではない。 |
| SW-07 実ログ負荷 | 選択RuntimeHostの手動単調時計再生でJO5窓22,000周期、21,995確定、初期待機5、処理障害0、過負荷リセット0、待機列最大3件・意図しない受信破棄0。下表参照。 | UDP無効で実入力登録・周期確定を実行した。実時間の入力供給・CPU競合、高カメラ台数、実機、公式元版の同一消費境界、モデル精度評価は別条件である。 |

JO5窓（各4秒助走＋40秒評価を含む全44秒、定期10ms）。受信数はVision検出・Geometryの通常期間と前置Geometryを分けた。比較用標準モデルは .33/.60/.70。処理時間は受信スケジュールを手動時計で与えた同一試行の値であり、スケジューラ待ちや実UDP送信を含む性能保証ではない。

| 窓 | 期間内Vision + 前置 | 周期（確定、待機） | キュー最大 / 破棄 / 初期化 | 最大待機ms | 処理p95 / 最大ms |
|---|---:|---:|---:|---:|---:|
| p10 | 5,757 + 1 | 4,399 / 1 | 3 / 0 / 0 | 9.992 | 0.710 / 111.079 |
| p30 | 5,745 + 1 | 4,399 / 1 | 3 / 0 / 0 | 9.997 | 0.339 / 8.389 |
| p50 | 5,757 + 1 | 4,399 / 1 | 3 / 0 / 0 | 9.995 | 0.275 / 9.488 |
| p70 | 5,758 + 1 | 4,399 / 1 | 3 / 0 / 0 | 9.999 | 0.159 / 1.497 |
| p90 | 5,758 + 1 | 4,399 / 1 | 3 / 0 / 0 | 9.996 | 0.016 / 1.685 |

固定Craneの[送信元選択](https://github.com/ibis-ssl/crane/blob/5388b95785be4fd935b2350b0b74511905e1245b/crane_world_model_publisher/src/world_model_data_provider.cpp#L402-L439)、[追跡出力処理](https://github.com/ibis-ssl/crane/blob/5388b95785be4fd935b2350b0b74511905e1245b/crane_world_model_publisher/src/world_model_data_provider.cpp#L368-L391)、[球選択](https://github.com/ibis-ssl/crane/blob/5388b95785be4fd935b2350b0b74511905e1245b/crane_world_model_publisher/src/world_model_data_provider.cpp#L1184-L1196)を照合した。同UUIDの非空source名変更の拒否、旧送信元が期限内なら新UUID拒否、同一identityの空frame受信による固定更新は区別される。送信元選択記録とフレームゲートでのworld適用は別条件なので、今回の実UDPバイト・復帰試験だけでCrane側の適用を断定しない。別名・別UUIDへの切替等の実Crane対照は未実施である。

### 検証環境

CloudのSDK 10.0.401、既存公式SSL gitlinkに対応する既ビルドProtobuf定義、固定NuGetのGoogle.Protobuf 3.34.1・Fizzy.McapSharp 0.2.0・Celly 1.2.0・YamlDotNet 18.1.0等を使用した。Coreは依存生成を省いたReleaseビルドが成立した。現在の各対象実ソースをC#コンパイラで順次コンパイルし、Core、Configuration.Composition、Duck.Testing.Diagnostics、TrackerConnectionLib、Diagnostics.Mcap、RuntimeHost、SslGameLog、DebugHostの非Razorソース、CaptureReplayを検証した。.NET 10.0.12の参照・共有フレームワークを直接利用した部分があり、既存固定Microsoft.Extensionsパッケージの正式復元とすべてのプロジェクトビルドを代替したとは扱わない。正式復元はCloudの資源制約で中断したため、同一固定ソースの正式CIとレビューを次のゲートにする。実機、公式AutoRef再実行、Crane変更、公開は本検証に含まない。

固定CodexSkill KCS0043アナライザーは変更した製品ソースの直接コンパイルに適用し、新規ファイルと今回変更した宣言の指摘0を確認した。従来からある未変更宣言への指摘と分けている。通常12streamの最終再実行も全ファイルのSHA・byte一致を確認した。
