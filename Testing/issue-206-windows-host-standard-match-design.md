# Duck #206｜Windows ホスト通常試合設計

Windows 上の Duck RuntimeHost と既存の UDP 転送を使い、Docker 上の Crane（黄）と TIGERs（青）の通常試合を一度のコマンドで起動する。前後半は各300秒、休憩は0秒、試合継続の実時間上限は30分とする。固定起点は PR #212 の `2d67e55`。 [固定コミット](https://github.com/ibis-ssl/Duck/commit/2d67e55c24bdd5dea620dc5ea2ec21edc92fa651)

![Windows ホストと Docker の試合資源](issue-206-windows-host-standard-match.dio.svg)

| 図の識別子 | 配置・役割 | 責務 |
| --- | --- | --- |
| W1 | Windows の AppHost | 試合資源と所有範囲を管理し、Game Controller の既存のループバック制御口で試合を進める。 |
| W2 | Windows の Duck RuntimeHost | ループバックでビジョンを受信し、選択した WSL 仮想 NIC にトラッカーを送信する。 |
| B1 | Windows／Docker の UDP 転送 | 各環境内のマルチキャストと境界のユニキャストを接続する。Docker 側の転送は CM4 の名前空間を共有する。 |
| D1 | Simulator、CM4 simulator、Crane、Game Controller | 現行 Windows 構成を維持する。CM4 が名前空間を持ち、Simulator と Crane は既存のロボット通信を使う。Game Controller が審判情報を配信する。 |
| D2 | `tigers-blue` | 同じ名前空間でビジョンと審判情報を受け、既存の青側設定で Simulator へ操作を送る。 |
| D3 | `autoref-tigers` | 同じ名前空間でビジョン、トラッカー、審判情報を受け、Game Controller の AutoRef 用 TCP 接続へ試合事象を送る。 |
| D4 | `ssl-log-recorder` | 同じ名前空間でビジョン、トラッカー、審判情報を購読し、実行専用の領域に記録を残す。 |

図は配置と責務を示す。既存の送受信の方向とポートは [Windows／Docker UDP 転送設計](duck-development-udp-design.md)を参照する。

## 起動と時間設定

