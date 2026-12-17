# 指令を受け取った機体が、実際に動いたかをどう見分けるか

**採用するのは Crane 向け通知の比較記録。速度を切り替える処理はまだ採用しない。**
手順は[機体通知の取り出し方](../Tracker/Tracker.CaptureReplay/README.md#crane-に届く機体通知を指令と見比べる)を参照。

[最初の短縮試合](issue-307-match-command-comparison.md)で、指令を使うと停止への追従は 40 → 4 ms に改善した。
一方、指令と違って機体が動けない場面では、誤速度が続いた最長時間が約 32 → 192 ms に延びた。
同じ目標を新しい番号で送り続けると、指令は新しいままになる。**指令の経過時間だけでは、壁に押し付けられていると判定できない。**

## 何を記録できるか

| 受信する情報 | 実機の機体基板から CM4 経由 | 試合シミュレーターから CM4 相当経由 |
|---|---|---|
| 届いた時刻 | 受信側で記録した時刻。測定時刻ではない | 同左 |
| 指令の応答 | 機体の主基板が最後に受理した指令番号。位置制御では CM4 が作った指令 | 指令とは独立の自走番号 |
| 速度 | Orion は車輪と機体の向きによる推定。空転でずれる | 無線応答のキャッシュ。同じ値のまま通知が続くことがある |
| 床センサー | Orion は変位の差と品質。差に時間の除算がないので速度に換算しない | 同じ位置に別の値が入る旧形式もある。取り出さない |

- [実機の送信処理](https://github.com/ibis-ssl/G474_Orion_main/blob/239eb218f52fff1f7682f5dd4971ea96c6199284/Core/Src/ai_comm.c#L30-L84)と[車輪・床センサーの計算](https://github.com/ibis-ssl/G474_Orion_main/blob/239eb218f52fff1f7682f5dd4971ea96c6199284/Core/Src/odom.c#L18-L102)を確認した。
  [床センサー](https://github.com/ibis-ssl/G474_Orion_main/blob/239eb218f52fff1f7682f5dd4971ea96c6199284/Core/Src/main.c#L1118-L1123)は CAN 0x241 の受信時、[車輪](https://github.com/ibis-ssl/G474_Orion_main/blob/239eb218f52fff1f7682f5dd4971ea96c6199284/Core/Src/main.c#L1184)は制御周期で更新する。
  [制御 500 Hz・通知目標 125 Hz](https://github.com/ibis-ssl/G474_Orion_main/blob/239eb218f52fff1f7682f5dd4971ea96c6199284/Core/Inc/management.h#L75-L76)に対し、床側の処理には 20 ms 周期と記載がある。
  [通知](https://github.com/ibis-ssl/G474_Orion_main/blob/239eb218f52fff1f7682f5dd4971ea96c6199284/Core/Src/main.c#L1243-L1265)の送信周期番号は、床センサーの受信回数ではない。周期は設計値で、実機での実測ではない。
  [Atlas の現行仕様](https://github.com/ibis-ssl/specs/blob/0e213bdb76ef462abf230bcbdfbb7caafc042ccf/common/feedback_packet.md#L116-L141)では車輪から推定した速度は `NaN`（出力時は `null`）。主基板が指令を受理しても、駆動許可や実際の移動を意味しない。
- [Crane の受信処理](https://github.com/ibis-ssl/crane/blob/9b372aeaefc999fd8286d05b0cce7ac2de5ba273/crane_robot_receiver/src/robot_receiver_node.cpp#L55-L145)は、届いた電文がないと前回の値を返す。
  [10 ms ごとの配信](https://github.com/ibis-ssl/crane/blob/9b372aeaefc999fd8286d05b0cce7ac2de5ba273/crane_robot_receiver/src/robot_receiver_node.cpp#L384-L415)は 100 ms 未満なら同じ受信時刻を再利用し、
  [複数電文の集約](https://github.com/ibis-ssl/crane/blob/9b372aeaefc999fd8286d05b0cce7ac2de5ba273/crane_robot_receiver/include/crane_robot_receiver/robot_feedback_aggregation.hpp#L73-L119)では速度を平均する。
  今回は **集約前の通知** を記録した。ROS の配信回数や受信ノードでの採否までは測っていない。
- [試合での速度の更新元](https://github.com/ibis-ssl/framework/blob/a52b6bdecd97a277544dd6f275afbf4483781e12/src/simulator/simulator.cpp#L1094-L1139)は採点用の物理状態と独立ではない。
  [CM4 相当の再配信](https://github.com/ibis-ssl/Orion_CM4/blob/d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a/cm4/bridge/cm4_sim.cpp#L634-L645)を記録しても、実機で測った速度の代わりにはならない。

### 出力の読み方

| JSON の項目 | 意味 |
|---|---|
| `wireNs` / `wireGapNs` | 受信側 pcap の Unix 時刻（ns、文字列）と同じ機体の前回との差（ns）。先頭の差は `null` |
| `sampleNs` | 測定時刻。電文にないため常に `null`。受信時刻を代入しない |
| `source` / `team` | 記録元と色の申告。電文から実機や色が確定するわけではない |
| `sourceBasis` / `sender` | `declared` は申告、`declared+cm4-ip` は申告と規定 IP の一致。送信元を保存。認証ではない |
| `robotId` / `group` / `port` / `machine` | 宛先とポートで照合した機体番号、受信口、実機の機種 |
| `txCycle` / `txAdvance` | 電文の送信周期番号と前回からの差（256 で折り返す）。実機は DMA の送信登録成功で進む。送信完了や受信を示さない。初回の差は `null`。再起動や一周以上の欠落は識別できない |
| `commandEcho` / `simulationCounter` | 主基板が受理した指令の番号とシミュレーターの自走番号。該当しない方は `null` |
| `odomSpeedXMps` / `odomSpeedYMps` | 速度（m/s）。非有限値は軸ごとに `null`。欠測を停止として扱わない |
| `mouseXRaw` / `mouseYRaw` / `mouseQuality` | 実機の床センサー欄の値と品質。単位と更新周期の分からない値は制御に使わない |

実機は[規定の機体 0～10 と CM4 の送信元](https://github.com/ibis-ssl/specs/blob/0e213bdb76ef462abf230bcbdfbb7caafc042ccf/common/system_overview.md#L73-L82)の一致を要求する。
[共通形式](https://github.com/ibis-ssl/specs/blob/0e213bdb76ef462abf230bcbdfbb7caafc042ccf/common/feedback_packet.md#L25-L50)では CRC と機種を照合する。
[旧形式](https://github.com/ibis-ssl/framework/blob/a52b6bdecd97a277544dd6f275afbf4483781e12/src/simulator/ibis_protocol.h#L245-L315)は CRC 欄が固定値 10、速度はバイト 52・56 から始まる。共通形式では 120・124。
旧形式の固定値が偶然 CRC と一致すると、速度 (0.625, −1) が (0, 0)、自走番号 112 が指令応答に見える反例がある。
旧形式にも一致するものは共通形式として受理しない。実際に共通形式であっても、区別不能なら失敗とする。
送信元が同じで共通形式のシミュレーターを実機と誤申告した場合は、通信内容だけでは見破れない。記録時の構成を別に確認する。

実機形式は、合成した pcap を上記コマンドに通して確認した。Orion 0 番の X 速度 1.5 m/s、送信番号 255 → 0、
受信間隔 8 ms と、Atlas 10 番の欠測（`null`）を復元した。送信元違いと CRC 不一致はどちらも終了コード 2 だった。

## 短縮試合で確認したこと

同じ Linux 試合内で、シミュレーター側の撮影・指令・物理位置と、Crane 側の機体通知を別々に記録した。
[試合専用の収集処理](https://github.com/ibis-ssl/Duck/blob/e84cf241764f31d847b8bc6ba908ba2275b09c14/scripts/issue-307-match-capture.sh)で送信元を CM4 相当のアドレスに絞った。[集計方法](https://github.com/ibis-ssl/Duck/blob/e84cf241764f31d847b8bc6ba908ba2275b09c14/.github/workflows/dotnet-test.yml#L2061-L2085)は試走用の枝にのみ置き、本体の CI には含めない。実機の受信確認ではない。
試合を動かす処理は既存の短縮試合版 `fe2e323`。試合後に、親版 `8c8c710` と各列の版の `Tracker.CaptureReplay` へその試合の同じ入力を渡す。親版や候補版で機体を動かした試合ではない。
位置は採点専用、機体通知は診断専用で、どちらも予測には入れていない。

| 項目 | [初版 5560634](https://github.com/ibis-ssl/Duck/actions/runs/49973146382) | [送信元照合後 c46aa05](https://github.com/ibis-ssl/Duck/actions/runs/49974684591/attempts/2) |
|---|---:|---:|
| 黄の機体数 / 受信した通知 | 11 / 219,989 | 11 / 338,239 |
| 番号が 1 進み、前回と速度の両軸が同じ非停止の通知 | 109,673 | 168,897 |
| 送信周期番号の差が 1 以外（初回を除く） | 0 | 0 |
| 同じ機体の受信間隔が 20 ms 以上 | 未集計 | 0 |
| 親版と同じ入力で採点した結果 | 一致 | 一致 |
| 発進 / 減速 / 旋回の遅れ（各 ms、指令なし → あり） | 40 → 24 / 40 → 12 / 40 → 16 | 40 → 判定不可 / 40 → 20 / 40 → 判定不可 |
| 停止の遅れ（指令なし → あり） | 40 ms → 判定不可 | ともに判定不可 |
| 動けないときの誤速度の最長時間（指令なし → あり） | 0 → 128.111 ms | 31.993 → 318.626 ms |
| 位置誤差の二乗平均平方根（指令なし → あり） | 46.334 → 46.246 mm | 95.682 → 95.675 mm |
| 40 ms 以内に 100 mm を超えた出力の移動（指令なし → あり） | 12 → 12 件 | 70 → 70 件 |

修正版の再試走は試合終了まで進んだ。**通知に 20 ms 以上の間隔がなくても、指令ありの誤速度が最長約 319 ms 続く場面があった。**
これは同じ試合内での集計。機体通知の途絶だけで全てを説明するのは難しいが、通知中の速度と誤差を時刻ごとに対応付けた検証ではない。
採点対象 84,414 点の速度誤差の二乗平均平方根は 78.66 → 48.91 mm/s に改善した一方、目標 400 mm/s 以上でも実速度が 80 mm/s 以下で 120 ms 以上続いた区間（1,424 点）では 2.75 → 67.67 mm/s だった。
採点側の通知数 338,250 と Crane 側の受信数 338,239 は別の経路で数えた。連番の飛びは見つからなかったが、先頭・末尾まで 1 対 1 に届いたとは結論しない。

[修正版の初回](https://github.com/ibis-ssl/Duck/actions/runs/49974684591/attempts/1)は、前半残り 14 秒で黄のボール配置（17）に続く停止（18）から進まず、15 分で打ち切られた。
審判の記録は「青 8・7 がボールに近い」「ボールが守備エリアに近い」。機体通知の記録は 1,264,989 件でカーネルでの取りこぼしは 0 件だが、試合後の比較処理を実行する条件を満たさず、採点から除いた。
同じ実装、同じ完走判定で試合のジョブだけを再実行した。

表の「動けない」は目標 400 mm/s 以上で実速度 80 mm/s 以下。発進直後も含み、接触による拘束とは断定しない。この間に速度誤差が 80 mm/s を超えた状態が続く長さを測った。
「判定不可」は遅れの候補を十分に区別できないという意味で、0 ms ではない。出力の移動が初版で最大約 3.9 m、修正版の別の試合で最大約 8.95 m に達した。指令の有無を問わず大きく、再配置・検出・追跡のどこで生じたかまでは特定していない。
受信間隔の 20 ms は集計上の目安。車輪や床の測定値を使ってよい期限ではない。
同じ値は等速移動でも生じるので、**同じ値の件数は古い通知の件数ではない**。
また、番号が進んでも速度を更新した保証はない。[速度が残り得る条件](https://github.com/ibis-ssl/specs/blob/0e213bdb76ef462abf230bcbdfbb7caafc042ccf/pc/simulation.md#L30-L38)を別に確認した。
試走ごとに試合展開が違う。左右の列を性能の優劣として比べない。

## 速度の補助を絞る試行

前案の[補助量を一律に絞る方法・動いたときだけ増やす方法](https://github.com/ibis-ssl/Duck/pull/325)は、追従の悪化や誤速度が残った。
今回は指令なしの推定 A と指令ありの推定 B を両方進め、**移動の裏付けが弱くなった分だけ、出力速度を A に戻す**。
[指令の区切りと 20 ms の期限](issue-300-command-prediction-experiment.md)は ER-Force 由来。以下の比較記録と試行は Duck 独自で、通常のトラッカーには入れていない。

1. 発進直後は判断が難しいので、最初の 80 ms は B を使う。同じ目標を再送しても、この時間は延ばさない。
2. A の指令方向の速さと、A の速さから 160 mm/s を引いた値の大きい方を使う。後者は旋回中の動きを見失わないため。
3. 80 mm/s 以下なら B の割合を 0、200 mm/s 以上なら 1 とし、間は比例配分する。1 回の増減は 0.25 まで。停止指令は B のまま。

**なぜ発進直後に決められないか。** 4 m/s² で 60 ms 加速した機体は 7.2 mm 進み、240 mm/s になる。
静止した機体との中点だけを観測すると、どちらの観測誤差も最大 3.6 mm。指令も撮影列も同じなら推定は一つしか出ず、
少なくとも一方の誤差は 120 mm/s 以上になる。実際に中点の列を 2 カメラ交互で再生すると、親版は 130.91 mm/s を返した。
これは区別できない一例であり、80 ms が最適という根拠ではない。
再現には末尾の `Held` と同じ指令・時刻を使い、雑音を加える代わりに `X = 1000 × max(0, t)²` mm、`Y = 0` とする（`t` は指令開始からの秒数）。60 ms 時点の B の X 速度を読む。

### 同じ撮影列での比較

撮影は 2 台交互に 10 ms ごと、各軸の雑音は標準偏差 4 mm。各場面 100 系列。
指令は 1 ms ごとに登録。比較用の速度補助には指令と撮影から得た推定だけを使い、正解は採点にだけ使った。

| 動けない場面 | 指令なし A | 親版 B | 試行 |
|---|---:|---:|---:|
| 静止。誤差 80 mm/s 超の点数 / 最長 | 3,972 / 160 ms | 9,707 / 610 ms | 4,407 / 160 ms |
| 横へ 80 mm/s で押された。点数 / 最長 | 3,972 / 160 ms | 14,533 / 660 ms | 4,532 / 160 ms |

各行の分母は 20,100 点。指令は前方 1,000 mm/s。最長は連続した点数 × 10 ms で、実試合の測り方とは異なる。

| 速度が変化の半分に達した時刻の中央値（ms） | A | B | 試行 |
|---|---:|---:|---:|
| 発進 0 → 1,200 mm/s | 200 | 160 | 160 |
| 減速 1,200 → 600 mm/s | 100 | 50 | 50 |
| 停止 1,200 → 0 mm/s | 160 | 100 | 100 |
| 直角に旋回 | 260 | 220 | 220 |
| 400 ms 動けず、同じ指令のまま再発進（400 mm/s） | 100 | 90 | 100 |
| 同上（600 mm/s） | 140 | 100 | 110 |

通常の 4 場面では半到達時刻を保てたが、**指令を変えずに動けるようになったときは 10 ms 遅れた**。
通常発進でも速度誤差の二乗平均平方根は 53.6 → 54.7 mm/s。位置や次回の補正状態は変えておらず、閉ループの効果は未確認。
このため速度補助の変更は親版へ取り込まない。

### 補助を一気に戻したらどうなるか

裏付けが戻った瞬間に指令の補助を全量に戻す案も、別の乱数 100 系列で調べた。
400・600 mm/s の再発進は親版と同じ半到達時刻になったが、**低速での遅れと横押し中の速度の急変**が残った。

| 場面・指標 | 親版 B | 比例で戻す | 一気に戻す |
|---|---:|---:|---:|
| 再発進 100 mm/s、半到達の中央値 | 40 ms | 50 ms | 50 ms |
| 再発進 200 mm/s、同上 | 60 ms | 80 ms | 80 ms |
| 再発進 400 mm/s、同上 | 80 ms | 100 ms | 80 ms |
| 再発進 600 mm/s、同上 | 100 ms | 110 ms | 100 ms |
| 横押しで誤差 80 mm/s 超の最長 | 800 ms | 140 ms | 140 ms |
| 横押しで隣り合う出力速度の差の大きさ、99 パーセンタイル | 153.7 mm/s | 144.3 mm/s | 194.0 mm/s |

再現条件は末尾のコードで `seed` を 11000～11099 に変更し、`Restart400` と同条件で目標を 100・200 mm/s にした行も追加する。
「一気に戻す」は重みを更新する行だけ `weight = target > 0 ? 1 : Math.Max(0, weight - 0.25);` に置き換える。
速度差は系列をまたがず、0～2000 ms の 10 ms ずつの変化を 100 系列分並べ、20,000 個中の小さい方から 19,800 個目。
位置の飛びを直接測った値ではない。こちらも採用しない。

次に見るのは、空転もあり得る車輪の速度と、床センサーの変位・品質、撮影がそろって移動を示す時刻。
測定時刻が不明な通知や途絶えた通知で、過去の裏付けを延長しない。欠測を速度ゼロともしない。
実機で独立に測った床上の動きとの比較、遅れの分布、実機の適切な期限は未確認。

<details>
<summary>合成試行の再現（.NET 10）</summary>

親版 `8c8c710` のリポジトリ直下で下記を `motion.cs` として保存し、`dotnet run --file motion.cs -c Release` を実行する。
左から A・B・試行。各列は表の値と速度誤差の二乗平均平方根（mm/s）。中央値は 100 件を昇順に並べて 50 番目。
速度の切替を試すだけで、機体やネットワークは使用しない。

```csharp
#:project ./Tracker/Tracker.Core/Tracker.Core.csproj
using Tracker.Core;

var settings = new TrackerEngineSettings { ReorderWindowNs = 0, MergeWindowNs = 0 };
foreach (var (name, start, xCmd, yCmd, acc, side, release) in new (string,double,double,double,double,double,int)[] {
    ("Start", 0,1200,0,4000,0,0), ("Brake",1200,600,0,6000,0,0),
    ("Stop",1200,0,0,6000,0,0), ("Turn",1200,0,1200,4000,0,0),
    ("Held",0,1000,0,0,0,0), ("Side",0,1000,0,0,80,0),
    ("Restart400",0,400,0,4000,0,400), ("Restart600",0,600,0,4000,0,400)
}) {
    var metrics = new[] { new Score(), new Score(), new Score() };
    for (int seed = 10000; seed < 10100; seed++) {
        var rng = new Random(seed);
        double Noise() => 4*Math.Sqrt(-2*Math.Log(1-rng.NextDouble()))*Math.Cos(Math.Tau*rng.NextDouble());
        var visual = new TrackerEngine();
        var command = new TrackerEngine(TrackerTeam.Blue);
        var dx = xCmd-start;
        var duration = acc == 0 ? 1 : double.Hypot(dx,yCmd)/acc;
        double weight = 1, previous = start;
        int since = -1000;
        foreach (var s in metrics) { s.First = true; s.Run = 0; }
        for (int ms = -400; ms <= 2000; ms += 10) {
            var sec = (ms-release)/1000d;
            var t = Math.Clamp(sec,0,duration);
            var travel = t*t/(2*duration)+Math.Max(0,sec-duration);
            var x = acc == 0 ? 0 : start*sec+dx*travel;
            var y = acc == 0 ? sec*side : yCmd*travel;
            var packet = new SSL_WrapperPacket { Detection = new SSL_DetectionFrame {
                CameraId = (uint)((ms+400)/10%2), TCapture = (1000+ms)/1000d, TSent = (1000+ms)/1000d,
                RobotsBlue = { new SSL_DetectionRobot { RobotId = 0, Confidence = 1, Orientation = 0,
                    X = (float)(x+Noise()), Y = (float)(y+Noise()) } } } };
            TrackedRobotState Read(TrackerEngine e) => e.Update(packet,settings).CommittedFrames.Single().Robots.Single();
            var a = Read(visual);
            var b = Read(command);
            var cx = ms < 0 ? start : xCmd;
            var cy = ms < 0 ? 0 : yCmd;
            var demand = double.Hypot(cx,cy);
            if (previous == 0 && demand > 0) since = ms;
            previous = demand;
            if (ms >= 0) {
                var along = demand == 0 ? 0 : (a.VXMmPerS*cx+a.VYMmPerS*cy)/demand;
                var support = Math.Max(along,double.Hypot(a.VXMmPerS,a.VYMmPerS)-160);
                var target = ms-since < 80 ? 1 : Math.Clamp((support-80)/120,0,1);
                weight += Math.Clamp(target-weight,-0.25,0.25);
            }
            if (ms >= release) {
                var vx = acc == 0 ? 0 : start+dx*t/duration;
                var vy = acc == 0 ? side : yCmd*t/duration;
                double[] weights = [0, 1, demand == 0 ? 1 : weight];
                for (int i = 0; i < weights.Length; i++) {
                    var sx = a.VXMmPerS+weights[i]*(b.VXMmPerS-a.VXMmPerS);
                    var sy = a.VYMmPerS+weights[i]*(b.VYMmPerS-a.VYMmPerS);
                    var s = metrics[i];
                    if (s.First && ((sx-start)*dx+sy*yCmd)/(dx*dx+yCmd*yCmd) >= 0.5) {
                        s.Times.Add(ms-release); s.First = false;
                    }
                    var err = double.Hypot(sx-vx,sy-vy);
                    s.Sum += err*err; s.Count++;
                    if (err > 80) { s.Over++; s.Run++; s.Longest = Math.Max(s.Run,s.Longest); }
                    else s.Run = 0;
                }
            }
            for (int i = 0; i < 10; i++)
                if (!command.TryQueueRobotVelocity(TrackerTeam.Blue,0,(1000L+ms+i)*1_000_000,cx,cy))
                    throw new Exception();
        }
    }
    Console.Write(name);
    foreach (var s in metrics) {
        s.Times.Sort();
        Console.Write($" | {(acc==0 ? $"{s.Over}/{s.Longest*10}" : s.Times[49])} {Math.Sqrt(s.Sum/s.Count):F1}");
    }
    Console.WriteLine();
}
file sealed class Score {
    internal int Count, Over, Run, Longest;
    internal double Sum;
    internal bool First;
    internal List<int> Times = [];
}
```

</details>
