# AppHost の診断記録を読む

## この文書の目的

この文書は、一回の試行について、何がどの段階で止まったかを、その試行の記録で切り分けるための案内です。起動前の Docker 接続先確認、資源作成時の所有情報、試験中のサービス診断、終了時の出力回収を時系列で読みます。

## 全体のどこか

試験全体は「実行環境と起動先を選ぶ → 資源を登録・起動 → 転送・観測 → 準備判定と試験 → 終了・回収」の順に進みます。この文書は、各段階で残る記録を使って停止位置を特定する横断ガイドです。

![試験環境の全体の進行](aspire-apphost-flow-overview.dio.svg)

| 段階 | 先に見る情報 | 判断 |
| --- | --- | --- |
| 起動前 | AppHost 起動ログ、モード、Docker CLI・接続先・実行環境ID | 資源作成へ進む前に止まったか |
| 資源登録・起動 | 実行ID、資源ID、役割、資源通知、完全コンテナID | 登録した対象と起動対象が同じか |
| 転送・観測 | 転送サーバー、受信数、復号診断、RefereeDriver・RuntimeHost・DebugHost の記録 | 起動後に必要な入力や結果が観測されたか |
| 準備判定・試験 | サービス別の準備確認、試験結果 JSON、比較結果 | どの条件が未成立または失敗したか |
| 終了・回収 | 起動ツールと AppHost の終了値、`stdout` / `stderr` 回収記録、子プロセス終了値 | 失敗記録が回収され、所有資源が停止したか |

## 時系列で切り分ける

### 起動前：Docker 接続先と実行ID

