# Duck #128: Windows 標準試合の参加者構成候補

基点: `1db72b3d11c0621178c84fac825c9f89893fd6d9`  
作業枝: `codex/issue128-windows-participants-prototype`  
範囲: ローカル設計・構成検証候補。既存 PR #180、イメージ pin、試合時間、CM4 実装は変更しない。

## 現状の根拠

- `scripts/start-duck-simulation.cs` の `--play-match` は `Testing__Mode=base` と `Testing__RuntimeHostOnWindows=true` を渡す。これにより Duck RuntimeHost は Windows 上で動き、Crane は `visibility_graph`、CM4 は既存 Compose 経路になる。
- `BaseSimulationResourceRegistration.Add` の `MatchMode` は、参加者の有無だけでなく Game Controller の match fixture/image、Simulator image、Crane image/packet adapter、CM4 選択にも使われる。Windows 標準セッションを単に `Mode=match` に変えると既存の CM4/Crane 経路を保持できない。
- `MatchMode` が有効なときに限り `tigers-blue`、`autoref-tigers`、`ssl-log-recorder` が登録される。Sumatra は `--aiBlue --matchStats` で起動し、Vision `224.5.23.2:10020` と Referee `224.5.23.1:11003` を受ける。AutoRef は Vision `224.5.23.2:10020`、Referee `224.5.23.1:11003`、Tracker `224.5.23.2:11010` を指定される。SSL recorder も Referee `224.5.23.1:11003`、Vision `224.5.23.2:10020`、Tracker `224.5.23.2:11010` を読む。
- Game Controller の match fixture は Vision `224.5.23.2:10020`、Tracker `224.5.23.2:11010`、Referee publish `224.5.23.1:11003` を使う。Windows の `WindowsDevelopmentMatch` は Game Controller の制御 API を Windows loopback から操作する。
- `Fixtures/match/sumatra-user.xml` は Blue のシミュレーション制御を `staticHostname=match-controller` に固定する。通常 match の `Program.cs` はその名前の `match-controller` リソースを登録し、`MatchController:SimulationControlRelayEnabled=true` と simulator host `simulator` を設定する。Windows 標準 base + `WindowsDevelopmentMatch` にはこのサービスがない。従って参加者コンテナだけを追加しても Blue のシミュレーション制御経路は成立しない。match-controller relay を既存 Compose ネットワークに加えるか、同等の既存 relay をそこに配置する必要がある。Sumatra の固定宛先を書き換える案は採らない。
- 既存 `match-controller` をそのまま再利用すると、参加者や relay だけでなく MatchControllerWorker の readiness/status 経路も動く。`Program.cs` の構成は `http://duck:39108/health/vision` と参加者 `duck` を要求し、`MatchParticipantStatusProjection` は現在の Duck/参加者の完全な container ID・run/network identity と照会の前後で変わらない generation を確認する。Windows 標準の Duck は Compose 内の `duck` コンテナではなく AppHost の子 `duck-host-runtime` なので、この Docker 到達性/identity 契約にそのまま適合しない。
- `WindowsDevelopmentMatch` は別の確認を持つ。AppHost resource の `duck-host-runtime` が Running になるまで待ち、割当済み health URL が loopback であること、vision decode counter と source が新鮮なこと、Tracker publish count が進むこと、Crane Tracker 出力があることを確認する。これは MatchParticipantStatusProjection の Docker identity protocol とは別で、RuntimeHost の OS process ID/generation を比較する明示検査ではない。従って full match-controller/Projection を使う案では Docker reachability と current process identity/stale response rejection を別々に設計・試験する必要がある。既存 Windows orchestration を維持し relay-only とするなら、新しい identity machinery は重複実装せず、resource-state wait と fresh health/Tracker/Crane probes をそのまま使う。ただし、relay-only registration は現在の RefereeDriverApplication にないため、小さな relay-only composition seam とその endpoint/network test は必要。
- `autoref-game-log-agent.jar` と SHA-256 は `MatchInputPreparation` の直接 match 入力であり、AutoRef の `GameLogRecorder` モジュール開始を補助する `JAVA_TOOL_OPTIONS=-javaagent:...` として付く。AutoRef の起動そのものには不要で、AutoRef game-log を既存どおり記録する場合にだけ必要。Windows 標準の `WindowsDevelopmentMatch` の現在の受入判定はこの archive を要求していないため、JAR を追加するなら既存の記録条件を採用するか決めてから、既存の fixed-input plan/検証経路に載せる。別形式の出力は追加しない。
- `scripts/prepare-match-inputs.cs` の Windows 標準計画は現状 AutoRef agent を含めず、`Testing:Mode=base` の CM4 helper/照合ファイル準備を行う。JAR を含める場合も既存の承認済み入力計画・固定イメージ経路に追加し、AppHost 起動後の暗黙生成にしない。
- Windows のイメージ準備は参加者を含まない。`WindowsFixedImagePins` は simulator/CM4/Game Controller/Crane/transfer-base の5 service。`WindowsDevelopmentMatchInputs.ReadImagesAsync` も Compose image と transfer base の5件を必須とし、それ以外の service image を拒否する。`linux-image-lock.json` には Sumatra/AutoRef/ASP.NET image の index と linux/amd64 digest があるが、それらは Windows preparation plan の承認済み pin ではない。参加者を Windows Compose に追加する前に同 pin を Windows plan/approval へ明示的に接続する必要がある。
- `start-duck-simulation.cs` の host-runtime publish は現在 DevelopmentUdpTransfer だけ。既存 RefereeDriver Host を Compose relay-only service として reuse するには Release publish Docker context を作り、現行 host image Dockerfile の ASP.NET base digest も fixed Windows image plan に入れる必要がある。Compose 起動は `--pull never` なので、この context/image を明示準備しないまま参加者だけ追加しても安全な起動計画にはならない。