Windows、.NET 10 SDK、Docker Desktop の `desktop-linux`（`linux/amd64`）、既存の WSL 仮想 NIC 選択条件を前提とする。リポジトリ取得後、最上位で次を実行する。

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --play-windows-match
```

専用コマンドが固定入力の検査、不足分の準備、発行、AppHost と全役割の起動を行う。不足時は同じ呼び出しの中で既存の計画表示・取得承認を使う。以前の `--play-match`、`--windows-match-diagnostic`、保持構成や停止操作との併用は拒否する。既存コマンドの構成、既定値と検査はそのまま使う。

起動処理は確定した通常尺を AppHost の明示引数として渡す。同じ正規キーに変換される継承環境値より優先する。AppHost を直接起動した場合は、通常尺と矛盾する継続上限を拒否する。30分は Windows の試合継続と取り消しの限度に共通で使う。

Game Controller の共通雛形から `game.normal.half-duration` と `game.normal.half-time-duration` だけを変更した設定を作る。延長、準備時間、共通雛形は維持する。設定と試合証拠は `artifacts/duck-simulation/<StackId>/<RunId>/` に置く。設定は排他的に新規作成し、同じ保存先が存在すれば起動を止める。Game Controller の `/config/ssl-game-controller.yaml` に読み取り専用で接続する。初期状態と実行設定も同じ実行に結び付ける。

Windows 実行と UDP 転送はいまは `base` に限定され、青側・AutoRef・記録役は `MatchMode` の DCP 資源として登録される。専用モードに限り既存 Windows 構成に3役を Docker のサービスとして追加する。試合開始の制御と証拠採取は PR #211 の Windows 診断を参照し、新モードの時間設定を使う。#204 の配置・得点後処理と #217 の終了判定は対象外とする。 [Windows 起動の制約](Duck.Testing.AppHost/Program.cs)・[既存の試合資源](Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs)・[PR #211](https://github.com/ibis-ssl/Duck/pull/211)

## AutoRef の通信

| 送信元 → 受信先 | 経路 | 内容 |
| --- | --- | --- |
| Game Controller → 青側、AutoRef、記録役など | `224.5.23.1:11003/UDP` | Game Controller が `-publishAddress` に配信する審判情報。AutoRef の `--refereeAddress` はこの情報の入力。 |
| AutoRef → Game Controller | 共有名前空間内の `10007/TCP` | `AutoRefRegistration` に続き、`AutoRefToController.game_event` で検出した事象を報告する。 |
| Game Controller → AutoRef | 同じ TCP 接続 | `ControllerToAutoRef.controller_reply` で応答する。 |

`autoreferee.xml` は審判情報の取得元に `NETWORK` を選び、AutoRef 側の `gameControllerPort` を `10007` に設定する。Game Controller の雛形も `server.auto-ref.address: :10007` を指定する。固定の通信定義が示す方向と、実イメージの接続・登録・応答の観測を分けて扱う。 [AutoRef 設定](Duck.Testing.AppHost/Fixtures/match/autoreferee.xml)・[Game Controller 設定](Duck.Testing.AppHost/Fixtures/match/ssl-game-controller-match.yaml)・[固定通信定義](https://github.com/RoboCup-SSL/ssl-game-controller/blob/9b0765fe7a07a55124f6ee957d4559348462d227/proto/rcon/ssl_gc_rcon_autoref.proto)・[TCP 待受](https://github.com/RoboCup-SSL/ssl-game-controller/blob/9b0765fe7a07a55124f6ee957d4559348462d227/internal/app/rcon/server.go#L125)

青側の既存雛形は `VisionTrackerSender` を `224.5.23.2:11010/UDP` に設定している。専用モードではこの出力を無効にし、Duck からのトラッカー出力と同じ宛先への混入を防ぐ。青側の操作と審判情報の受信は維持する。 [青側設定](Duck.Testing.AppHost/Fixtures/match/simulation_protocol_tigers.xml)

## 固定入力の計画

| 使い道 | 専用モードで参照する固定入力 |
| --- | --- |
| D1 の4役 | Windows 診断の `FixedImages` から `simulator`、`cm4-sim`、`game-controller`、`crane` を採る。Game Controller と Crane は標準 DCP の対応役と固定参照が異なる。 |
| D2〜D4 | `StandardMatchImages` から `tigers-blue`、`autoref-tigers`、`ssl-log-recorder` を役割名で採る。 |
| B1 の Linux 転送の構築 | 検査済み `Dockerfile` の `FROM` と `FixedImages` の `transfer-base` を照合する。生成した転送イメージの識別子も記録する。 |
| 試合用の追加構築 | 実際に必要な入力を用途別に列挙する。AutoRef の記録補助を作る場合は同じ固定 AutoRef イメージを使う。Windows ホスト Duck や現行の Docker 構成 に不要な DCP 専用の基底や CM4 補助の構築入力は計画に含めない。 |

役割、用途、固定取得元、対象環境のダイジェスト、利用する参照を単一の計画から求める。同じ計画を起動処理の事前検査・取得と AppHost の資源登録・再照合、受入試行の取得と証拠に使う。AppHost は実際に登録したサービスと構築用の基底を計画と突き合わせ、起動後は所有するコンテナの使用イメージを確認する。不一致、未準備、Docker 実行環境の変更があれば停止する。 [固定入力と準備の実装](../scripts/start-duck-simulation.cs)・[Windows 診断の照合](Duck.Testing.AppHost/WindowsDevelopmentMatchInputs.cs)

通常起動は、検査に合格した手元のイメージを再利用し、不足分だけを既存の承認手順で取得する。受入試行は毎回、上の計画で必要な全イメージを既存の固定取得・検査処理で実際に取得する。既に存在する場合も、承認済みの固定取得元への取得処理とその結果を記録する。Docker が既存の層を再利用した場合はその事実を記録する。手元での存在確認だけの試行は数えない。

公式取得元の検査、固定ダイジェストと `linux/amd64` の照合、Docker の実行環境識別子、権限・認証、作業コピーと通信定義の検査を維持する。共有キャッシュの消去、暗黙の取得、外部公開を追加しない。

## 受入試行の順序

1. 試行ごとに空の別ディレクトリへ新たに `git clone` し、予定した固定コミットと通信定義を確認する。その作業コピーから成果物を構築する。構築自体が必要とする基底は先に固定取得・照合を行う。
2. 試行用の取得手順で、必要な全イメージの取得結果、固定ダイジェスト、対象環境、取得後のイメージ識別子を記録する。同じ計画で設定と資源を作り、実行識別子を割り当てる。
3. 同じ実行で Simulator の新しいビジョンが転送を経て Duck で復号され、Duck のトラッカーが選択 NIC、Windows の動的ループバック公開先、Linux 転送を経て Crane と Game Controller に受信されることを確認する。区間ごとに時刻と受信側の計数または復号結果を残す。Crane は製品側での受信を確認する。
4. 青側の入力と参加、AutoRef の入力・登録・接続先、記録役の出力を同じ実行に結び付ける。試合事象が発生した場合は報告と応答を記録する。前後半の時計進行、休憩0秒の設定、30分以内の `POST_GAME` を Game Controller の状態と審判情報から確認する。
5. 試合結果と記録を保存し、当該実行が所有する Windows プロセスと Docker 資源を既存の停止処理で片付け、残存がないことを確認する。中断や失敗でも所有範囲内の停止を行い、失敗段階を記録する。

資源登録の検査では配置・既定値・設定先・名前空間・旧モードの回帰を確認する。取得記録、稼働中の識別子、受信、完走、後片付けはそれぞれ別の証拠で確認する。失敗、中断、欠測、別実行の証拠混在があれば連続数は0に戻る。同一実装コミット、同じ固定入力と通常尺で、異なる `StackId` と `RunId` を持つ3試行が手順1〜5を連続で満たせば合格とする。 [過去の実測記録](../reports/issue-128-windows-match-evidence.md)
