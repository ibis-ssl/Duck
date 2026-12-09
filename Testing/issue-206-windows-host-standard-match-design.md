# Duck #206｜Windows ホスト通常試合設計

この設計案は Windows 上の Duck RuntimeHost と既存 UDP 転送を使い、Docker 上の Crane（黄）と TIGERs（青）の試合を起動する。通常尺は前後半各300秒、休憩0秒、試合継続の実時間上限30分とする。固定起点は PR #212 の `2d67e55`。 [固定コミット](https://github.com/ibis-ssl/Duck/commit/2d67e55c24bdd5dea620dc5ea2ec21edc92fa651)

`--play-windows-match` と Windows/Docker 混在の起動・尺選択は、レビュー対象 `f1e30d8` のコードには未実装である。以下の起動例・設定選択・受入手順は実装目標であり、既に実行できる引数や取得済みの試験結果を示さない。

![Windows ホストと Docker の試合資源](issue-206-windows-host-standard-match.dio.svg)

| 図の識別子 | 配置・役割 | 責務 |
| --- | --- | --- |
| W1 | Windows の AppHost | 試合資源と所有範囲を管理し、Game Controller の既存のループバック制御口で試合を進める。 |
| W2 | Windows の Duck RuntimeHost | ループバックでビジョンを受信し、選択した WSL 仮想 NIC にトラッカーを送信する。 |
| B1 | Windows／Docker の UDP 転送 | 各環境内のマルチキャストと境界のユニキャストを接続する。Docker 側の転送は CM4 の名前空間を共有する。 |
| D1 | Simulator、CM4 simulator、Crane、Game Controller | 現行 Windows 構成を維持する。CM4 が名前空間を持ち、Simulator がビジョンを生成し、Game Controller が審判情報を配信する。Simulator と Crane は既存のロボット通信を使う。 |
| D2 | `tigers-blue` | 同じ名前空間でビジョンと審判情報を受け、既存の青側設定で Simulator へ操作を送る。 |
| D3 | `autoref-tigers` | ビジョンと審判情報を受け、AutoRef のトラッカー出力を専用宛先へ送る。Game Controller には専用の TCP 接続で試合事象を報告する。 |
| D4 | `ssl-log-recorder` | 同じ名前空間でビジョン、トラッカー、審判情報を購読し、実行専用の領域に記録を残す。 |

図は配置と責務を示す。既存の送受信の方向とポートは [Windows／Docker UDP 転送設計](duck-development-udp-design.md)を参照する。

## 起動と時間設定