## 最小の設計候補

1. `Testing:Mode` と独立した参加者登録スイッチ（例 `Testing:Match:ParticipantsEnabled`）を一つ設ける。既存 match mode では既定で有効、Windows `--play-match` では明示的に有効、通常 base では無効とする。
2. `BaseSimulationRegistrationOptions.MatchMode` は既存のイメージ・CM4/Crane・GC match fixture 契約に残す。参加者の登録ブロックだけを新しいスイッチへ分離する。標準 Windows では base の Simulator/GC/Crane/CM4 設定と pinned preparation を維持する。
3. Blue/AutoRef/SSL recorder の UDP 宛先を小さな純粋な構成値に集約し、resource command/config の生成に使う。テストは固定宛先を文字列比較し、対象 resource の役割と各 destination の対応を確認する。
4. Sumatra の `match-controller` 宛てを維持するため、既存 `SimulationControlDatagramRelay` のみを起動する `SimulationControlRelay:Enabled=true` host mode を追加した。これは `RefereeDriver:Enabled=false` のまま relay hosted service だけを登録し、MatchControllerWorker と referee worker は登録しない。次の必要境界は既存 release-published RefereeDriver Host を Docker 上で relay-only に起動し、`match-controller` DNS alias と同じ Compose network から `simulator` を解決すること。Windows `WindowsDevelopmentMatch` はそのまま match controller として維持する。新しい relay 実装や別の転送基盤は作らない。
5. `ssl-log-recorder` と AutoRef agent JAR は既存の試合記録を必要とする場合だけ登録・準備する。現在の Windows match acceptance は試合進行/vision/tracker と result JSON を確認するため、JAR の有無を独立に決める。MCAP 以外の記録形式は作らない。

## 構成テスト候補

`AppHostApplicationModelTests` の app-model テストで Docker/Compose を起動せず、次の3構成を比較する。

| 構成 | 期待する構成 |
| --- | --- |
| 既定 `base` | 現在どおり Duck host RuntimeHost、標準 Crane、CM4。Blue/AutoRef/recorder/controller はない |
| Windows base + match participants | Duck は host RuntimeHost のまま。標準 Crane/CM4 と pinned base image/config は不変。Blue、AutoRef、必要な場合の recorder、relay-only `match-controller` が登録され、relay は Compose の同一ネットワーク上 |
| 既存 `match` | 既存の MatchMode image/config/participant/controller assertions が変わらない |

