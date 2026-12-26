# 得点後のボールを中央へ戻す試験（#280）

[#203](https://github.com/ibis-ssl/Duck/issues/203) のうち、Windows 標準試合で得点後に**ボールだけを中央に戻す**補助です。審判のキックオフ条件や、正規の配置指令は変えません。

## 再配置を含む Windows 標準試走（2026-12-18 JST）

[統合版 `2c501eee` の試走記録](https://github.com/ibis-ssl/Duck/pull/280#issuecomment-7818521461)です。前後半各45秒、ハーフ間2秒、カメラ2台・ノイズあり。得点と、最初の中央到達後のボール離脱は試験用に発生させました。

| 段階 | 同じ試合で確認したこと |
| --- | --- |
| 得点後の停止 | 青1–0で `STOP #8`。最初の配置後、生 Vision で中央から18.8 mmを観測 |
| 同じ停止で再離脱 | 審判が中央から1.96 mと報告し、再開を保留 |
| 2回目の配置 | 同じ停止中にボールだけを再配置。46.4 ms 後、生 Vision で中央から20.6 mmを観測 |
| 再開と完走 | 黄のキックオフ準備、`NORMAL_START`、審判の3秒期限で `RUNNING`。残り時計は33.330→30.309→25.086秒。青1–0で `POST_GAME`、終了コード0 |

録画は入力5系統、179,913,999バイト。試走専用の資源は残っていません。自然得点、機体のキックによる再開、実機および空のキャッシュからのイメージ取得は未確認です。[統合版の自動CI](https://github.com/ibis-ssl/Duck/actions/runs/50137719826)では .NET テストが成功しました。

[子PR #372の公式審判を使った閉域比較](https://github.com/ibis-ssl/Duck/pull/372#issuecomment-7817749023)では、1回のみの版は3/3試行で再離脱後に停止し、再配置版は3/3試行で2回の再離脱から回復しました。中央が空くまで事前に待つ方式は採用していません。

---

**以下は再配置を入れる前の記録です。** 比較のため、初回配置だけだった[固定版 `cb72999e`](https://github.com/ibis-ssl/Duck/commit/cb72999edd7177ccc96ccd5dad82c041998e450b) の時点の記述を残します。

## 旧候補の FA780 標準試走（2026-12-18 JST）

候補 `9284bc5f`（main `6416caea` 統合）を使い、前後半各45秒、ハーフ間2秒、カメラ2台・ノイズありで実施しました。標準配布のシミュレーターと審判のまま、青1–黄0で試合時計満了・`POST_GAME`、終了コード0。得点はこの試走だけの GC の通常の Goal 操作で設定し、得点後に続行・開始・機体移動を指示していません。前半に試験由来で出した別の GOAL は提案に留まり、得点にはなりませんでした。

| 青の得点確定から | 同一試合で確認したこと |
| --- | --- |
| 直後（後半残り31.859秒） | GC が青1–黄0を確定、`STOP` |
| 3.140秒 | Duck がボールだけを中央へ1回送信。48.25 ms 後、カメラ0が `(-22.49, 0.48) mm` で観測 |
| 5.905秒 | GC が黄のキックオフを準備 |
| 8.201秒 | GC が `NORMAL_START` |
| 11.215秒 | GC が `RUNNING`。試合残り28.844秒、キックオフのアクション残り **−0.014秒** |

この試行で中央への復帰とその後の試合進行は確認できました。ただし **ロボットのキックで再開したとは判定していません**。`NORMAL_START` から3.014秒で行われた切り替えは、[GC v3.20.3 のキックオフ時間切れ処理](https://github.com/RoboCup-SSL/ssl-game-controller/blob/v3.20.3/internal/app/engine/process_tick.go#L50-L62)と一致します。前回の `b42a91ba` では中央に達した球が再び離れて停止しており、一度の完走を恒久的な解決とは扱いません。

Run ID は `local-20261217T153700Z-9c5f468cf14f42b4b2c3649ff226f838`。録画は177,809,745バイト、SHA-256 は `e1612dc4bfd3300ca66046dfd2501376ffa6014bd04ad0dc74f4da6c5e75c87e`。MCAPの添付 `goal-center-observations.json` は送信・中央の生Vision観測・準備・開始を同じ行で結び、GCの状態履歴（ID 37–43）は時計と開始理由の確認に使いました。標準のイメージは差し替えていません。イメージは削除していないため、空のキャッシュからの取得は未検証です。

## 旧候補の対象外と残っていた確認

| 項目 | 状態 |
| --- | --- |
| ロボットのキックによる再開 | 未確認。この旧候補では試験用に得点を入力し、審判の3秒の制限時間で再開 |
| 中央に戻した後の再離脱 | 同じ `STOP` では再送しない。再び離れた場合の自動再配置はこのPRに含めない |
| 中央が空くまで送信を待つ | 下記の閉域試験で比較したが、標準の Windows 試合には未実装。両チームの実測を一度に読む追加試験は、固定依存の取得が HTTP 502 で失敗したため未実施 |
| 場外配置の独立設定 | 旧候補の対象外。現行版には #204 から独立設定を集約 |

録画の試走証拠は読み戻しましたが、再生画面・音と実機は未確認です。このPRだけで #203 は閉じません。

## 旧案 #204 の得点後の履歴

2026-12-12 の旧試走 `local-20261212T001118Z-0aa15e725e5443faa720dee0e3a6490b` の GC 履歴で、同じ停止中に得点が更新されました。得点した瞬間だけを見ると、その後の中央待ちを見落とします。

| 履歴 ID | 試合の状態 |
| --- | --- |
| 56–58 | プレー中から `HALT` へ。青が得点し、0–0から1–0に変化 |
| 59–63 | `STOP`、指定位置は中央、次は黄のキックオフ |
| 64–66 | 黄のキックオフ準備、`NORMAL_START`、プレー再開。時計は残り約92秒から約89秒に減少 |

これは旧試走の履歴であり、今回の版の実試合結果ではありません。GC の履歴だけでは送信による位置の変化は分からないため、[録画の判定](../Testing/Duck.Testing.AppHost/WindowsGoalCenterRecording.cs)では Vision と審判 UDP を別々に確認します。録画を読み取るのは試合後です。

## 実装と確認

#203 の配置補助は、中央戻しと正式配置を別設定にしました。正式配置は現行の審判 UDP と Game Controller 応答を照合する方式を維持し、補助を切ったときだけ自動送信を止めます。[担当交代の #246](https://github.com/ibis-ssl/Duck/pull/246) と、通常ハーフで既に扱う直接フリーキック前の配置の条件は変更していません。旧 #204 が対象を広げたペナルティ前・キックオフ前の正式配置や診断の変更は、#203 の範囲ではないため移していません。`STOP` 中に審判が明示する手動配置は従来どおりです。下記の旧試走は現行版の Windows 確認ではありません。

[中央戻しの判定](../Testing/Duck.Testing.AppHost/WindowsGoalCenter.cs)は、得点が確定した `HALT` から直後の `STOP` へ進むケースと、最初に `STOP` で得点が見えるケースを扱います。正式配置のための次の指令を先読みせず、通常の観測ループで中央待ちが続いたときだけ送信します。[設定と確認箇所](../Testing/duck-development-udp-design.md#得点後のセンター戻し)

初期候補の Windows では関連試験527件が成功し、main `6416caea` 統合後は **563件成功、失敗・スキップなし** でした（.NET SDK 10.0.405）。Windows で実行できない Linux 専用の転送 CLI の試験1件は、下の手順では選択から外しています。

- [審判系列](../Tracker/Tracker.Tests/WindowsDevelopmentMatchTests.cs)：試験用の審判パケットと GC 応答を本番の読み取り処理に通しました。青・黄の得点、得点訂正、中央の座標欠落、指令変更、配置の優先を確認しました。送信内容はボールだけです。中央戻しの有効・無効どちらでも、場外配置、担当交代、両者失敗後の再配置を確認しました。
- [録画](../Tracker/Tracker.Tests/WindowsMatchMcapArchiveTests.cs)：試験用の Vision と審判パケットを録画処理で変換し、MCAP の添付を読み戻しました。中央を観測せず再開、中央を観測しても再開しない、別指令に切り替わる、時計が進まない場合を区別しました。開始前・開始時刻・開始後の中央観測、正式配置直後の観測、送信前の最新撮影（100秒）より古い撮影（97・98秒）が遅れて届くケースは、行を入れ替えても同じ結果です。古い撮影の後に新しい撮影が2回届けば中央観測を記録し、1回だけなら記録しません。修正前の8件の誤判定を再現し、修正後にこの20ケースが通ることと、元の審判・Vision の行と順序が変わらないことを確認しました。
- [設定](../Tracker/Tracker.Tests/AppHostYamlTests.cs)：旧設定での既定値、明示的な上書き、不正な値の拒否、対象外構成での無効化を確認しました。

### 送信完了より先に審判が進む場合

ボールを動かす要求を送ってからローカルの完了時刻を記録するまでに、審判が次へ進む場合があります。過去の録画の受信間隔を使った合成試験で、正式配置が完了の2 ms前、中央の観測が完了の約21 ms後でも、修正前は中央到達に含めていました。この版で実試合中に起きたという証拠ではありません。

追加の変換試験12件では、正式な配置指令と試合開始を完了の2 ms前、同時、1 ms後、中央観測より後に置き、行順も反転しました。送信判断時の `STOP` より新しい同じ GC の通知は、送信完了前でも確認します。一方、中央観測に使う Vision は送信完了後、開始や別の指令より前に限ります。古いパケット、古い指令番号や指令時刻、別の GC は境界にしません。修正前は12件中6件が失敗し、修正後は正順・逆順ともすべて通りました。試合制御は変更していません。

```powershell
$testFilter = @(
    '(FullyQualifiedName~WindowsDevelopmentMatchTests&FullyQualifiedName!~LegacyControlOptionStaysSilentWhileEvidenceOptionWritesPlacementReceipt)'
    'FullyQualifiedName~AppHostYamlTests'
    'FullyQualifiedName~WindowsOfficialPlacementHandoffTests'
    'FullyQualifiedName~WindowsMatchMcapArchiveTests'
    'FullyQualifiedName~WindowsMatchRecordingTests'
    'FullyQualifiedName~WindowsMatchVisionSettingsTests'
    'FullyQualifiedName~RefereeDriverFixtureTests'
    'FullyQualifiedName~CraneFixtureSettingsTests'
    'FullyQualifiedName~SimulatorBallPlacementFixtureTests'
    'FullyQualifiedName~MatchTerminationAcceptanceTests'
    'FullyQualifiedName~WindowsGoalCenterSnapshotTests'
) -join '|'

dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --no-restore -m:3 `
    -p:DuckHostRuntimeProfile=true -p:WarningsAsErrors=CS0105 --filter $testFilter
```

統合時に重複した `using Microsoft.Extensions.Configuration;` をテストから1行だけ除きました。上の再確認コマンドは重複 using（CS0105）のみをエラーとし、同じ重複を見逃さないようにします。警告対処では、試合処理もテストの内容も変えていません。

## 旧候補の Windows 標準試走：中央から再び離れて停止

`b42a91ba` で各45秒、ハーフ間2秒の試走を1回行いました。試合専用 GC の通常の Goal 操作を使い、中央から約2.44 m離れていたボールを動かさず、青の得点を確定させました。自然得点ではありません。

| センター戻しの送信完了から | 確認したこと |
| --- | --- |
| 0 ms | `STOP #14`、青1–0。Duck はボールだけを中央へ戻す要求を1回送信 |
| +51 ms | 両カメラの撮影9111で、ボールは中央から約22 mm／19 mm |
| +212 ms | カメラ0で黄5がボールから114 mm。接触までは不明 |
| +309 ms / +1,194 ms | カメラ0でボールが中央から150 mm／1 mを超える |
| 終了 | GC はボールが中央から1.91 m離れていると回答。黄キックオフの準備・開始・時計再進行なし。残り29.63秒のまま試合の制限時間に達した |

得点後に2回目の補助や正式配置指令はなく、ロボットを戻す要求も送っていません。録画は確定し、`goal-center-observations.json` には中央観測だけが記録されました。MCAP は330,560,510バイト、SHA-256 は `9ea490631f37313017a4b232feef59107bc6ac2033ff31c014ae65b25c686d19` です。録画が確定したことと、試合を再開できたことは別です。

### 中央が空くまで待つには

試走の生 Vision と Duck の `ibis` トラッカー出力を、同じ撮影時刻で照合しました。固定版シミュレーターの開始時の機体は両チームとも ID 0〜10です。ただし、これは実行中の登録機体を知らせる入力ではありません。

| 元録画のデータ | 中央半径540 mmでの読み方 |
| --- | --- |
| 送信の約949 ms前、`ibis` は22台で最近559 mm。両カメラで同じ撮影を見ると22台で最近531 mm | トラッカー単独では「空いた」と誤判定 |
| 送信の約57 ms前／28 ms前、生 Vision は最近406 mm／374 mm | まだ空いていない |
| 送信2.020秒後、生 Vision は最近541 mmだが21台 | 1台不明なので空いたとは扱えない |
| 送信2.037秒後／2.070秒後、生 Vision は22台・最近552 mm／579 mm。続いて同じ `STOP` の新しい通知を受信 | 空きの候補。すでに補助した試合の録画なので、送信を待てば再開したという証拠ではない |

送信の前3秒〜後12秒で照合した443組のうち、`ibis` だけなら22台すべてが半径外でも、生 Vision では機体の不足や余分な ID のため判定できない組が113ありました。トラッカーは古い観測から予測した位置も出力するため、フレームの時刻が新しくても各機体の実測が新しいとは限りません。GC の「ボールに近い機体」は移動前のボールの周囲を調べるため、中央の空き確認には使えません。

次の小さな変更は、この試走に属する発信元から、**現在の稼働IDすべてと各機体の新しい実測位置**を一緒に取得できるようにすることです。既存の録画入力を再利用するなら、2カメラの同じ撮影と受信元を対応づけ、登録機体が揃わない回は保留します。現在の録画入力には発信元の記録や稼働IDの変更通知がなく、標準試合ではこの判定は未実装です。

入力を追加するなら、シミュレーターが[内部で作っている両チームの実位置](https://github.com/ibis-ssl/framework/blob/a52b6bdecd97a277544dd6f275afbf4483781e12/src/amun/simulator/simulator.cpp#L276-L292)を、試走内で要求したときだけ読み出す方法が考えられます。現行の Ibis フィードバックは1チームの情報なので、そのまま代用はできません。

送信直前に同じ `STOP` の新しい通知を照合し、測定が揃って半径内が空いていればボールだけを1回戻します。審判の同じパケットが録画に2通ずつあったため、新しい通知は件数ではなくパケット時刻の前進で判定します。未送信と確認できた保留だけは次の通知で判定し直し、送信後や結果が不明な場合は再送しません。正式な配置指令や初回配置はこの確認の対象外です。

## 閉じたシミュレーションでの比較（2026-12-16）

**中央を横切る機体を待ってから、ボールだけを1回送る** 方法を試しました。Windows 標準試合の動作はまだ変えていません。これは元の録画の再生ではなく、元の試走で黄5が触れたかどうかも分かりません。

| 得点後の条件 | Goal 操作から送信まで | 送信後の判定 |
| --- | ---: | --- |
| 空き確認なし（3回） | 295 / 294 / 290 ms | 全回で中央を外れ、GC は 1.76 / 1.73 / 1.73 m 離れているとして `BLOCKED`。残り 38.359 / 38.312 / 38.392 秒のまま |
| 全22台を確認（3回） | 1,934 / 1,907 / 1,938 ms | 全回で黄のキックオフ準備 → 開始 → `RUNNING`。残り 38.361 → 35.174 / 38.316 → 35.188 / 38.180 → 34.977 秒 |

各試走で1回だけ送信しました。所要時間は試験側で Goal を入力した周期の先頭から送信呼び出し直前までを測りました。生 Vision はカメラごとにボールが1個の観測だけを使い、両方にある場合は中央に近い方で判定しました。空き確認なしでは送信後253〜277 msで、ボールが半径150 mmを外れる観測が3回続きました。確認ありでは送信時の最短距離が634 / 649 / 607 mmで、キックオフ準備まで同じ離脱はありません。

時計は再開指令から GC の `RUNNING` を確認するまでの残り秒数です。再開しない場合は送信の12秒後に GC の回答と時計を確認しました。試走ごとにノイズが異なるため、同じ入力を再計算した比較ではありません。

### 何を待ったか

[試験専用の読み取り](../Tracker/Tracker.Tests/GoalCenterSnapshot.cs)は、機体の指令や GC の規則に介入しません。ロボットを追加・除去しない閉域で、両チームの ID 0〜10 を固定しました。

1. 同じ送信元のカメラ0と1から、撮影時刻・フレーム番号が同じ2枚を取ります。両方に映る機体は中央に近い方を使い、欠測や予測値で穴を埋めません。
2. 最初の `STOP` の時点で見た撮影よりも新しく、両カメラの受信がその後で、最初の受信から100 ms以内のものだけを使います。22台が揃い、すべて中央から540 mmを超えるまで待ちます。距離と時間はこの試験の仮値です。
3. その後に届いた同じ `STOP` と GC の回答を [#280 の判定](../Testing/Duck.Testing.AppHost/WindowsGoalCenter.cs) に通します。中央待ちが続くときだけ送信し、以降の進行は GC に任せます。

### どう再現したか

- Duck `734f0a8` の `WindowsDevelopmentMatchInputs.PrepareFixture`（45秒、陣地反転、準備3秒）、`TrackerEngine`（sim）、`WindowsOfficialOutPlacement` を使用。公式 GC v3.20.3 と公開 simulator-cli `c7a7f7d`、カメラ2台、`Realistic` で実行しました。
- [Crane #1607 の試合構成](https://github.com/ibis-ssl/crane/blob/70e45a6c4f7fbd05faff7b545927c40d7c2fd4f7/docker/match-vs-tigers/docker-compose.yaml#L1-L36)に合わせ、[送信用の直列化](https://github.com/ibis-ssl/crane/blob/70e45a6c4f7fbd05faff7b545927c40d7c2fd4f7/crane_sender/include/crane_sender/robot_packet.h) → ID別65バイト → [CM4 `cb33ccca`](https://github.com/ibis-ssl/Orion_CM4/blob/cb33cccad854efe522dc6496f834dfa8ce8e8b4d/cm4/bridge/cm4_sim.cpp) の受理カウンタ → 715バイトの5番枠（モード3）→ 黄5の CRC 正常な戻りと生 Vision の移動を照合しました。6試走で黄5の送信数と最終受理カウンタの合計はともに1,828、CRCを照合した戻りは14,524件です。機体番号は先頭バイトではなく受信ポートで区別します。`7df3d65` は単一ポート版です。
- 初回の `RUNNING` 後、ボールを中央から2.44 m離し、黄5に中央を横切る目標 (+0.25, +0.25) m を設定。黄5が中央の500 mm以内に入ると青の Goal 操作を行い、850 ms後に目標を (−1, 0) m に戻しました。両条件とも同じ目標を使い、空き確認の結果は機体への指令に渡さず、得点後の `STOP` は約250 ms間隔で確認しました。目標値は試験用で、Crane の AI ではありません。
- 閉域 Linux では GC の審判 UDP を受信できず、[公式 CI 接続の Referee](https://github.com/RoboCup-SSL/ssl-game-controller/blob/8050f232c3130323bbd91d1d3d56e9553506c8e4/internal/app/gc/gc.go#L68-L86) を受信処理に渡し、別に WebSocket で状態を照合しました。得点後に続行指令を注入していません。`NORMAL_START` に続く `RUNNING` は準備時間満了によるもので、ロボットのキック成功は検証していません。
- [読み取りの回帰試験](../Tracker/Tracker.Tests/WindowsGoalCenterSnapshotTests.cs)24件を含む関連551件が成功（失敗・スキップ0）。Linux、SDK 10.0.401、`-m:1` で、当時の関連試験に中央空き判定の試験を加えて実行しました。ビルド警告38件（追加2ファイルは0件）、シミュレーターのデータ処理1 ms超の警告32件がありました。

### 閉域試験と標準構成の違い

標準の [simulator-cli と CM4](../scripts/start-duck-simulation.cs#L3038-L3039) は `a52b6bd` と `d7a2e07c` です。閉域試験の `c7a7f7d` と `cb33ccca` とは異なるため、閉域試験の結果を標準構成での確認には使えません。また、登録変更や別の発信元を排除できない場所で、この固定22台の判定を使うことはできません。

試走専用のネットワークと機体の所有範囲を事前に確かめます。以下は占有確認のみで、既存の中継やコンテナを停止しません。

```powershell
$endpoint = docker context inspect desktop-linux --format '{{.Endpoints.docker.Host}}'
if ($LASTEXITCODE -ne 0 -or $endpoint -ne 'npipe:////./pipe/dockerDesktopLinuxEngine') { throw 'Docker Desktop の接続先を確認してください' }
docker --context desktop-linux ps --no-trunc --format '{{.ID}} {{.Names}} {{.Image}} {{.Ports}}'
$ports = @(59800,18082,10020,11003,11010,11011,11012,12345,12346) + (10300..10302) + (12400..12410) + (50100..50110)
Get-NetUDPEndpoint | Where-Object LocalPort -In $ports | Select-Object LocalAddress,LocalPort,OwningProcess
Get-NetTCPConnection -State Listen | Where-Object LocalPort -In $ports | Select-Object LocalAddress,LocalPort,OwningProcess
```

空きポートだけでは独立性は保証できません。既存の中継・試合の所有者、イメージの版、マルチキャストの混入を確認できない場合は開始しません。

## 録画で区別できる指令の境界

固定版の GC ソースでは、[配置先だけを書き換える処理](https://github.com/RoboCup-SSL/ssl-game-controller/blob/9b0765fe7a07a55124f6ee957d4559348462d227/internal/app/statemachine/change_placementpos.go#L5-L8)があり、同じ `STOP` の指令番号・時刻で座標だけが変わり得ます。録画の添付はこの変更を別指令として扱いません。指令時刻だけが変わる `NORMAL_START` も別指令として扱いませんが、固定版の GC は[番号と時刻を一緒に更新する](https://github.com/RoboCup-SSL/ssl-game-controller/blob/9b0765fe7a07a55124f6ee957d4559348462d227/internal/app/publish/messagegenerator.go#L88-L110)ため、通常の通知で後者が起きる経路は見つかっていません。