Windows、.NET 10 SDK、Docker Desktop の `desktop-linux`（`linux/amd64`）、既存の WSL 仮想 NIC 選択条件を前提とする。実装後の目標起動例は次のとおりである。

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --play-windows-match
```

この設計でいう専用コマンドは、役割ごとに定めた通常タグを取得元・実行環境・権限の検査後に自動取得し、同じ実体から準備、発行、AppHost と全役割の起動を行う目標である。既存コードにこの引数はまだなく、`--windows-match-diagnostic --half-seconds` は診断だけの設定であり、短縮尺の選択として流用しない。既存モードの構成・既定値・検査を変更せず、専用モードとの併用は拒否する。

受入側は各試行の計画行で「短縮」または「通常尺」を選ぶ。起動側はその選択を同じ `RunId` の実行設定として解決し、Game Controller 設定と `MatchController__MaximumDuration` の実効値を保存する。選択用 CLI 引数名は設計しておらず、追加の引数が実装済みとは扱わない。

| 確認項目 | 短縮 | 通常尺 |
| --- | --- | --- |
| 前後半 | 各45秒。両半が自然に満了する。 | 各300秒。両半が自然に満了する。 |
| ハーフタイム | 起動時に選ばれた試合設定の実効値を読み戻して記録する。値は仮定しない。 | 0秒。 |
| 試合継続上限 | 00:05:00（試合開始後5分）。 | 00:30:00（試合開始後30分）。 |
| 正規終了 | 記録した休憩と正規の段階遷移を経て `POST_GAME` になる。手動停止、段階飛ばし、時計の書換え、上限による途中終了は不合格。 | 時計満了、休憩0秒、正規遷移、`POST_GAME` の証拠をすべて満たし、30分以内に完走する。 |
| AppHost 直接起動の矛盾 | 短縮の要求値00:05:00と異なる明示値は、資源登録前に拒否する。未指定なら短縮尺から解決する。 | 通常尺の要求値00:30:00と異なる明示値は、資源登録前に拒否する。未指定なら通常尺から解決する。 |

設定先のキーは Game Controller の `game.normal.half-duration` と `game.normal.half-time-duration`、および `MatchController__MaximumDuration`。起動時は選択尺に対応する継続上限（短縮00:05:00、通常尺00:30:00）を AppHost に明示的に渡し、同じ正規キーに対応する継承環境値より優先する。短縮尺の休憩時間はその起動で選んだ設定の実効値を読み戻して記録し、通常尺は0秒とする。

### Windows 側の試合継続上限

レビュー対象の現行コードでは、Windows 診断用 `WindowsDevelopmentMatch` の上限は固定5分である。同じ値を `CancelAfter` と `ContinueMatchUntilPostGameAsync` の終了待ちへ渡している。AppHost は `Testing:WindowsMatch:ResultDirectory` がある場合にこのサービスを登録し、起動スクリプトは診断モードでだけこの設定を渡す。別にある `MatchController__MaximumDuration` は Docker の試合制御コンテナへ渡す値であり、Windows 側の待ち時間には接続されていない。従って現行コードは Windows 側で通常尺30分を扱わず、`--play-windows-match` も未実装である。 [診断サービスの固定上限](Duck.Testing.AppHost/WindowsDevelopmentMatch.cs#L35)・[進行と終了待ち](Duck.Testing.AppHost/WindowsDevelopmentMatch.cs#L156-L159)・[登録条件](Duck.Testing.AppHost/Program.cs#L1076-L1088)・[診断設定の注入](../scripts/start-duck-simulation.cs#L148-L153)・[Docker 側の上限設定](Duck.Testing.AppHost/Program.cs#L1171)

設計上の `--play-windows-match` では、起動側が選択した尺に応じて短縮なら `MatchController__MaximumDuration=00:05:00`、通常尺なら `00:30:00` を AppHost に明示的に渡す。Windows 側の試合進行サービスは選択尺から解決した同じ値を `TimeSpan` として受け取り、進行キャンセルの期限と `ContinueMatchUntilPostGameAsync` の終了待ちの両方に使う。Docker 内の試合制御コンテナだけに設定して Windows 側の待ち時間は既定値のまま、という構成にしない。この接続は設計目標で、コードにはまだない。

AppHost を直接起動するときは、短縮または通常尺の選択を確定した後、資源を登録する前に `MatchController:MaximumDuration` の実効設定を照合する。短縮の要求値は5分、通常尺は30分であり、明示設定が選択尺の要求値と異なる場合は試合資源を登録・起動せず拒否する。値が未指定なら選択尺から5分または30分を解決する。ランチャー経由では選択尺の明示設定を継承環境値より優先し、同じ解決値を Windows 側の進行キャンセルと終了待ちへ渡す。

受入計画の尺選択は試行単位で行い、3回の短縮試行の後に通常尺を1回選ぶ。実装では Game Controller の共通雛形を RunId 専用に複製し、延長・準備時間・元の雛形は変更しない。設定と試合証拠は `artifacts/duck-simulation/<StackId>/<RunId>/` に置き、排他的に新規作成する。同じ保存先があれば起動を止める。Game Controller の `/config/ssl-game-controller.yaml` は読み取り専用で接続し、初期状態・実行設定・継続上限を同一実行に結び付ける。

Windows 実行と UDP 転送はいまは `base` に限定され、青側・AutoRef・記録役は `MatchMode` の DCP 資源として登録される。専用モードに限り既存 Windows 構成に3役を Docker のサービスとして追加する。試合開始の制御と証拠採取は PR #211 の Windows 診断を参照し、新モードの時間設定を使う。#204 の配置・得点後処理と #217 の終了判定は対象外とする。 [Windows 起動の制約](Duck.Testing.AppHost/Program.cs)・[既存の試合資源](Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs)・[PR #211](https://github.com/ibis-ssl/Duck/pull/211)

## AutoRef の通信

| 送信元 → 受信先 | 経路 | 内容 |
| --- | --- | --- |
| Game Controller → 青側、AutoRef、記録役など | `224.5.23.1:11003/UDP` | Game Controller が `-publishAddress` に配信する審判情報。AutoRef の `--refereeAddress` はこの情報の入力。 |
| AutoRef → AutoRef 専用送信先 | `224.5.23.2:10010/UDP` | `VisionTrackerSender` の出力。Crane、Game Controller、Duck 用の記録役はこの宛先を購読しない。 |
| AutoRef → Game Controller | 共有名前空間内の `10007/TCP` | `AutoRefRegistration` に続き、`AutoRefToController.game_event` で検出した事象を報告する。 |
| Game Controller → AutoRef | 同じ TCP 接続 | `ControllerToAutoRef.controller_reply` で応答する。 |

`autoreferee.xml` は審判情報の取得元に `NETWORK` を選び、AutoRef 側の `gameControllerPort` を `10007` に設定する。Game Controller の雛形も `server.auto-ref.address: :10007` を指定する。固定の通信定義が示す方向と、実イメージの接続・登録・応答の観測を分けて扱う。 [AutoRef 設定](Duck.Testing.AppHost/Fixtures/match/autoreferee.xml)・[Game Controller 設定](Duck.Testing.AppHost/Fixtures/match/ssl-game-controller-match.yaml)・[固定通信定義](https://github.com/RoboCup-SSL/ssl-game-controller/blob/9b0765fe7a07a55124f6ee957d4559348462d227/proto/rcon/ssl_gc_rcon_autoref.proto)・[TCP 待受](https://github.com/RoboCup-SSL/ssl-game-controller/blob/9b0765fe7a07a55124f6ee957d4559348462d227/internal/app/rcon/server.go#L125)

既存構成の AutoRef に渡す `--trackerAddress 224.5.23.2:11010` は `VisionTrackerSender` の送信先である。専用モードでは引数と有効な設定を専用の `224.5.23.2:10010/UDP` にそろえ、Crane が使う `224.5.23.2:11010/UDP` に AutoRef 出力が流れないことを起動後に確認する。両宛先は Docker 内で分離し、AutoRef 用送信先を Windows へ公開・転送しない。ビジョンと審判情報の受信、および `10007/TCP` の登録・報告・応答は維持する。 [既存の引数](Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs#L368-L394)・[固定イメージと公開実装の監査](../reports/issue53-autoref-source-audit-20261108.md)

青側の既存雛形は `VisionTrackerSender` を `224.5.23.2:11010/UDP` に設定している。専用モードではこの出力を無効にし、Duck からのトラッカー出力と同じ宛先への混入を防ぐ。青側の操作と審判情報の受信は維持する。 [青側設定](Duck.Testing.AppHost/Fixtures/match/simulation_protocol_tigers.xml)

## Duck 出力の照合

起動側は各試行で、所有する Windows の Duck に一意の `Tracker:Uuid` を設定し、`Tracker:SourceName` とともに実行識別子へ結び付けて記録する。照合の起点は Duck が生成した `TrackerWrapperPacket` の `uuid`、`source_name`、`tracked_frame.frame_number` と電文の SHA-256 とする。転送は電文を変更せず、Linux 側の再送で UDP の送信元が変わっても、これらの値は Duck の出力に由来する。受信側の送信元アドレスだけでは生成元を判定しない。 [Duck の電文生成](../Tracker/Tracker.Core/Proto/TrackerPacketGenerator.cs)・[転送の契約](duck-development-udp-design.md#転送の契約)

同じ試行・観測区間で、Duck の送信、Linux 転送の再送、Crane の製品側で復号・採用した電文を上記の値で照合する。Crane では採用時刻または処理順を、その入力で更新された新しい `/world_model` の観測と結び付ける。採用元が特定できない場合は照合に必要な受信・採用記録を検証側で採取する。Duck の電文と結び付かない `tracker_detected` と `available_tracker` の `true`、AutoRef や青側の出力、別試行の電文は合格に数えない。Duck 由来の照合に欠測や不一致がある場合、または AutoRef 出力が Crane 用宛先に現れた場合は不合格とする。

## 役割イメージ取得と識別

専用モードで選ぶイメージ参照の現行の設定元は `FixedMatchDocker.StandardMatchImages` と `ResolveStandardImageSettings(standardMatch: true)` である。通常起動はこの役割別参照の現在のタグ先端を自動取得する。受入でも各試行で同じ設定元から実取得し、取得した実体を Windows 起動側へ引き渡す。次表は設定元を示すもので、受入前にタグ先端やダイジェストを固定入力として用意する要求ではない。

| 役割 | 現行の設定元と選択参照 |
| --- | --- |
| `simulator` | `Testing:Simulator:ImageTag`（専用モード値 `latest`）。`ghcr.io/ibis-ssl/framework-simulatorcli:latest` |
| `cm4-sim` | `Testing:Cm4Sim:ImageTag` の `Cm4Tag`。`ghcr.io/ibis-ssl/orion-cm4-sim:{Cm4Tag}` |
| `game-controller` | `StandardMatchImages` の `robocupssl/ssl-game-controller:latest`。通常尺用 `GameControllerReference`（診断・基本モード用）とは区別する。 |
| `crane` | `Testing:Crane:ImageTag`（専用モード値 `scenario-develop`）。`ghcr.io/ibis-ssl/crane:scenario-develop` |
| `tigers-blue` | `StandardMatchImages` の `tigersmannheim/sumatra:latest` |
| `autoref-tigers` | `StandardMatchImages` の `tigersmannheim/auto-referee:latest` |
| `ssl-log-recorder` | `StandardMatchImages` の `robocupssl/ssl-log-recorder:latest` |
| B1 転送イメージの基底 | [現行の転送用ビルド定義](Duck.Testing.DevelopmentUdpTransfer/Dockerfile#L1) は `mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3` を使う。通常タグではない。 |

B1 の基底は現行レシピに固定された参照で、ここでは説明例として取得・照合する。7役の通常タグを事前固定する要求ではない。共有ビルド定義や隣接するイメージ設定は変更しない。

実装では役割表の設定元から参照を選び、同じ試行の準備計画と AppHost 登録に渡す。通常起動と受入の違いは取得頻度である。通常起動は必要なイメージを自動取得し、取得検査を行って利用する。受入は各回新規クローンと同じ候補のビルド後、同じ Docker 実行環境で7役の通常タグをそれぞれ取得し、さらにB1の現行固定基底を取得・照合する。その試行で取得した実体を起動側へ渡し、タグを再解決せず起動する。利用者に別の取得操作や追加入力を求めない。既存の取得元・権限検査、通信定義、診断モードの判定を維持する。 [役割参照と設定元](../scripts/start-duck-simulation.cs#L2323-L2357)・[標準試合のイメージ一覧](../scripts/start-duck-simulation.cs#L2432-L2465)・[現行の転送用ビルド定義](Duck.Testing.DevelopmentUdpTransfer/Dockerfile#L1)

各 `RunId` は試行専用のクリーンな取得・構築環境を使い、開始時の空状態を記録する。各Runの新規クローン内で候補SHAを確認し、AppHostをビルドし、転送プロジェクトを発行する。Docker実行環境、コマンド、開始・終了時刻、終了値、標準出力・エラー出力、AppHost成果物と転送の発行成果物のマニフェスト／ハッシュをRun記録に残す。実際に起動したAppHost成果物と、転送用イメージを構築した発行成果物がその記録と同一であることを照合する。別Runや過去のビルド・発行成果物、ビルドキャッシュは受入証拠に使わない。試行専用環境の隔離・空状態を確保できなければ、その試行を合格にしない。

`StandardMatchImages` に併記されている `PinnedReference` と `PlatformDigest` は既存の固定入力検査用の値であり、新しい受入試行の事前入力や期待ダイジェストには使わない。受入は通常参照をその都度取得し、その Run で実際に解決した値を記録・照合する。通常起動と既存診断の現行設定はこの設計変更だけでは書き換えない。

7役はそれぞれ通常タグをレジストリで解決して取得し、タグと選択した `linux/amd64` マニフェストダイジェストを記録する。B1基底はタグ解決をせず、現行レシピ指定の `mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3` のマニフェストを取得・照合する。各取得で Docker Engine・実行環境名、レジストリと取得元、参照、開始・終了時刻、終了値、標準出力・エラー出力、取得イメージIDをRun記録に残し、通常タグの解決と固定ダイジェスト取得を別項目にする。

各試行の取得・構築環境はRun専用とし、取得開始前に既存イメージと取得キャッシュ、既存ビルド成果物とビルドキャッシュを空にする。Run中に生成したイメージ・キャッシュはそのRunの証拠と出所を記録し、前回Runや他作業のものと区別する。クリーン状態や隔離を証明できない、前回・共有キャッシュを使った、またはレジストリ解決を確認できない試行は合格にしない。クリーン化で削除してよいのは当該Run専用環境の資源だけとし、他作業の共有資源は削除・変更しない。

イメージの各識別子は混同せず記録する。レジストリから取得したイメージは、Run ごとに参照・取得元・選択された `linux/amd64` マニフェストダイジェストと、Docker が返す通常の `DefaultImageId` および選択プラットフォームの `PlatformImageId` を対応付ける。マニフェストダイジェスト、通常イメージ ID、プラットフォームのイメージ ID は別々の値として保持する。コンテナ起動後はDockerのコンテナ情報 `.Image` に返る稼働イメージ ID を読み、直接取得した役割では同じプラットフォームの取得済みIDと一致することを確認する。

派生イメージではさらに、ビルドに実際に選ばれた基底の参照・`linux/amd64` マニフェストダイジェスト・ローカルイメージ ID を取得記録に結び付け、取得済み基底 ID とビルドで使った基底 ID を照合する。転送イメージでは現行レシピの固定 `FROM` 参照を使い、隣接する共有ビルド定義やタグを変更しない。構築後は派生イメージの出力 ID を記録し、起動後のコンテナイメージ ID と一致することを確認する。別の設定が基底に選ばれた、同一 Run 内で取得・構築・稼働 ID が一致しない、または証拠が欠けた場合はその試行を失敗段階と理由付きで記録する。Run専用のクリーン環境で作られた同Run内の資源だけを利用し、既存・外部キャッシュの再利用は認めない。手元の存在確認や過去の取得記録だけは受入証拠に数えない。

取得拒否・証拠欠落は対象、段階、理由を記録して試行を止める。設定緩和、別取得経路・環境、共有キャッシュ消去で合格扱いにしない。共有キャッシュは読取・削除・変更しない。

通常タグ参照組と各Runで得た `linux/amd64` マニフェストダイジェストで受入系列を識別する。タグ先端が変われば事実を記録し、系列を分けて短縮3回連続から判定する。ダイジェストは取得後に記録し、事前固定しない。

## 受入試行の順序

![受入試行の順序と担当間の引き渡し](issue-206-windows-host-standard-match-acceptance.dio.svg)

図の番号は下の手順と対応する。実線は操作・引き渡し・転送、破線矢印は観測した証拠を示す。番号は確認の順序を示し、試合中の観測は同じ実行で行う。図は担当間の関係を示す概念図である。

正式受入は実装後の `--play-windows-match` のみで行い、下記1〜5を各試行で実施する。短縮尺を3回連続で合格させた後、通常尺を1回合格させる。対象外の比較は構成で区別する。Docker 内で Duck が動く試合構成は準備確認に限り、診断モードは正式受入外とする。具体的な `--play-match` の起動配置はこの設計で固定せず、変更後もその時点の構成で準備可否だけを確認する。

| 番号 | 確認箇所 | 担当間の引き渡し |
| --- | --- | --- |
| 1 | 準備 | 検証側はRun専用のクリーンな取得・構築環境を確保する。新規クローンで候補SHAを確認し、AppHostをビルド、転送を発行する。7役は通常タグをレジストリで解決し、B1は現行固定基底の指定ダイジェストで取得する。開始時の空状態を示せなければ合格にしない。開始／終了時刻、Docker環境・取得元、終了値・出力、取得・構築キャッシュの状態、候補SHAと各成果物／イメージIDを同じ `RunId` に記録し、起動側へ渡す。 |
| 2 | 起動・稼働照合・通信 | 起動側は同じ `RunId` のAppHost成果物と準備済みローカルIDを使い、タグを再解決しない。転送イメージが同Runの発行出力から構築された証拠も確認する。検証側は稼働IDを取得・構築出力IDと照合し、同じRunの新しいビジョンをDuckが復号した結果を記録する。Duck出力は選択NIC・動的ループバック・Linux転送を経てCraneとGame Controller双方に届くことを区間別に確認する。各区間の送受件数と観測時刻を記録し、全記録を同じ `RunId` にひも付ける。必要区間の受信数がすべて正でなければ不合格とし、0件または未採取も不合格とする。青TIGERsと黄Crane双方の指令が同じRunでSimulatorに届いた証拠も残す。UDP受信数だけでは合格にしない。 |
| 3 | 受信照合 | 検証側が Docker 側の Crane で採用した電文と新しい状態を照合する。 |
| 4 | 試合判定 | Windows 起動側が選択した尺の設定と実効値を照合し、各尺の満了・遷移・`POST_GAME` の基準で完走または途中終了を判定する。検証側は同じRunの青側入力・参加と両チームの指令到達を記録し、試合中の両機体の位置を時系列で採取して実動を判定する。 |
| 5 | 終了・片付け | Windows 起動側が終了結果と証拠を保存し、Windows の所有プロセスと Docker の所有資源を停止する。検証側が結果と残存を確認し、合否を付ける。 |

1. **準備**は同じ FA780 個体・起動構成で行う。短縮3回連続後に通常尺を1回とし、各回は空の別ディレクトリへ新規クローンする。Run専用環境の隔離・クリーン状態を確認できない場合は合格にしない。指定候補SHAへ切り替え、`git rev-parse HEAD` が一致することを確認してから、そのクローンでAppHostをビルドし、転送を発行する。AppHostのビルド出力、転送の発行出力、コマンド、Docker実行環境、開始／終了時刻、終了値、標準出力・エラー出力、成果物マニフェスト／ハッシュを同じ `RunId` に記録する。実際の起動AppHostと転送イメージ構築入力がそれぞれこのRunの成果物であることを後続手順で証明する。7役の通常タグはレジストリで毎回解決して取得し、別途B1は現行レシピ指定ダイジェストのマニフェストを取得・照合する。両者の解決方法と記録を分け、取得ごとの環境、取得元、参照、開始／終了時刻、終了値・出力、Run開始時のクリーン状態を残す。転送イメージはそのRunの発行出力から構築し、使用基底・出力IDを記録する。全証拠を同じ `StackId` と `RunId` に結び付け、過去の取得・ビルド・発行成果物やキャッシュだけを合格根拠にしない。他作業の共有資源は削除・変更しない。
2. **起動・稼働照合・通信**では、Windows 起動側が同じ `RunId` の実際のAppHostビルド出力を起動し、準備済みイメージIDを使う。タグは再解決しない。転送イメージの構築入力が同じRunの発行成果物であることと、構築IDが起動コンテナIDと一致することを照合する。**検証側**は各コンテナの稼働イメージIDを取得し、直接取得役割は取得済みローカルID、派生役割は構築出力IDと照合する。派生ビルドで使った基底IDも同じRunの取得済み基底IDと照合する。不一致や欠測は失敗段階と理由を記録する。同じRunのSimulatorが新しく生成したビジョンの識別情報を、Duck側の実復号結果・時刻と結び付ける。UDP受信数だけでは合格にしない。Duck出力については、選択NIC→動的ループバック→Linux転送→CraneとGame Controllerの双方の順に、各区間の送信件数・受信件数・観測時刻を記録し、同じ `RunId` にひも付ける。全必要区間で受信数が正であることを確認し、0件または未採取の区間があれば不合格とする。青TIGERsと黄Craneの指令が同じRunでSimulatorに届いた受信記録も残し、他Runの証拠を混ぜない。
3. **検証側**は #128 の証拠として、所有する Crane の受信・採用と、新しい `/world_model` の `tracker_detected`、`available_tracker` がともに `true` であることを「Duck 出力の照合」に従って確認する。受信数または復号結果、採用と更新の対応、各観測時刻を同じ実行識別子で保存する。 [既存の状態採取](Duck.Testing.AppHost/WindowsDevelopmentMatch.cs)
4. **起動側**は計画行で選んだ尺と実効値を照合し、その設定に応じて合否を判定する。短縮なら両半45秒と記録した休憩値、通常尺なら両半300秒・休憩0秒・30分上限を適用する。どちらも時計満了、正規の段階遷移、新しい `POST_GAME` を同一 `RunId` の Game Controller 設定・履歴と審判情報で確認する。上限・手動停止・段階飛ばしで終了した場合は不合格とする。青側の入力・参加と、同じRunの試合中にSimulatorが受けた青TIGERsと黄Crane双方の指令記録を確認する。**検証側**が両方の機体の位置を時系列で採取し、変化を実測して合否を判定する。入場、Up状態、速度欄の非ゼロ値、経過時間だけでは実動の証拠にならない。どちらかの指令到達または機体の実動が欠ければ不合格とする。AutoRef のビジョンと審判情報の受信・登録・接続先、専用宛先への出力、記録役の出力、試合事象の報告と応答も同じ実行識別子に結び付けて記録する。
5. **起動側**は各試行の終了結果と証拠を実行専用の保存先へ書き出し、当該実行が所有する Windows プロセスと Docker 資源を既存の停止処理で片付ける。試合の中断や証拠保存の失敗でも、所有範囲内の片付けを行う。途中停止時は、最後に観測した審判段階・現指令・次指令、ボールと機体の配置または配置操作の観測、試合再開の有無、停止理由と時刻を保存する。取れなかった値は未観測と記し、値の欠落を事象なしと扱わない。起動前の取得拒否等では検証側が失敗段階と理由を保存する。**検証側**は保存結果の読み戻しと所有資源の残存確認を行い、片付け結果と合わせて試行の合否を付ける。

資源登録の検査では配置・既定値・設定先・名前空間・旧モードの回帰を確認する。取得記録、ローカルID、稼働ID、必須経路の全受信、Duckの復号、両機体の実動、試合完走、片付けは別の証拠で確認する。**検証側**は、同じ FA780 個体・同じ実装候補 SHA（各新規クローンの実際のビルド候補と一致）・同じ起動構成の下で、各Runが専用のクリーンな取得・構築環境を使い、各役割の通常タグ先端の組み合わせが同じで、全試行内の取得・構築・稼働ID照合に加え、Duck出力の全必須区間到達と青TIGERs・黄Crane双方の指令到達・実動を確認できる、異なる `StackId` と `RunId` の短縮試行3回連続と通常尺試行1回を合格と判定する。クリーン環境の隔離・空状態が確認できない場合、または前回・共有キャッシュが使われた場合は合格にしない。必要区間の0件・未採取、Duck復号の欠落、いずれかの指令未到達・機体未実動、短縮試行の失敗、中断、その他の欠測、環境・候補・起動構成またはいずれかのタグ先端の変更、別実行の証拠混在、片付けの確認不能があれば新しい系列として短縮3回連続から判定する。通常尺の失敗または証拠不足も総合受入を不合格とする。**課題担当**は各試行の FA780 識別子、候補 SHA、設定・取得・構築・稼働・通信・機体動作・実行証拠の参照、途中停止理由と連続数、受入可否を報告へ反映する。 [過去の実測記録](../reports/issue-128-windows-match-evidence.md)

## レビューの適用範囲

この設計改訂により、以前の独立レビューが確認した固定イメージ参照、事前の固定ダイジェスト、同一固定入力を前提とする受入系列の判定は再利用できない。自動取得、試行ごとの実取得、取得と稼働イメージの試行内照合、タグ先端が変わった場合の系列判定が新たなレビュー対象となる。既存の独立レビュー報告は履歴として保持する。


## 通常尺の終了判定

同じ `RunId` の Game Controller の設定・状態・操作履歴と、審判 UDP の段階・残り時間・現指令・指令番号を時刻と順序で対応付ける。次の証拠をすべて確認して通常尺の1試行を合格とする。

| 確認箇所 | 必要な証拠 |
| --- | --- |
| 前半と後半の時計 | `NORMAL_FIRST_HALF` と `NORMAL_SECOND_HALF` のそれぞれで、設定された300秒から試合時計が進み、当該段階のまま残り時間が0以下になった満了を Game Controller の状態・履歴で確認する。審判情報の段階と時計を対応させ、時計を書き換えたり飛ばしたりしていないことを操作履歴で確認する。 |
| 前半から後半へ | 前半満了から `NORMAL_HALF_TIME`、`NORMAL_SECOND_HALF_PRE` を経て後半が開始した順序を確認する。休憩の設定値と開始時計が0秒で、休憩の計時を挟まず正規に遷移した証拠を残す。休憩が短く UDP の標本に入らない場合、その遷移は Game Controller の状態履歴で補い、前後の審判情報と照合する。 |
| 後半から終了へ | 後半満了後の正規の終了操作と `POST_GAME` を両方の観測で確認する。起動側が `END_GAME` を自動実行する場合は、直前の Game Controller の後半段階・満了時計・提示された操作と、審判 UDP の後半段階・指令番号を同じ実行の時系列で記録する。その操作と後続の `POST_GAME` を結び付ける。 |
| 途中終了と証拠不足 | 手動停止、段階飛ばし、得点差での早期終了、期限切れ、または両半の満了や遷移の証拠不足は、通常尺の合格に数えない。#217 で扱う得点差での早期終了は正規の試合終了として別に記録する。 |

[審判の段階・残り時間の定義](https://github.com/RoboCup-SSL/ssl-game-controller/blob/9b0765fe7a07a55124f6ee957d4559348462d227/proto/state/ssl_gc_referee_message.proto)・[終了操作が提示される条件](https://github.com/RoboCup-SSL/ssl-game-controller/blob/9b0765fe7a07a55124f6ee957d4559348462d227/internal/app/engine/process_continue_next_action.go)

## 制限事項

Windows標準の試験起動 `--play-match` では、PK（ペナルティキック）が確定したときの扱いを `--on-penalty stop|continue` で選ぶ。既定は `stop`。この章は設定を追加するための設計であり、公開版での動作確認とは別に扱う。

停止の判定には、同一試行の前半または後半で新たに取得した審判UDPとGame Controller APIを使う。指令と対象チームが一致する場合だけ、次のどちらかでPKを確定扱いにする。

- 現指令：審判UDPが青・黄いずれかの `PREPARE_PENALTY` を示し、APIの現指令も同じチームへの `PENALTY` を示す。
- 次指令：審判UDPとAPIで、現指令がともに `STOP`、または同じチームのボール配置であることを確認する。審判UDPの次指令が青・黄いずれかの `PREPARE_PENALTY` で、APIの次指令も同じチームへの `PENALTY` を示すときに限る。

片側だけの情報、以前の観測、不一致ではPK終了と判定しない。初回の時計進行を確認する前なら、その確認と同じ10秒枠の残り時間で、新しい審判UDPとAPIの情報を追加で観測する。

`stop` ではPKを観測した時点で試験の停止を要求する。DuckはそこからPK用の球配置や再開指令を送らず、結果を保存し、その試行が所有するWindowsプロセスとDocker資源を片付ける。ただし、観測前にGame Controllerが自動で進めた状態は巻き戻せない。PKが実施されなかった証明にもならない。停止期限までに結果を保存できなければ、試験は異常終了として扱う。

`continue` は従来の進行を保つが、PKの球配置や試合完走を保証しない。PK配置の改善は別課題 [#234](https://github.com/ibis-ssl/Duck/issues/234) に残す。得点、無効ゴール、場外後の配置・再開、審判の判定は変更しない。

| 記録項目 | 扱い |
| --- | --- |
| 終了事由・PK実施 | PKの観測で試験の終了を要求した結果を、途中終了として記録する。PKを実施したかどうかは確認済みとは扱わない。 |
| 時計満了・`POST_GAME` | 正式受入の条件は変えない。PKによる早期終了は短縮試合の3回連続完走にも、通常尺の完走にも数えない。 |
| AI実動 | 同じ試行のプレー中に青・黄双方がボールへ向かって動いたことを別に記録する。その後に配置・再開できなくても、AI実動の確認とは区別する。 |