追加の純粋な endpoint assertions は、Game Controller の multicast publish/subscribe 先、Blue の vision/referee と `match-controller` 固定先、AutoRef の vision/referee/tracker、recorder の3入力を照合する。relay-only container が `simulator` を DNS 解決し UDP 10300/10301 を同一 Compose network へ転送する service definition かも確認する。Windows 側の readiness は既存 `WindowsDevelopmentMatch` の resource-state wait + 新鮮な loopback Vision/Tracker + Crane Tracker 観測を維持し、AppHost child-process identity も別に検査できない場合は process identity を保証したと報告しない。拒否系では `RuntimeHostOnWindows=true` と互換性のないネットワーク/配置の組合せを model 登録前に拒否し、Compose definition や出力 directory を作らないことを確認する。

これらは構成モデル試験であり、Docker Engine への接続や実 DCP 起動成功を主張しない。FA780 では既に一回正常起動・Crane 初回受信まで確認済みだが、今回の変更を使った Windows 実機試合、青/黄配置、完走は未検証のまま扱う。

## このローカル枝での構成確認

- 既存 `WindowsHostRuntimeProfileUsesRequiredUdpEndpointsAndDoesNotRegisterDuckImage`: 2/2 pass。Duck が Windows host RuntimeHost、CM4/標準 Crane、Game Controller UDP model にあることを確認。
- 既存 `MatchReadinessOnlyModeRegistersParticipantsWithoutControlWorker`: 2/2 pass。MatchMode の参加者登録 (Blue/AutoRef/SSL recorder) をモデルで確認。
- 既存 Windows orchestration の freshness/ownership tests (`TransportUsesFreshDetectionAndTrackerDeltasRatherThanHostReadiness`, `SetupAndPostSetupVisionEvidenceUsesFreshRuntimeDecodeWithoutClaimingRemoteReceipt`, `MatchOptionUsesTheExistingOwnedWindowsSession`): 3/3 pass。これらは synthesize した観測と image evidence を扱い、Windows RuntimeHost の OS process ID/generation や Compose からの `duck` 到達性を検証するものではない。
- 既存 relay datagram tests と controller worker regression (`SimulationControlDatagramRelayTests`, `MatchControllerConfigurationRegistersLifecycleWorkerInsteadOfStartOnlyWorker`) に新しい relay-only host model test を加え、6/6 pass。新テストは既存 relay が登録され、試合/Referee worker と control client は登録されないこと、relay listen port が固定 10300/10301 であることを確認する。socket を bind せず、Docker も使わない。
- 追加した `WindowsBaseMatchParticipantsKeepStandardRuntimeCraneAndCm4Composition` は赤。`Testing:Mode=base`, `Testing:RuntimeHostOnWindows=true`, `Testing:Match:ParticipantsEnabled=true` の app-model で `tigers-blue` が未登録という期待箇所で失敗し、現在の参加者登録が `MatchMode` のみであることを確認した。期待内容には標準の CM4/Simulator/Game Controller/Crane references、外部 Duck、録画なし、参加者の既存 multicast destination を含めた。緑化には participant registration と Windows image preflight/approval が一緒に必要。
- `AppHostApplicationModelTests.MatchMode*` 7 tests は実行したが、すべて AppHost エントリポイント前提の `MatchPreparedInputs.RequireAvailable` で失敗。ローカルに CM4 helper/JAR と Release publish artifacts がなく、docker image は使っていない。テスト内容の assertion failure ではない。
- `Windows base + participants` の green はまだない。relay-only host mode は追加したが Windows `--play-match` の Compose/DCP graph には未登録。Sumatra の固定 `match-controller` DNS と Compose simulator の UDP 10300/10301 経路、Blue/AutoRef の固定 image pins と approval plan、participant resource startup/readiness は未実装。新規参加者は Windows launcher の現行 fixed-image plan に含まれない。誤って未承認起動にならないよう、このスイッチは Windows launcher から有効化していない。

## 残る設計判断

- Windows match の品質判定に AutoRef game-log archive が必要か。必要なら JAR を既存固定入力計画へ追加する。不要なら JAR/recorder は参加者登録の必須条件にしない。
- `match-controller` を既存 Compose profile にどう統合するか、同一 Engine の shared network 上で service discovery と simulator UDP relay が成立するか。これを app-model テストと合成通信テストで確かめてから実起動設定に反映する。
- 最初に必要な局所テストは AppHost の resource/Compose model 生成で、Docker image pull を含めない。次段階は既存の UDP relay unit tests を使った合成 endpoint 検証。実機試合は別途明示的な作業として扱う。