まず起動ツールと AppHost の起動記録で、選択モード、Docker CLI、Docker の接続先、期待 Docker 実行環境 ID を確認します。解決成功ログが見当たらないことだけでは、失敗や資源未作成と判断しません。明示された失敗理由と DCP の資源通知を同じ実行 ID で照合し、どの段階まで進んだかを判断します。接続先名や Docker 実行環境 ID の不一致、CLI の失敗・時間超過・空または複数行の応答は、資源作成前に停止する条件です。具体的なモード条件と上限は後段の[接続先と資源別の診断詳細](#docker)を参照してください。

**平常例：** 標準モードでは Docker CLI と接続先を選び、接続先名と Docker 実行環境 ID の解決を経て資源を登録します。資源登録後に同じ実行 ID に属する DCP の資源通知を確認します。

**異常例：** 期待 Docker 実行環境 ID と解決値が一致せず、資源作成前に停止する。対象資源が作成されていないことと AppHost ログの不一致理由を合わせ、試験中のサービス障害と切り分けます。

### 起動時：資源の所有とID引継ぎ

起動記録にある実行ID・資源ID・役割と、DCP の資源通知、完全なコンテナID、Docker 側の所有ラベルを照合します。通知の到着だけでは所有確認やサービス準備の成立を意味しません。ID欠落、古い通知、候補の曖昧さ、所有ラベル不一致なら、その資源の後段診断を成功扱いにしません。

### 試験中：RefereeDriver・RuntimeHost・DebugHost

資源が稼働している場合は、対象世代と紐付くサービス診断を確認します。RefereeDriver は API 状態と審判情報、RuntimeHost は受信・復号・追跡の進行、DebugHost は入力と各追跡結果・比較結果を確認します。記録に存在しない診断口を前提にせず、成果物に実際に記録された情報だけを根拠にしてください。準備条件や期限値は各設計書の詳細表に記載します。

### 失敗時・終了時：判断に使う記録

試験結果 JSON とサービス診断を同じ run ID で照合し、どの条件が未成立かを特定します。終了時は端末の起動ツール終了値、AppHost の終了値、`stdout` / `stderr` 回収完了、子プロセスの終了値を別々に扱います。通常起動の所有資源停止と `--persistent` の保持・明示停止も区別します。

| 症状 | 最初に見る情報 | 判断 | 参照関数 |
| --- | --- | --- | --- |
| Docker 接続先の解決に失敗した | CLI・接続先名・Docker 実行環境 ID、明示された失敗理由、DCP 資源通知 | 失敗理由と資源通知が示す最終段階で判断する。成功ログが無いだけでは失敗としない | `DockerIdentitySettingsResolver.ResolveAsync` |
| 登録資源の ID が記録と合わない | 実行ID・資源ID・役割、DCP 通知、完全コンテナID | 通知世代または所有情報が不一致。後段診断へ進めない | `DcpBaseResourceReadinessEventConsumer.Observe` |
| ビジョン入力の受信・復号が進まない | 同じ世代の `/health/vision` と RuntimeHost の受信記録 | 起動済みと入力準備完了を分ける | `DcpBaseSimulatorVisionReadinessProbe.CheckAsync` |
| 比較結果が出ない | DebugHost の入力・三者出力・比較診断 | 入力、追跡結果、比較処理を分ける | `TrackerComparisonReadiness.Evaluate` |
| 終了後にログが欠ける | 起動ツール/AppHost 終了値、回収記録 | 終了と回収、子プロセス停止を別々に確認 | `RunAppHostAsync` |

## 詳細：接続先と資源別の条件

<a id="docker"></a>

### Docker 接続先と実行環境IDの詳細

AppHost は、所有確認が意図しない接続先を対象にするのを防ぐため、資源登録前に Docker CLI を選択し、必要なモードでは接続先と実行環境IDを確認します。CLI の選択とプロセス `PATH` の調整はモード分岐前に行いますが、Docker への問い合わせはモードと診断ブリッジ設定に応じて省略します。CLI の接続先が DCP 内部の接続先と同じであることは保証しません。

| 段階・担当 | 条件と確認 | 結果 |
| --- | --- | --- |
| CLI 選択・担当：[`Program`](https://github.com/ibis-ssl/Duck/blob/75e6ec2b1d1508021e422c4cc1148d5be89f2f1b/Testing/Duck.Testing.AppHost/Program.cs#L208-L210) | すべてのモード分岐前に `DockerIdentitySettingsResolver.ResolveExecutable` を呼ぶ。明示した `DockerExecutable` を優先し、未指定なら Windows の既定 Docker Desktop CLI（存在する場合）、それ以外は `PATH` 上の `docker` を選ぶ。 | CLI にディレクトリ指定があれば、その場所を AppHost プロセスの `PATH` 先頭へ追加する。OS 全体の `PATH` は変えず、子プロセスの Aspire DCP に継承する。 |
| Docker への問い合わせ・担当：[`Program`](https://github.com/ibis-ssl/Duck/blob/75e6ec2b1d1508021e422c4cc1148d5be89f2f1b/Testing/Duck.Testing.AppHost/Program.cs#L211-L224) | [標準モード](https://github.com/ibis-ssl/Duck/blob/75e6ec2b1d1508021e422c4cc1148d5be89f2f1b/Testing/Duck.Testing.AppHost/Program.cs#L699-L712)は常に実行。[`RuntimeHostOnly`・`VisionSimulationOnly`](https://github.com/ibis-ssl/Duck/blob/75e6ec2b1d1508021e422c4cc1148d5be89f2f1b/Testing/Duck.Testing.AppHost/Program.cs#L444-L477)は診断ブリッジ有効時、[`GameControllerVisionOnly`](https://github.com/ibis-ssl/Duck/blob/75e6ec2b1d1508021e422c4cc1148d5be89f2f1b/Testing/Duck.Testing.AppHost/Program.cs#L540-L556)は診断ブリッジ有効時に実行する。所有再構成は診断ブリッジ必須で、単独有効は問い合わせ前に拒否する。 | 例：`RuntimeHostOnly=true` かつ `DesktopBridgeEnabled=false` なら、CLI 選択と必要なプロセス `PATH` 調整は行うが、`context show` と `info` は実行しない。 |
| 標準モードの診断ブリッジ選択・担当：[`Program`](https://github.com/ibis-ssl/Duck/blob/75e6ec2b1d1508021e422c4cc1148d5be89f2f1b/Testing/Duck.Testing.AppHost/Program.cs#L203-L207)・[選択条件](https://github.com/ibis-ssl/Duck/blob/75e6ec2b1d1508021e422c4cc1148d5be89f2f1b/Testing/Duck.Testing.AppHost/Program.cs#L820-L825) | `DesktopBridgeEnabled=true` で有効。標準モードでは未設定かつ `DockerContext` または `ExpectedEngineId` が指定済みの場合も有効。明示的な `false` はこの既定選択を無効にする。 | ブリッジは所有ラベルと資源通知後の診断識別子受渡しを登録する。`DockerExecutable` だけでは有効にならない。 |
| 接続先の解決・担当：[`DockerIdentitySettingsResolver.ResolveAsync`](https://github.com/ibis-ssl/Duck/blob/75e6ec2b1d1508021e422c4cc1148d5be89f2f1b/Testing/Duck.Testing.AppHost/DockerIdentitySettingsResolver.cs#L82-L106) | `DockerContext` が明示されていれば使い、未指定なら選択した CLI で `docker context show` を実行して空でない単一行を読む。 | 解決した接続先を後続の Docker CLI 呼び出しに渡す。 |
| 実行環境IDの解決・担当：[`DockerIdentitySettingsResolver.ResolveAsync`](https://github.com/ibis-ssl/Duck/blob/75e6ec2b1d1508021e422c4cc1148d5be89f2f1b/Testing/Duck.Testing.AppHost/DockerIdentitySettingsResolver.cs#L101-L115) | `docker --context <context> info --format '{{.ID}}'` で単一行のIDを読む。`ExpectedEngineId` が指定されていれば完全一致を確認する。 | 一致時は指定値、未指定時は取得値を後続の所有確認へ渡す。 |
| 失敗時：[解決処理](https://github.com/ibis-ssl/Duck/blob/75e6ec2b1d1508021e422c4cc1148d5be89f2f1b/Testing/Duck.Testing.AppHost/DockerIdentitySettingsResolver.cs#L7-L10)／[出力制限](https://github.com/ibis-ssl/Duck/blob/75e6ec2b1d1508021e422c4cc1148d5be89f2f1b/Testing/Duck.Testing.AppHost/Program.cs#L211-L221) | CLI 失敗、期限超過（15秒）、空・複数行の応答、期待ID不一致を検出する。出力上限は1024文字。 | 資源作成前に理由を示して停止する。Docker 設定は変更せず、実行環境IDをログへ出さない。 |

たとえば[既存の解決テスト](https://github.com/ibis-ssl/Duck/blob/75e6ec2b1d1508021e422c4cc1148d5be89f2f1b/Tracker/Tracker.Tests/DockerIdentitySettingsResolverTests.cs#L45-L68)では `docker context show` が `desktop-linux`、`info` が `engine-123` を返します。`DockerContext` と `ExpectedEngineId` を省略した場合もこのように実値を解決できます。

### 明示的な Game Controller 視覚検証モード（I81-05B3）

`Testing:GameControllerVisionOnly=true` は、通常の全構成や二資源の `VisionSimulationOnly` を切り替えず、simulator、Duck、Game Controller、RefereeDriver の四資源だけを同じ Aspire/DCP 管理ブリッジへ登録する明示選択である。

既存の固定イメージ参照と起動引数を使い、Game Controller を `224.5.23.1:11003/UDP` の唯一の送信元とする。

UDP はホストへ公開せず、Game Controller の HTTP 8082 は Windows の `127.0.0.1` に動的な TCP ポートで対応付ける。

RefereeDriver は観測用の既存設定で起動し、自動運転は有効にしない。

AppHost の構成試験は資源種別、固定参照、引数、依存順と公開端点を検証する。

Windows 画面操作、RefereeDriver の実観測、DCP 実行と所有停止は別の実行時確認であり、この構成試験では証明しない。

### Game Controller と RefereeDriver の所有再構成（I81-07B）

#### 有効化の条件を確認する

- `Testing:OwnedReconfiguration:Enabled=true` は `Testing:GameControllerVisionOnly=true` の場合だけ有効とする。
- 既定値は `false` とし、他のAppHostモードの資源・引数・起動依存・命令を変更しない。
- 有効化には `Testing:IdentityControl:DesktopBridgeEnabled=true`（[所有再構成の前提](https://github.com/ibis-ssl/Duck/blob/75e6ec2b1d1508021e422c4cc1148d5be89f2f1b/Testing/Duck.Testing.AppHost/Program.cs#L303-L312)）と、この構成で起動する `RefereeDriver` が必要である（[四資源モードの解決](https://github.com/ibis-ssl/Duck/blob/75e6ec2b1d1508021e422c4cc1148d5be89f2f1b/Testing/Duck.Testing.AppHost/Program.cs#L540-L556)）。AppHost は両機能の設定を確認した後に接続先と実行環境IDを解決するため、`DockerContext` と `ExpectedEngineId` の明示値は必須ではない。未指定値は検出結果で補い、解決値をブリッジと再構成処理へ渡す。
- 前提不足または別モードとの併用は、別構成へ切り替えずAppHost起動前に明示的に失敗させる。
- 初回起動では既存の `ws://game-controller:8082/api/control` を使い、新しい接続先の取得待ちを資源起動依存へ追加しない。

#### 初回の資源と接続先を確認する

- 有効時だけGame Controllerに所有実行IDと `game-controller` 役割を示すDockerラベルを付ける。
- この所有ラベル追加は既存のデスクトップ識別ブリッジ補助処理から分離し、Game Controllerに `RuntimeHost`のUnixソケット経由の識別情報受渡しを設定しない。
- RefereeDriverには同じ実行IDと `referee-driver` 役割を付ける。
- 通常起動時のRefereeDriver接続先は資源名による既定値を維持する。
- 再構成状態が有効な場合に限り、環境設定値を得る処理からその世代の検証済み接続先を渡す。

#### 再構成する資源の所有を確認する

Game Controllerの資源に追加する `reconfigure-game-controller-endpoint` 所有再構成命令は、公開されたAspire資源命令APIを使い、既知のGame Controller／RefereeDriver `IResource`だけを操作する。

単一の直列化制御下で、最初のDCP停止・再起動命令より前に、同じ `Testing:IdentityControl:DockerContext` で指定された接続先のDocker実行環境の識別子と、両資源のDCP登録状態・完全コンテナID・実行ID／役割ラベルを照合する。

RefereeDriverがすでに停止済みの場合は、完全IDと所有ラベルを確認し、不要な `Stop` を省略して再試行できる。

初期確認時にRefereeDriverが停止済みで、DCP登録から完全IDを得られない場合は、名前で補わず、いずれの命令も実行しない。

再試行はDCP登録からその資源の完全IDと所有ラベルを確認できてから行う。

別所有者の資源、Docker実行環境の識別子不一致、短縮ID、所有ラベル不一致では `Stop`／`Restart` を一つも実行しない。

#### 再作成後の接続先を確認する

その後RefereeDriverを先にDCP停止命令で停止し、Game ControllerをDCP再起動命令で再作成する。

`ResourceNotificationService`から新しい `Running` 状態と同じ登録資源の新しい完全コンテナIDを得る。

Dockerコマンドは同じ `Testing:IdentityControl:DockerContext` で指定された接続先の `info` と、通知から得た完全IDだけを対象にする読み取り専用 `inspect` に限る。

Docker実行環境の識別子、DCP登録資源の現在ID、実行ID／役割ラベル、実行状態を照合し、`HostConfig.NetworkMode` と `NetworkSettings.Networks` が同じDCP管理ネットワークを示し、対象ネットワークのIPv4アドレスが一つだけであることを確認する。

ネットワーク欠落・複数・不一致、自ホストアドレス、空・不正IP、所有者またはDocker実行環境の識別子不一致は拒否する。

コンテナ名や画面表示名から任意の対象を選ばない。

- 状態は初期（`Initial`）、再構成中（`Reconfiguring`）、有効（`Active`）、停止（`Suspended`）を区別する。
- 初期状態だけは既存の資源名による接続先を利用できる。
- 再構成命令開始時に古い接続先を無効化して `Reconfiguring` へ移り、失敗、取消、時間超過、予期しないGame Controller世代変更では `Suspended` にする。
- `Reconfiguring` または `Suspended` 時は資源名による接続先や以前の検証済み接続先へ切り替えない。

#### 新しい接続先で RefereeDriver を開始する

- `inspect` 後に資源通知の現在状態を再取得し、資源参照・資源ID・完全コンテナID・`Running` 状態が `inspect` 前の同じ世代であることを再確認する。
- 確認成功後だけ `ws://<検証済みIPv4>:8082/api/control` を `Active` 状態の接続先として公開し、DCPの開始命令でRefereeDriverを再作成する。
- 開始時に環境設定値を得る処理が `Active` 状態の接続先を使用する。
- 資源開始は通信準備完了を意味せず、この命令成功もGame Controller API応答または実通信の受入証拠にしない。

#### 開始の取消・期限超過と遅着通知を確認する

別所有者・古い通知、世代交代、部分命令失敗、時間超過、取消では新しい接続先を公開せず、停止済みRefereeDriverを古い接続先で再開しない。

Game Controllerの予期しない停止または新世代通知でも接続先を直ちに無効化し、DCP通知処理自体を直列化制御の解放待ちにせず、所有確認済みRefereeDriverへDCP停止を要求する。

呼出元が取り消した場合は取消として返し、内部期限の超過は失敗として扱います。資源操作を始めた後は接続先を停止状態にし、発行済みの開始命令があれば、その完了を待ってから対象 RefereeDriver の停止を確認します。遅れて `Running` になった場合は現在通知を照合します。通知の資源参照・資源ID・完全コンテナIDを現在通知と照合し、同じ実行IDと `referee-driver` 役割の所有を確認できた実体だけを DCP で停止します。

既に対象の `Running` を観測していた場合、または後着の `Running` に対して停止を要求した場合に、現在通知で停止状態を確認します。後処理が進行中、または失敗して停止を確認できない間は、次の再構成命令を拒否します。再試行では両資源の現在の完全IDと所有を改めて確認し、新しい世代と接続先を確定してから RefereeDriver を開始します。

Dockerによる直接停止・削除や、他の資源／所有者への操作は行わない。

### 外部接続先と再作成

- Crane、cm4-sim、simulator を同じブリッジへ移しても、別コンテナの `127.0.0.1` は共有しない。
- 既存資料は、Crane の数値 IP、cm4-sim の `inet_addr` と 127.0.0.1 固定応答、simulator の数値 `QHostAddress` を報告している。
- 固定した外部イメージで次の確認を終えることを、設計段階の検証契約とする。
- 確認が終わるまで当該経路と全体受入を阻害として扱う。

| 対象 | 必要な確認と変更判断 |
| --- | --- |
| Crane → cm4-sim／simulator | 送信先を資源名で設定できるか確認する。数値 IP だけを受ける場合は、接続時の名前解決と再接続を外部実装へ加える変更を特定する。 |
| cm4-sim → simulator と応答 | 他コンテナへの送信・応答先に127.0.0.1を使わず、simulator／Craneの資源名へ対応させる。送信先、応答先、待受 ポート、マルチキャスト用インターフェース の設定箇所を固定版で確認する。 |
| simulator → cm4-sim | 数値宛先しか渡せない場合は資源名を再解決する変更を特定する。起動時に一度だけ解決した IP の永続利用は採らない。 |
| 個別再作成 | DCP の資源名から現在の接続先を取得し直す。UDP は送信先と応答先を更新し、マルチキャスト は新しいコンテナのインターフェースで参加し直す。古い接続先は無効化し、通信準備を未完了へ戻す。 |

| 外部契約の判定 | 処理 |
| --- | --- |
| 固定版で接続先・再作成後の応答先を確定できない | 当該経路の受入を保留する。固定 IP、暗黙の中継、同一コンテナ化への自動切替を拒否する。対象版・変更箇所・受入条件を記録し、[課題 #80](https://github.com/ibis-ssl/Duck/issues/80) の設計判断へ戻す。 |

### Windows の TCP 待受

例として、Windows ブラウザーで Game Controller を開くときは、Dashboard の `game-controller` の URL を確認します。ホスト側の動的ポートが `127.0.0.1` で待ち受け、その接続先がコンテナ内の8082であることを照合します。

- AppHost は Game Controller の8082、DebugHost の8080、必要な HTTP 準備確認口に名前付きの接続先を定義し、動的なホストポートを Dashboard に示す。
- Windows ブラウザーは Dashboard の `game-controller` と `debug-host` の URL を開く。
- コンテナ内では対象のネットワークインターフェースで HTTP を待ち受け、ホスト側は127.0.0.1だけとする。
- コンテナ内の待受と Windows の待受範囲を混同しない。

#### コンテナ内部の診断口

- 準備確認口は simulator=39101、Game Controller=39102、cm4-sim=39103、Crane=39104、TIGERs=39105、ER-Force=39106、Duck=39108、RefereeDriver=39110 の内部 TCP ポートを設計値とする。
- DebugHost は8080の `/health/vision` と `/health/comparison` を使う。
- 各外部サービスに既存の検証口があるとは仮定せず、必要な受信・復号診断を当該コンテナ内へ実装する。
- 検証口はデータ中継をせず、実行 ID、資源 ID、対象の完全なコンテナ ID と結び付けた件数・受信時刻・状態を返す。

#### 公開範囲を検証する

Aspire 13.5.4／Windows DCP の `127.0.0.1` 待受は設計段階の確認事項です。上の例では再作成後に Dashboard の URL を取り直し、動的ポートが変わっても Windows の待受がループバックに限られることを確認します。
- 実装前に当該版の 接続先 定義から Docker の ホスト側の待受アドレス までを追跡し、127.0.0.1の指定方法、動的 ポート、HTTP／双方向API、Dashboard表示、再起動時の再割当てを確定する。
- 標準 `AddContainer` で限定できることを確認できなければ、接続先を有効にせず設計を阻害とする。
- 全インターフェース公開、Docker Desktop設定変更、別の起動管理へ切り替えない。

- Docker が 127.0.0.1 指定の公開を説明していても、Aspire 13.5.4の設定で保証できた証拠にはしない（[Docker 公開ポート](https://docs.docker.com/engine/network/port-publishing/)、[Aspire ネットワーク概要](https://aspire.dev/fundamentals/networking-overview/)）。
- Game Controller の UI と `/api/control` が同じ ポート を使うことは[v3.20.3 README](https://github.com/RoboCup-SSL/ssl-game-controller/blob/v3.20.3/README.md)を根拠とする。
- 画面の URL 末尾と実到達性は固定イメージで確認する。

## RefereeDriver の実行と内部診断

### 実行プロジェクトと明示設定

- `Testing/Duck.Testing.RefereeDriver.Host` を明示選択する実行プロジェクトとする。
- 薄い `Program` は標準構成の生成と起動へ委譲し、標準の依存登録で単一の `RefereeReceiveService`、API観測、状態照合、内部HTTPを組み合わせる。
- HTTPの実行時依存 `Microsoft.AspNetCore.App` はこのプロジェクトへ分離し、既存の受信・制御ライブラリと利用側の実行条件を変えない。

次の構成は起動時に読み取る。設定の自動再読込みを保証しない。環境変数で渡す場合は、構成キーの区切り `:` を `__` に置き換える。

| 構成キー | 型と既定動作 | 有効時の契約 |
| --- | --- | --- |
| `RefereeDriver:Enabled` | 真偽値。明示した `true` だけ有効。未指定、`false`、解釈できない値は無効。 | 無効時はUDP受信、Game Controller接続、制御を開始せず、診断経路を登録しない。 |
| `Testing:ContainerMode` | 真偽値。明示した `true` だけコンテナ用待受を選ぶ。 | `Enabled=true` の場合、本設定が `true` なら `http://0.0.0.0:39110`、それ以外は `http://127.0.0.1:39110`。HTTPSへの転送は追加しない。 |
| `RefereeDriver:GameControllerUri` | 有効時に必須の絶対形式の接続先アドレス。暗黙の既定接続先はない。 | `ws` または `wss` の `/api/control` を指定する。通常の内部値は `ws://game-controller:8082/api/control`。観測と明示制御に同じ検査済み接続先を渡す。 |
| `RefereeDriver:InterfaceAddress` | 任意のIPv4アドレス。未指定なら既定の受信インターフェース。 | `224.5.23.1:11003` の受信で共有ポートを許可し、IPv4の全アドレスで待ち受け、指定したインターフェースで参加する。 |
| `RefereeDriver:AutoDriveToActive` | 真偽値。未指定、`false`、解釈できない値は観測専用。 | `Enabled` と本設定がともに明示した `true` の場合だけ、既存の制御処理を一度実行する。 |
| `Testing:Diagnostics:RunId` / `Testing:Diagnostics:ResourceId` / `Testing:IdentityControl:ExpectedRole` | `RunId` は空白だけでない文字列。通常の固定 `ResourceId` 経路では `ResourceId` も必須。起動時に資源キーが未確定の明示制御経路では `ExpectedRole` を必須とし、`ResourceId` は未設定にする。 | `RunId` と役割を起動時に固定し、AppHost が照合した `ResourceId` だけを同一Unixソケット上の `handoff` における初回 `commit` で確定する。送信元アドレスやホスト名から補完しない。 |
| `Testing:Diagnostics:ContainerId` / `Testing:Diagnostics:Generation` | 完全なコンテナIDを半角16進表記64桁で指定し、起動世代は正の `Int64` で指定する。 | 未指定・不正値は帰属不明とする。正常復号件数は記録するが、準備完了にはしない。 |

無効時の診断経路は404となり、既存の待受設定を保持する。無効設定は、HTTPサーバー自体を起動しないことを意味しない。コンテナ内の39110待受と、後続のDCPによるWindows 127.0.0.1の動的ポート公開は別に確認する。

接続先に利用者情報や断片識別子を含めない。コンテナ用構成では127.0.0.1や::1等の自身を指す接続先、既知の自身の名前、資源IDと同じホスト名、診断用39110を指す宛先を起動前に拒否する。コンテナ用でない明示構成の127.0.0.1接続と、既存の制御機能の公開既定値は維持する。

### デスクトップブリッジでの `RefereeDriver` 帰属確定

- 四資源構成などで `Testing:IdentityControl:DesktopBridgeEnabled=true` を明示した場合、AppHost は RefereeDriver にも Duck と同じ実行IDと資源役割ラベルを付け、別々の資源通知監視を登録する。
- 各監視は現在の資源キー・完全なコンテナID・所有ラベル・Docker実行環境の識別子を照合し、対象コンテナだけに `dotnet Duck.Testing.RefereeDriver.Host.dll --identity-control` を実行する。
- RuntimeHost 側と同じ `prepare` / `challenge` / `commit` の契約を使い、RefereeDriver 側ではコンテナ内の固定位置 `/tmp/duck-referee-identity.sock` で待ち受ける Unixソケットを使う。
- ソケットはコンテナ外へ公開せず、既存のUDP通信・Game Controller API接続先・Docker Desktop構成を変更しない。

受信開始時点ではコンテナIDと資源キーが未確定でもよいが、帰属は未成立とする。

受信中に正しい識別情報が `commit` された時だけ、既存の単一受信処理の世代を切り替え、旧試行と保持中の指令を無効化する。

切替後の新しい正常復号件数が増加するまで準備完了にしない。

同じ識別情報の再送は冪等とし、`RunId`・資源キー不一致、世代後退、`BootId` の不一致は拒否する。

RefereeDriver未選択時またはブリッジ無効時は新しい監視・制御口を起動しない。

この受渡しは所有コンテナを照合した実装経路であり、実機での準備完了・Game Controller API対応成立は別途検証する。

### DebugHost の診断識別子受渡し（比較 DCP）

比較モードで `Testing:IdentityControl:DesktopBridgeEnabled=true` を明示した場合、AppHost は登録された DebugHost の現在の資源キーと完全なコンテナIDを、当該実行の `run-id`、`debug-host` 役割ラベル、Docker実行環境の識別子、および `Tracker.DebugHost.dll` の起動対象と照合してから、所有コンテナ内の既存 `--identity-control` `exec` 経路を使う。

DebugHost は RuntimeHost／RefereeDriver と同じ `prepare` / `challenge` / `commit` 契約を固定位置 `/tmp/duck-debughost-identity.sock` の Unixソケットで受ける。

受理は検証済みの実行・資源・役割・完全コンテナID・世代に結び付け、HTTP 接続先や UDP 送信元から識別情報を推定しない。

`commit` 時には追跡診断の世代を更新すると同時に視覚入力受信側へ新世代を反映し、旧世代の試行を拒否する。

比較の準備判定は新世代に帰属する追跡入力の復号証跡を要求する。

視覚入力の世代更新も同時に行い、新しい視覚検出は #102 全体受入で別に確認する。

ソケットはホストへ公開せず、AppHost/DCP の所有・停止、UDP 構成、Docker Desktop 設定は変更しない。

### 診断ログの共有書込み

`Testing:IdentityControl:SafeTracePath` を指定すると、識別情報の受渡し段階と結果を改行区切りのJSONで記録する。各行の項目は `timestampUtc`、`stage`、`outcome` に限定する。実行ID、コンテナID、認証情報、制御要求の本文は記録しない。

DuckとRefereeDriverの監視が同じファイルへ追記する場合、AppHostのプロセス内で共通の排他制御を使う。一つの監視だけを対象にした排他制御では、別の監視による同時書込みを防げない。各行の追記を直列化し、複数の監視によるファイル共有違反を防ぐ。別プロセスからの書込み、保存先の権限不足、空き容量不足への対処は含まない。

### 自身の受信診断と状態照合

`GET /health/referee` は自身の受信証跡とAPI状態の現在の照合を返す。一致して準備完了の場合だけ200とし、帰属不明、入力なし、復号失敗、未知の経過時間、期限切れ、状態不一致では503とする。

保持中の一致が有効なら直ちに返す。

有効な一致がなければ、常駐する一つの観測処理の照合完了を最大2秒待つ。

複数のHTTP要求は同じ完了通知を共有し、要求ごとのAPI取得は起動しない。

通知後は同一の受理件数、帰属、受信世代、送信元、API要求と接続先世代、双方の鮮度を返却直前に再検査する。

不一致なら残り時間内で次の通知を待ち、期限に達した場合は `ObservationWaitTimedOut` で503を返す。

要求の取消はその待機だけを終了し、共通の観測と他の要求を取り消さない。

待機やHTTP取得によって入力の受信時刻とAPI取得開始時刻を更新しない。

| 応答項目 | 内容 |
| --- | --- |
| `isReady` / `reason` | 現在の照合結果と理由。失敗後に保持値が解除されると `NoObservation` となり得る。最後の失敗履歴を保持する契約ではない。 |
| `diagnostic.identity` | `runId`、`resourceId`、`containerId`、`generation`。帰属不明時は `null`。構造検査された入力であり、実DCP所有の証明ではない。 |
| `diagnostic` の受信証跡 | `inputId`、`receiverEpoch`、`sourceKey`、`sourceName`、`sourceUuid`、`remoteEndpoint`、`successfullyDecodedCount`、`decodeFailureCount`、`lastReceivedAt`、`decodeAgeUpperBound`、`decodeStatus`、`isReady`、`reason`。単一の対応する受信状態を返す。 |
| `api` | 正規化した `state.command` と `state.phase`、`endpoint`、`endpointGeneration`、`requestSequence`、`readStartedTimestamp`、`readCompletedTimestamp`、`ageUpperBound`。有効な観測がなければ `null`。 |

協定世界時は最終受信日時の表示に使い、新しさは同じプロセスの単調時計で判定する。日時は時差を含む形式（例：`2026-10-22T21:00:00+00:00`）で返す。同じ受信世代・送信元で正常復号件数の増加を確認し、UDP受信から5秒以内、API取得開始から3秒以内の証跡を照合する。API取得処理にも3秒の期限を設ける。読取り開始前の古い入力や、別の受信件数で更新された入力を混ぜず、HTTPの再取得で経過時間を延命しない。

APIの `HALT`、`STOP`、`RUNNING` とUDPの指令を明示対応させる。APIにUDPの `command_counter` があるとは仮定しない。同じプロセス内の観測期間の有限な新しさを照合するもので、異なる通信規約の原子的な同期や実流量での可用性を保証しない。資源の起動世代、受信世代、接続先の設定世代を区別する。

- 観測処理は0.1秒間隔で順次照合し、UDPを別に受信しない。
- 観測専用時は制御への書込みを行わない。
- 明示した自動制御では、同じ受信処理を使う既存の制御処理が `HALT` 時は Game Controller API の `RESUME_FROM_HALT` を使い、新しい審判情報パケットで `STOP` を確認した後、必要に応じて `NEXT_COMMAND`、`FORCE_START` または `NORMAL_START` へ進める。
- この選択と診断の200判定は独立した契約である。
- 既存のJSON形式と明示的なチーム名設定を保持し、自動改名用の設定は追加しない。

制御の送信は初期出力全体の受信後に行い、正常・失敗・取消のいずれでも接続を破棄する。自動制御の正常完了後も観測を継続し、停止時は受信、API取得、保留制御と明示所有資源を回収する。制御の待機は既存の呼出取消に従い、新しい自前期限を追加しない。

標準登録は既存のUDP生成処理へ渡し、API接続は要求ごとに新しい `ClientWebSocket` へ接続先の絶対アドレスを渡す。固定した数値IPを別に保持しない。

### 実機受入の固定条件と終了確認

実機受入は `scripts/verify_desktop_referee_acceptance.py` を使い、実行前に対象版の識別値、実行識別子、判定条件、Dockerの接続先と実行環境の識別子を証拠へ保存する。起動から45秒以内に最初の有効な一致を得た後、30秒の評価期間を設ける。採取間隔は最大5秒、採取数は10回以上とし、評価期間中の503や通信失敗は許容しない。一度失敗した評価期間を後の成功で開始し直さない。

各応答では `Matched`、入力の準備完了、実行とコンテナの一致、復号失敗0件を確認する。

評価期間を通じて受信世代、送信元、資源と世代、APIの接続先と世代が変わらないことも確認する。

復号件数、APIの要求番号と単調時計による取得開始時刻は前回より進んでいなければならない。

受信日時は形式確認と記録に使い、日時の補正を入力の停滞と判定しない。

UDPの鮮度は5秒以内、APIの鮮度は3秒以内とし、応答の取得時間も加えて判定する。

1回だけの準備完了は受入成功にしない。

明示的にブリッジを有効にした四資源構成では、標準の `simulator` と `game-controller`にも同じ実行識別子と各役割のラベルを付ける。このラベルは終了確認用であり、二つの標準資源へ識別情報の受渡し処理を追加しない。実行中にラベルを照合した四資源の完全なコンテナIDを保存し、通常停止の要求から15秒以内にAppHostの正常終了と記録した全IDの消失を確認する。終了値と削除待機の結果は別に記録する。

終了後の一覧は期限内で繰り返し取得し、削除直後、遅延後の消失、期限時の残存、一覧取得失敗を区別する。一覧の取得に失敗した場合は再試行せず、消失は未確認とする。他の実行の資源は別に記録し、削除対象に含めない。実行全体は120秒以内とし、この受入処理から強制終了やコンテナ削除を実行しない。期限超過時は残った処理とIDを報告し、追加操作の承認を確認する。

## AppHost から RuntimeHost への診断識別子受渡し（06A1）

- AppHost は `ResourceNotificationService.WatchAsync` で資源通知を受け、登録した `IResource` の参照、イベントの不透明な `ResourceId`、役割を表す `Resource.Name`、完全な `container.id` を照合する。
- `TryGetCurrentState(ResourceId, out ...)` で取得した現在状態にも同じ資源キーと完全IDがあることを確認し、既知の古い通知から実行先を選ばない。
- この照合は公開された現在状態との一致を確認するもので、通知の全順序を保証するものではない。

- 診断ブリッジの有効条件は[冒頭の Docker 接続先・実行環境IDの表](#docker)を参照する。
- 資源通知後、[`ContainerIdentityExecHandoff`](https://github.com/ibis-ssl/Duck/blob/75e6ec2b1d1508021e422c4cc1148d5be89f2f1b/Testing/Duck.Testing.AppHost/ContainerIdentityExecHandoff.cs#L189-L209) はまず起動時と同じ接続先を指定して `docker info` を再実行し、取得した実行環境IDが起動時に解決した期待値と一致することを確認する。不一致ならその場で拒否し、`inspect` と `exec` へ進まない。
- 実行環境IDが一致した場合だけ `inspect` で完全ID、実行中状態、当該AppHostの `run-id` と役割ラベルを照合し、すべて一致した対象へ `docker --context <context> exec -i <完全ID> dotnet Tracker.RuntimeHost.dll --identity-control` を行う。
- 確認に失敗した場合は `exec` しない。
- HTTPの宛先、名前解決、ポート番号は対象選択に使わず、AppHostは利用者のDocker設定や接続設定を変更しない。

DCP/AppHostは資源の作成・起動・停止・削除を引き続き単独で管理する。`exec` は既に起動した対象コンテナ内でRuntimeHostの同梱アセンブリを起動し、診断識別子だけを渡す。別の起動管理者は作らず、Dockerイメージや外部資源、コンテナの起動・停止・削除は操作しない。

### ソケットで識別情報を受け渡す

常駐RuntimeHostはコンテナ内の固定位置 `/tmp/duck-runtime-identity.sock` で待ち受ける Unixソケットを使い、診断制御を受け付ける。

`--identity-control` の短命プロセスは同じコンテナ内のこのソケットへ接続し、改行区切りJSONの `prepare` / `challenge` / `commit` を同じ接続で中継する。

`prepare` と `commit` には `RunId`、`ResourceId`、役割名、完全な `ContainerId`、`Generation` を含め、両者の識別情報を一致させる。

常駐プロセスは起動ごとに新しい `BootId` を持ち、`challenge` で返す。

AppHost側は前回受理した `BootId` と比較し、同じ `ContainerId` でもRuntimeHostプロセスが再起動していれば `Generation` を増やしてから、同じ接続へ `expectedBootId` と同じ識別情報一式を `commit` する。

常駐側は `BootId` と識別情報一式の一致を再確認してから受理する。

### 資源キーを確定する

起動時に `ResourceId` が未確定の経路では `ExpectedRole` だけを事前固定し、`ResourceId` 未設定の間は診断を未帰属として503にする。

役割名が一致する `prepare` は候補確認に限り、`ResourceId` を関連付けない。

同じ接続の `commit` が成功した時だけ `ResourceId` を確定する。

`ResourceId` を起動時に明示する既存経路は従来どおり厳格一致させる。

- AppHostが新たに起動した場合は新しい `RunId` で世代状態を開始し、別の所有者が管理する資源へ `exec` しない。
- RuntimeHost起動時点ではコンテナIDと資源キーがまだ確定していない場合があるため、その経路では役割名だけを期待値として保持し、受渡し完了まで診断識別情報を未帰属とする。
- 新しい識別情報を受理した時点で診断状態と受信時刻を原子的に初期化し、次の正常な受信が観測されるまでは厳格な準備判定を503に保つ。
- 完全IDの欠落・不正、資源ID・役割名・実行IDの不一致、世代後退、同じ世代で異なるコンテナID、`challenge` 後の `BootId` 変化は拒否する。
- 同じ識別情報の再送は冪等とし、既存の新鮮な証跡を不必要に消さない。

このソケットはコンテナ内の制御面であり、ホストへ公開しない。

認証情報や識別子をURL、Dashboard、通常ログへ出さない。

単体試験ではDocker `exec`、DCPの実行環境、イメージ取得・起動を使わず、制御プロセスと同じコンテナソケットの契約まで確認する。

実Docker Desktopでの `exec`、資源通知、コンテナ起動、UDP通信、ホストポート公開の確認結果は実機の報告に分けて記録する。

単体試験の成功をこれらの実証へ置き換えない。

RuntimeHostへの識別情報受渡しはUDPパケットの送信元コンテナを暗号学的に証明するものではない。

## DebugHost のデバッグと記録

Windows の開発環境から、DCP が起動した `debug-host` に接続する。デバッグ用イメージには同じ版のソースコードから作成した実行ファイル、対応する移植可能なデバッグ情報ファイル、`/vsdbg/vsdbg` を事前に含める。実行中のコンテナへの依存追加やデバッグ用 TCP ポート公開を前提にしない。

ここで説明する CaptureOn は DebugHost の比較・診断セッションであり、試合録画の単一 MCAP とは別の保存経路である。試合録画のデータ契約は[録画設計](../DebugHost/match-recording-design.md#試合録画のデータ契約)を参照する。

1. Dashboard／DCP の資源情報から、当該実行の `debug-host` の完全なコンテナ ID と イメージのハッシュ値 を取得する。期待する実行 ID・資源 ID・イメージと照合し、名前だけで対象を選ばない。
2. Windows の .NET デバッグ環境で、Docker Desktop の明示的な `desktop-linux` 接続先を指定した `docker.exe --context desktop-linux exec -i <完全ID> /vsdbg/vsdbg --interpreter=vscode` を接続用の標準入出力として使う。コンテナ内の `dotnet Tracker.DebugHost.dll` のプロセスIDを選ぶ。デバッグ環境の `pipeTransport`、`processId`、`sourceFileMap` に、この接続と `/src` → Windows の同じ版のソースコードの絶対パスを設定する。
3. 停止位置とソースコード／デバッグ情報ファイルの一致を確認する。停止中は受信の新しさが失われ得るため、通信受入の計測時間から除き、再開後に準備確認をやり直す。切断はデバッグ接続だけを終え、コンテナの作成・停止・削除は DCP に任せる。
4. 再作成後は新しい完全 ID とプロセスIDを取得し直す。旧 ID へ再接続しない。Windows の開発環境、事前配布したデバッガー、同じ版のソースコード対応の成立は後続の確認対象である。

比較構成では `DebugHostCaptureMountSettings.CreateCapture` で実行ごとの保存先を作り、`ApplyTo` でコンテナに割り当てる。実行時の書込みと停止後の保存は受入条件で確認する。

利用者はブラウザーで CaptureOn を開始し、終了時に CaptureOff とファイルの書き出し完了を確認する。raw vision、診断、三つの追跡情報、送信元情報、時刻対応、記録の一覧を同じ記録保存先に残す。Windows の保存先から保存先全体を複製して取り出し、関連ファイルを分離しない。DCP の通常停止・後始末は Windows の記録を削除しない。記録の削除は利用者の別操作とする。

同じ起動中は `/diagnostics` で再生する。後日の再生専用起動では、記録の保存先を `/data/replay` へ読み取り専用で割り当て、`VisionReceiver__PacketCapture__DirectoryPath=/data/replay`、記録無効の設定で開く。記録と再生が相互に書き換えないこと、終了後の再読と 送信元識別子 の保持を後続実装・受入で確認する。

### 記録先の割り当て

AppHost は通常の比較起動で生成した実行IDが安全な単一値であることを検証し、指定した基準から保存先までの既存要素に `FileAttributes.ReparsePoint` 属性がないことを確認する。

`%LOCALAPPDATA%\Duck\Aspire\<run-id>\captures` がまだ存在しないことを確かめてから、その実行だけの保存先として作成する。

既に存在する保存先は他の所有者の可能性があるため変更せず、起動前に失敗させる。

起動中のDCPによるコンテナ再作成では同じAppHostが保持する割当てを再利用する。

`DebugHost` の `/data/captures` へ読み書き可能で割り当て、`VisionReceiver__PacketCapture__DirectoryPath=/data/captures` を渡す。

通常停止、再作成、`CaptureOff` はホスト保存先を削除しない。

### 再生専用モードの制約

- `VisionReceiver__PacketCapture__DirectoryPath=/data/replay` と記録無効を設定し、視覚入力のUDP受信、追跡データのUDP受信・送信、自動記録を開始しない。
- `CaptureOn` のUI操作と実行制御による有効化要求は明示的な不可結果を返し、状態を変更しない。
- 再生元は作成・書込み・削除せず、読み取りAPIは既存契約を使う。
- 相対パス、存在しない保存先、実行IDとして安全でない値は割当て前に拒否する。
- `ReplayOnly` と他のAppHost選択モードを同時に指定した場合は、別構成へ切り替えず起動前に拒否する。

`Testing:DebugHost:CaptureRootPath` は AppHost 構成試験で一時領域を基準にする任意設定である。指定値を基準の場所として扱い、その配下に `Duck/Aspire/<run-id>/captures` を作成する。通常起動では `%LOCALAPPDATA%` を基準にする。

## DCP 限定診断の実行条件

明示設定 `Testing:NamespaceProbe:GenerateModel=true` だけで選ぶ診断入口を使う。この診断は DCP の共有候補を対象とする。採用済みの Docker Compose 構成では共有対象の周辺サービスに `network_mode: service:cm4-sim` を生成し、CM4 が名前空間を所有する。設定値が未指定または明示的に無効なら既存構成を保ち、不正な値で通常起動へ切り替えない。既存の単独実行、映像専用、四資源、再構成、再生専用、比較構成との併用は起動前に拒否する。設定が無効な場合は既存の資源登録と選択順序を保つ。既定の共通排他ファイルと実行名の検証も保つ。

この入口は `builder.Resources` と実際の注釈・引数を読み、秘匿情報やホストの絶対保存先を含めないJSONを標準出力へ返す。`Build`、`Start`、`Run`へ進まず、DCP・コンテナ・HTTP待受を起動しない。ホストへの生成物の保存先や、未実装の実行切替設定は追加しない。

通常のテストでは環境変数 `DUCK_I81_NAMESPACE_DCP_PROBE_ENABLED` が未指定なら未実行として記録し、成功に数えない。値が存在する場合は `true` だけを有効値とし、それ以外の値はDCP開始前に失敗させる。有効時は `DUCK_I81_NAMESPACE_DCP_EXPECTED_ENGINE_ID` と一意な `DUCK_I81_NAMESPACE_DCP_RUN_ID` を必須とする。既存のDocker 接続先は変更せず、読み取り専用の実行環境ID、実行IDラベル、固定イメージの固定版識別子/保存済み配布物、既存発行物の必要ファイルを照合する。不一致、値の欠落、既存実行ID衝突、イメージまたは発行物の欠落時は、資源を開始・取得せず失敗させる。新しいイメージ取得・ビルド・依存導入は行わない。

有効な場合だけ同じ生成処理から所有元と依存側の標準 `ContainerResource` を一つずつ登録し、AppHostを明示的に開始する。固定版識別子の既存ASP.NET Coreイメージは `ImagePullPolicy.Never`、既存発行物は読み取り専用で割り当てる。所有元は `127.0.0.1` の動的TCP公開だけを持ち、依存側にはホスト公開を持たせず、`--network container:<owner>` と既存の開始依存を使う。初回2資源と、所有元・依存側それぞれ1回の再作成を観察し、完全ID、実行ID/役割ラベル、現在の実行環境、所有元IDに対する依存側 `HostConfig.NetworkMode`、公開TCPを読み取り専用確認する。最大4つのコンテナ世代を記録する。構成生成だけの検査、構成JSON、プロセス起動、作成成功を、DCPの実合成・再作成追従またはアプリケーション通信の証明に置き換えない。

`StartAsync` から再作成・読み取り検査・後片付けまで、各回の上限を60秒とする。一回の実行中は自動再試行しない。

標準ブリッジを検査する場合は、対象2資源の完全 ID、所有ラベル、固定イメージ、所有元だけの動的公開を照合する。各資源を一度再作成して識別を取り直し、各回2資源・最大4世代・60秒の範囲で回収する。


| DCP 限定診断の条件 | 判定と処理 |
| --- | --- |
| 次の実行を始める前 | 前回の終了・結果・所有完全 ID と残存状態を確認する。終了不明なら保存したプロセス ID・開始時刻・引数と所有資源を読み取り専用で照合し、重複起動しない。 |
| 期限到達または失敗 | 追加の再作成を止め、残り時間内に DCP の通常停止で当該実行・役割ラベルと完全 ID が一致する所有資源だけを回収する。超過時は残存 ID・状態を記録して失敗／未完了とする。強制終了・手動削除は行わない。 |
| 標準ブリッジの識別 | 単一接続の名前・完全 ID・IPv4 を照合する。作成指定が完全 ID、検査キーがその名前でも同一接続なら受理する。`mode` は `default`・当該名・当該完全 ID に限る。追加接続、異なる ID、禁止方式、不正なアドレスは拒否する。 |
