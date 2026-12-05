# Duck #206｜Windows ホスト通常試合設計

## 目的

Duck #206 の固定起点 [PR #212 の草稿、コミット `4e8e47c4459dafaba7e71916ffc3e8e504c53753`](https://github.com/ibis-ssl/Duck/tree/4e8e47c4459dafaba7e71916ffc3e8e504c53753) に対し、Duck RuntimeHost を Windows で動かしながら Docker 上の標準試合役割を起動する新経路を定める。既存の `--play-match` は Duck をコンテナで実行する経路、`--windows-match-diagnostic` は短縮診断として維持する。両方の既定値、検査、成果物の意味を変更しない。

課題 #128 では Windows と Docker の境界に UDP ユニキャストを使い、各環境の製品間は既存のマルチキャストで接続する。既存の[Windows／Docker UDP 転送設計](duck-development-udp-design.md)と[構成図](duck-development-udp.dio.svg)を通信の基礎として参照する。11月19日の Crane 未受信は区間ごとの受信記録が不足し、原因は未特定であるため、後日の成功記録で原因を説明しない。

この文書は設計契約であり、実装済み機能や実機受入を示さない。実測と受入状況は[課題 #128 の公開実測整理](../reports/issue-128-windows-match-evidence.md)に分ける。

## 既存 PR との境界

| PR | 現行の役割 | この設計での扱い |
| --- | --- | --- |
| [PR #211](https://github.com/ibis-ssl/Duck/pull/211) | Windows 短縮診断の引数、実行別入力、上限、記録と回帰を追加する。 | Windows 側の試合制御、初期化、証拠形式は責務の参考にする。診断の既定値や差分全体は移植しない。 |
| [PR #212](https://github.com/ibis-ssl/Duck/pull/212) | 固定入力の取得と Windows ホスト UDP 境界の現行土台。 | 指定コミットを固定起点にし、Windows ホスト制約と共有ネットワークを維持する。 |
| 提案する新経路 | Windows ホスト Duck と Docker 上の通常試合役割を同じ実行に組み合わせる。 | 専用引数・設定・役割構成・同一実行証拠だけを追加する。既存2経路の動作を変更しない。 |

## 起動経路と設定

専用コマンド `--play-windows-match` を追加し、リポジトリ取得後は最上位から一度の起動コマンドで固定入力の確認・必要な準備・発行・AppHost 起動まで進める。固定イメージ取得が必要な場合は、同じ起動の中で既存の確認済み計画と取得承認手順を使う。別端末の手動サービス起動や手作業での設定ファイル編集を必要としない。

```powershell
dotnet run --file scripts/start-duck-simulation.cs -- --play-windows-match
```

通常尺の値は起動処理から AppHost の明示引数として渡し、同じ正規キーに変換される継承環境値より優先させる。AppHost 直接起動で通常尺の設定と異なる最大時間が指定された場合は、曖昧なまま実行せず、矛盾した設定として拒否する。

| 設定 | `--play-windows-match` の既定値 | 適用先 |
| --- | --- | --- |
| 前半・後半 | 各 300 秒 | Game Controller 設定の `normal` |
| 休憩時間 | 0 秒 | Game Controller 設定の `normal` |
| 試合継続の実時間上限 | 30 分 | Windows 側の試合監視と継続処理 |

Game Controller の設定ファイルは共通の雛形から実行専用コピーを作る。保存場所には `StackId` と `RunId` の両方を含め、既存ファイルを上書きせず、衝突時は起動を失敗させる。変更するのは通常時間の2項目だけとし、延長、準備時間、初期状態、得点設定は保持する。Game Controller 内の既存参照先 `/config/ssl-game-controller.yaml` に読み取り専用で接続する。試合結果、受信記録、記録役の出力も `artifacts/duck-simulation/<StackId>/<RunId>/` にまとめ、既存の実行結果を置き換えない。

## 資源と責務

既存図は現在の `base` 転送構成を示し、以下の試合役割や終了処理を示していない。新経路はこの図の通信境界と共有ネットワークを維持し、試合役割だけを追加する。

| 実行場所 | 資源 | 責務と接続 |
| --- | --- | --- |
| Windows ホスト | Duck RuntimeHost | ビジョンを `224.5.23.2:10020/UDP` で受け、トラッカーを選択 NIC の `224.5.23.2:11010/UDP` へ送る。既存の Windows 起動制約を保持する。 |
| Windows ホスト | AppHost と Windows UDP 転送 | 固定入力を確認し、1組の構成・実行識別子に属する Docker サービス、通常尺設定、試合証拠を管理する。ビジョンとトラッカーを既存転送経路へ接続する。 |
| Docker の CM4 共有ネットワーク名前空間 | Simulator、CM4 simulator、Game Controller、Crane | Simulator のビジョンと Game Controller／Crane の受信、CM4 simulator と Crane の既存ロボット通信を維持する。トラッカーを受ける Game Controller と Crane は `224.5.23.2:11010/UDP` を使う。 |
| Docker の CM4 共有ネットワーク名前空間 | `tigers-blue` | 青側の試合役割として起動し、ビジョンと審判コマンドを受けて試合を行う。 |
| Docker の CM4 共有ネットワーク名前空間 | `autoref-tigers` | ビジョン、トラッカー、審判情報を受け、Game Controller が使う審判コマンドを既存試合の `224.5.23.1:11003/UDP` に送る。 |
| Docker の CM4 共有ネットワーク名前空間 | `ssl-log-recorder` | 同じ試合のビジョン、トラッカー、審判情報を記録し、実行識別子専用の結果領域へ成果物を残す。 |
| Windows／Docker 境界 | Linux と Windows の UDP 転送 | ビジョンを Docker から Windows の Duck へ、トラッカーを Duck から Docker の共有名前空間へ運ぶ。境界は既存の UDP ユニキャスト、各環境内は既存の製品用マルチキャストを使う。 |

現行実装では Windows RuntimeHost の合成は `Testing:Mode=base` に限られ、試合資源の登録は `Testing:Mode=match` に限られる。専用経路では `match` へ一律に切り替えず、新しい Windows 通常試合の選択を独立させる。既存の共通資源登録を再利用し、試合役割を同じ Docker ネットワークと同じ実行識別子に登録する。`--play-match` を Windows ホストへ移し替えたり、診断設定を通常尺へ拡張したりしない。

## 固定入力と安全条件

固定イメージの正本は起動処理にある `FixedMatchDocker.StandardMatchImages` と、同処理が呼ぶ `FixedCm4TransportHelper.GetPreparationImages` から導く。新経路用の独自参照一覧や共有キャッシュは設けない。サービス用の固定入力は Simulator、CM4 simulator、Game Controller、Crane、`tigers-blue`、AutoRef TIGERs、`ssl-log-recorder`。構築専用イメージと転送用イメージは起動サービス一覧と区別し、既存の準備計画で必要な場合だけ検査する。

役割を AppHost の資源一覧に登録できたことは、対象イメージの取得、各資源の実起動、通信受信、試合完走の証拠にはならない。準備計画で固定参照と `linux/amd64` の実体を照合し、同じ Docker Desktop 上で照合後に変化していないことを確かめてから起動する。既存の Windows 限定、`desktop-linux`、実行環境識別子、固定イメージ、クリーンな固定コミット、資源所有・実行識別子検査を保持する。

外部への公開待受、認証方式、Docker 取得元の検査、共有キャッシュ、権限、取得履歴は変更しない。入力不足や検査差異は準備または起動を止め、既存の検査を迂回しない。

## 同一実行の処理順

1. `--play-windows-match` が引数を検査し、通常尺を含む優先設定を AppHost に渡す。短縮診断や `--play-match` との併用は拒否する。
2. 起動処理が作業コピーと通信定義の外部入力を確認し、固定イメージの計画を既存手順で検査する。欠落があれば同じ一回の起動内で既存の取得承認手順を使い、準備完了後の Docker 実行環境と固定イメージを再照合する。
3. AppHost が他と重ならない `StackId` と `RunId` を作り、実行別設定、結果、ログ領域を確保する。Game Controller の既存参照先へ通常尺設定を読み取り専用で接続し、既存の初期状態・実行設定も同じ実行識別子に結び付ける。
4. Docker サービス構成が Simulator、CM4 simulator、Game Controller、Crane、`tigers-blue`、AutoRef、記録役、Linux 転送を起動する。Duck RuntimeHost と Windows 転送は Windows 上で同じ AppHost により起動する。
5. 同じ実行識別子の通信証拠として、Simulator のビジョンが Game Controller／Crane と Linux 転送に届き、境界転送を経て Duck が新しいビジョンを受け取ることを記録する。
6. Duck のトラッカーが選択 NIC から Windows 転送へ届き、動的に割り当てられた公開ポート、Linux 転送を経て Game Controller と Crane の受信先へ届くことを記録する。`tigers-blue` と AutoRef の起動・入力、AutoRef の審判情報出力、Game Controller の試合時計、記録役の出力を同じ実行識別子に結び付ける。
7. AppHost 試合制御が通常試合を進行し、時計と審判段階を記録する。前後半各300秒、休憩0秒の進行を確認し、実時間上限30分以内に `POST_GAME` へ達した結果を実行識別子専用の結果ファイルへ保存する。

各区間の送信成功だけで相手の受信を推定しない。送信側と受信側の観測を実行識別子、時刻、固定イメージ識別子で相関する。終了判定はこの設計で定める観測から独立に組み立て、#217 の処理や条件をコピーしない。

## 段階別の検証と受入

| 段階 | 確かめること | この段階で証明しないこと |
| --- | --- | --- |
| 引数・設定 | 専用引数、既定値、上書き優先順位、競合設定拒否、旧モードとの排他 | AppHost 資源の起動 |
| 資源登録・設定接続 | Windows Duck、Docker 試合役割、共有ネットワーク、実行専用設定と接続先 | イメージの取得や実行中の受信 |
| 固定入力検査 | 固定参照、実イメージ識別子、`linux/amd64`、同一 Docker 実行環境 | サービス起動やデータ経路の成立 |
| 起動確認 | 起動済み Docker サービスと Windows Duck の実状態、実行識別子、使用イメージ | 全経路の通信や試合完走 |
| 1試行の実機受入 | 同一実行識別子でビジョンから Duck、トラッカーから Crane／Game Controller、青側／AutoRef、時計、記録、`POST_GAME` までを照合 | 3回連続条件の成立 |
| 連続受入 | 同一実装版と同一固定入力で、異なる実行識別子の3試行を連続して全条件合格させる | 条件を満たさない試行を過去の成功で補うこと |

3連続条件では、各試行に他と重ならない `StackId` と `RunId` を割り当て、各試行単独で開始前検査から `POST_GAME`、記録成果物の存在、同じ実行識別子の通信証拠まで満たす。失敗、中断、欠測、別実行の証拠混在が1回でもあれば連続数を0に戻す。3試行は同じ実装コミット、同じ固定イメージ識別子、同じ通常尺設定で実行する。

役割登録、固定入力検査、サービス起動は段階ごとに記録する。登録成功やイメージがホスト内にあることだけで、Docker での受信、10分の試合進行、完走を受入済みとしない。受入に必要な Windows ホストと Docker Desktop が利用できない環境では実機受入を行わず、未検証として扱う。

## 今後追加する図の範囲

別担当が追加する差分図は、既存の[Windows／Docker UDP 構成図](duck-development-udp.dio.svg)を複製せず、通常試合モードが増やす資源と責務だけを示す。Windows ホスト境界、Duck、既存 UDP 転送、CM4 共有ネットワーク名前空間、Game Controller、Crane、青側の試合役、AutoRef、記録役、実行専用証拠の関係を対象とする。上記の通常試合設定、固定入力検査、ビジョン／トラッカーの同一実行経路、`POST_GAME` までを矢印で示す。既存図にある UDP ポート・境界契約を再定義せず、未実装の処理に関数名を割り当てない。

## 対象外

- 既存 `--play-match` と `--windows-match-diagnostic` の動作・設定・出力。
- PR #211 の既存差分、PR #212 の固定内容、コンテナ側標準試合の設定実装。
- #217 の試合終了判定、#204 の配置・得点後処理。
- 外部公開、認証、Docker 取得元検査、共有キャッシュ、権限、通信定義の履歴、CM4 準備条件の変更。
- 本番ネットワーク構成への適用。

## 固定起点の実装参照

以下は設計の根拠として確認した固定起点の箇所であり、新経路の実装済み処理を意味しない。

| 現行の根拠 | 固定コミットの参照 |
| --- | --- |
| 既存起動処理の標準試合・Windows診断の引数と排他条件 | [`Options.Parse`](https://github.com/ibis-ssl/Duck/blob/4e8e47c4459dafaba7e71916ffc3e8e504c53753/scripts/start-duck-simulation.cs#L1983-L2050) |
| 準備計画で使用する固定入力 | [`FixedMatchDocker.StandardMatchImages`](https://github.com/ibis-ssl/Duck/blob/4e8e47c4459dafaba7e71916ffc3e8e504c53753/scripts/start-duck-simulation.cs#L2435-L2466)、[`FixedCm4TransportHelper.GetPreparationImages`](https://github.com/ibis-ssl/Duck/blob/4e8e47c4459dafaba7e71916ffc3e8e504c53753/scripts/start-duck-simulation.cs#L2262-L2265) |
| Windows UDP 転送に必要なホスト・CM4・Docker Desktop 制約 | [`Program.cs` の制約検査](https://github.com/ibis-ssl/Duck/blob/4e8e47c4459dafaba7e71916ffc3e8e504c53753/Testing/Duck.Testing.AppHost/Program.cs#L723-L753)、[ホスト RuntimeHost 登録](https://github.com/ibis-ssl/Duck/blob/4e8e47c4459dafaba7e71916ffc3e8e504c53753/Testing/Duck.Testing.AppHost/Program.cs#L896-L942) |
| `tigers-blue`、AutoRef、記録役の登録条件と試合引数 | [`BaseSimulationResourceRegistration`](https://github.com/ibis-ssl/Duck/blob/4e8e47c4459dafaba7e71916ffc3e8e504c53753/Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs#L330-L414) |
| 現行 Windows 診断の実行識別子設定、固定イメージ照合、進行上限 | [`WindowsDevelopmentMatchInputs`](https://github.com/ibis-ssl/Duck/blob/4e8e47c4459dafaba7e71916ffc3e8e504c53753/Testing/Duck.Testing.AppHost/WindowsDevelopmentMatchInputs.cs#L14-L112)、[`WindowsDevelopmentMatch.ExecuteAsync`](https://github.com/ibis-ssl/Duck/blob/4e8e47c4459dafaba7e71916ffc3e8e504c53753/Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs#L64-L173) |

提案した Windows 通常試合構成のサービス合成、専有設定の生成、同一実行の証拠、3連続受入は未実装である。これらの設計条件を実機確認済みとして扱わない。
