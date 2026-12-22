# 試合ループ診断を既存 MCAP に記録する設計

Windows 開発試合を対象に、実装済みの経路と初期案から残した項目を分けて記載します。[^scope]

## 目的

AppHost の試合進行ループで判断に使った状態を、観測時刻とループ反復番号を保って、RuntimeHost が既に書いている一つの MCAP に保存する。等しい状態が連続しても、異なる反復の記録は統合しない。

型付き診断の原本は RuntimeHost の既存 `McapDiagnosticsLoggerProvider` が試行ごとに一つの補助 MCAP に書きます。既存の内部 HTTP 接続先を使うため、公開ポートや別ログは追加しません。AppHost が確定する試合用 MCAP と補助診断の関係は [試合用録画と RuntimeHost の補助診断](duck-development-udp-design.md#試合用録画と-runtimehost-の補助診断) を参照してください。試合制御、#177 の録画・再計算、#204 のボール配置の変更は対象外です。

## 対象構成と接続境界

リポジトリのルートから `dotnet run --file scripts/start-duck-simulation.cs -- --play-match` で起動する Windows 開発試合を対象とする。ランチャーは AppHost に `Testing:Mode=base`、`Testing:RuntimeHostOnWindows=true`、開発用 UDP 転送と試合結果ディレクトリを設定する。AppHost は Windows 上で `dotnet Tracker.RuntimeHost.dll` を `duck-host-runtime` として起動し、同じ AppHost プロセスに `WindowsDevelopmentMatch` を登録する。Simulator、CM4、Game Controller、Crane は Docker 側で動作する。Windows と Docker を結ぶ既存 UDP 転送は Vision と Tracker の通信用である。

Windows AppHost は `duck-host-runtime` の既存 `vision-health` 接続先を使います。同じループバックの接続先で従来のヘルス確認、認証付きの診断書き込み、書き込み世代と受理記録の取得を扱います。Windows 開発試合でのみ診断の書き込み経路を有効にし、起動ごとの認証値と試合 ID を照合します。認証値はログや応答に出しません。

## 制限事項

通常の `base` 起動に試合進行サービスが付くのは、ランチャーが開発試合の結果ディレクトリを設定した場合。旧 DCP の `Testing:Mode=match` は Docker 内の Duck を使う別経路で、同モードに `RuntimeHostOnWindows=true` を指定すると起動時に拒否する。今回の接続設計は既存の Windows 開発試合の範囲で成立する。旧 DCP match や Docker RuntimeHost へ型付き診断を展開する場合は、ネットワーク公開境界と認証を扱う別の提案とする。

## 現行の処理の流れ

この図は構成要素の役割と通信の流れを示す概念図で、実装で使う関数は[現行コードの参照先](#現行コードの参照先)で確認できます。

![現行の Windows 開発試合の診断記録と読み戻し](issue-208-match-loop-diagnostics.dio.svg)

| 図の担当 | 配置と責務 |
| --- | --- |
| 1 ランチャー | Windows。今回の runId・出力先を割り当て、終了後に完成 MCAP を読み戻す。 |
| 2 AppHost sender | Windows。判断ごとの確定記録を待たずに受け取り、末尾を保持して送る。試合結果 JSON に生成範囲と送信台帳を残す。 |
| 3 既存 RuntimeHost listener | Windows。loopback POST を別処理枠へ渡し、writer の個別受理結果を HTTP で返す。ヘルス確認と、世代・受理記録の読み取りも受け付ける。 |
| 4 RuntimeHost ホスト／runner | Windows。AppHost から資源のホスト停止を受け、RuntimeHost の停止後に runner が writer の Complete を呼ぶ。 |
| 5 既存 writer | Windows。同期書き込みと ID 台帳更新を同じ排他区間で行う。Complete で単一 MCAP を確定する。 |
| 6 確定 MCAP | Windows。単一ファイル。ランチャーが試合 ID・世代・ループの連番・終了記録・ファイル終端を照合する。 |
| Docker の対戦・審判 | Simulator、CM4、Game Controller、Crane。既存の試合通信を維持する。診断の入力先は Windows loopback。 |

### 記録形式と適用範囲

既存の `/diagnostics` は表示用本文ログ。型付き記録は RuntimeHost の補助 MCAP 内の別トピック `/duck/match/loop_diagnostic` に専用 JSON Schema で保存する。logTime は元観測時刻、publishTime は writer の記録時刻とする。開始準備とキックオフ進捗にも同じ周回区切りを適用し、試合判断に関係しない health polling・transport readiness は除く。

### 周回単位

ループごとに 1 始まりの iteration を採番する。キーは runId、loopName、iteration。既存 requestSequence は別フィールドとして保持し、提示待ちでは null。各周回の await 前に記録枠を用意し、既存の読み取りが返した値と、その値を使った判定結果を同じ枠に順番に追加する。各ループ本体の finally で一度だけ凍結して診断境界へ渡す。continue、return、throw でも同じ境界を通る。計測は既存判定の再実行や追加の API 呼び出しを伴わず、診断の例外で元の結果を置き換えない。成立しなかった条件や未到達の判定は区別する。

時刻は入力ごとに持つ。UDP は元パケットの PacketTimestamp と受信側の UTC を区別し、API は既存取得箇所でレスポンスを取得した UTC を保持する。API が生成時刻を返さない場合、その値は取得時刻として扱う。継続観測では `RefereeLifecycleObservation.ApiAcquiredAtUtc` を診断の観測時刻に写す。初回提示待ちでは `ReadLifecycleStateAsync` が返す `ParsedAtUtc` を取得時刻として残す。前回状態や提示待ちに渡された初回 UDP 値は元の入力の時刻を引き継ぐ。読み取り失敗時は試行開始・失敗時刻を付ける。診断出力時刻で入力時刻を上書きしない。

### 捕捉位置

| 既存の順序と位置 | 実際に消費する入力 | 枠に追加する判定結果 |
| --- | --- | --- |
| 初回提示待ち。`gcState.ReadLifecycleStateAsync` を `WaitForFirstKickoffOfferAsync` に渡し、`WaitForFirstKickoffOfferCoreAsync` が毎回読み取って `EvaluateFirstKickoffOffer` で判定する | initial.Udp.NextCommand と元 UDP 時刻、そこから得る BLUE / YELLOW / null。今回の API state の有無、Command、Phase、Stage、NextCommand、NextCommandForTeam、ContinueActions の順序と Type / State / HasContinuationIssues / ForTeam。取得時刻 `ParsedAtUtc` を周回ごとに付ける。 | チーム、STOP 状態・前半準備・次指令、次チーム、READY_AUTO かつ問題なしの対象チームの NEXT_COMMAND の判定。最初の不成立条件と continue、成立による return、読み取り・待機の失敗または取消。250ms 待機の失敗も同じ周回に含める。 |
| `start_initial` の各待機試行（初回 HALT/STOP、HALT 後の STOP、NORMAL_START 確認） | 待機 cursor、比較元の initial または preparation と現 UDP の counter / packet timestamp / command。初回は比較元なし。 | HALT から RESUME_FROM_HALT、STOP から既存 NEXT_COMMAND 経路、取得失敗、不正・古い応答、または新しい NORMAL_START の確認。各待機を別の iteration とする。 |
| `start_preparation` の NEXT_COMMAND 後の while 各周 | 直前 UDP（初回は STOP）と現 UDP の counter / packet timestamp / command。既存の追加観測では cursor、現 UDP と lifecycle の command・counter、API/UDP 整合判定の入力。 | PREPARE_KICKOFF 到達で break、既存の途中状態対応で continue、鮮度・整合不成立または取得失敗で throw。 |
| `normal_start_readiness` の while 各周 | PREPARE_KICKOFF の基準スナップショットと現 UDP の command / counter / timestamp / stage / 黄チーム名 / 両得点 / next command、前回 cursor と現 sequence。API の command・phase・stage・各チームと得点、期待チーム、次指令と次チーム。既存の再読込値は別時刻で記録し、command / phase / stage / next command / team / 両得点と NORMAL_START / UNKNOWN / READY_AUTO / 問題なしを照合。 | 新しい NORMAL_START と整合 API なら既開始で return true。準備が変われば throw、API 不整合や未準備なら continue、準備成立なら return false で既存の送信へ。再読込未到達と読取失敗を区別する。 |
| `initial_clock_progress` の AppHost while 各周と RefereeMatchProgress.Observe | 確認済み kickoff counter と現 UDP counter、cursor と requestSequence、現 UDP/API の stage・command、API phase、正の残り時計、packet timestamp。既存の first があれば、その counter / command / packet timestamp / 残り時計と元時刻を現値と並べる。 | kickoff counter 不一致は失敗。対象外・時計なし・鮮度不足は待機継続。最初の適格サンプルを基準に保持し、同じ指令で packet timestamp が増え、時計が基準より厳密に減った周に Evidence が成立。等値は待機継続。 |
| 継続ループの WaitForNextAsync 直後から `onLoopObservation` まで | 渡した cursor、返った RequestSequence、前回 UDP と今回 UDP の counter と packet timestamp、今回の command / stage / next command。AppHost の既存コールバックが使う secondHalfSetup、BlueTeamOnPositiveHalf、stage と command。 | 待機失敗、sequence 非増加、状態後退、ForceStart 境界、既存の後半準備コールバックの該当有無と送信結果。コールバックから同じ枠へ追記する。 |
| pendingAction 判定から UDP POST_GAME 判定まで | pending の action / Before / Stage、今回 UDP と比較に使う前回 UDP。新鮮さ判定の counter / packet timestamp、効果判定の command / stage。 | 効果確認済みで pending 解除、状態変化なしで continue、期待効果不一致で失敗。続いて POST_GAME の新鮮さ判定と終了または失敗。 |
| UDP/API 整合確認と初回の SelectNormalMatchContinueAction | UDP stage / command / next command、観測時点の API command / phase / stage / stage clock、API snapshot の有無と next command / team。 | 整合しない場合の continue、初回候補なしの continue、または最初の候補。 |
| 候補あり時の既存 `ReadContinuationStateWithTimingAsync` と各再判定 | 2回目の判断入力として、再取得した state の有無、取得時刻、command / phase / stage / stage clock / next command / team、ContinueActions。観測時 API と別に保存する。 | 読取失敗、文脈不一致、初回 ForceStart の文脈不一致による continue。再取得の時計で候補を選び直した結果、候補なし、候補変更、ForceStart の再確認結果（ログだけで進む箇所を含む）。 |
| READY_MANUAL と送信の判定 | 選び直した action の API 名、リスト内の Type / ForTeam / State / HasContinuationIssues、attemptKey の candidate / UDP counter / API stage と HashSet.Add の既存戻り値。 | UNKNOWN 対象で READY_MANUAL かつ問題なしの候補有無、試行済みによる continue、ローカル送信完了と pending 設定、または送信例外で結果不明。後続周回の効果確認で送信結果を上書きしない。 |

既存の本文診断は一部の境界で発行され、状態によって重複排除も行う。周回記録はその出力ではなく判断ループが所有する。最初のスナップショットが既に POST_GAME の場合はループ前の終了であり、周回番号を発行しない。期限による終了では当該周回に待機・読取・送信の取消箇所を残し、外側の既存処理が MaximumTimeReached を返す。外部取消は従来どおり伝播する。

継続時の境界診断は、既存の `windows-match-result.json` の `continuationDiagnostics` に保存する。試合終了時に同じ一覧をコンソールへ複写しない。
周回ごとの判断は MCAP に残す。開始診断のコンソール出力は変更しない。

### 例

- 提示待ちの周回 7 と 8 で同じ STOP が続き READY_AUTO がなければ、それぞれの API 取得 UTC を持つ2件の continue を残す。周回9で提示成立なら return を1件残す。
- 継続周回17で RUNNING の負の時計から STOP_GAME を選び、同じ文脈の再読込で時計が正に戻った場合は、二つの時計とそれぞれの取得時刻、初回候補、再判定の候補なしを同じ1件に収める。指令は送らない。
- 周回18で pending の効果が未観測かつ command / stage に変化がなければ、その比較と continue を1件残す。以降の API 再読込は未到達。
- 周回19で候補選択後の API 再読込が例外なら、元観測・候補・読取試行時刻とエラー種別を1件残して同じ例外を伝播する。
- 別試行で新鮮な POST_GAME を受けた周回は、元時刻、前回状態との比較と終了結果で1件を確定する。その周回に後続の API 再読込は発生しない。

### 経路と処理の分担

| 境界 | 実装 |
| --- | --- |
| 起動条件 | Windows の標準開発試合で、試合専用の有効化設定・認証値・試合 ID を RuntimeHost に渡す。通常のヘルス確認設定や `base` だけでは診断経路は使えない。 |
| 書き込み世代 | AppHost は `GET /diagnostics/match-loop/session` の試合 ID が自身と一致し、世代が空でないときに固定する。起動直後に取得できなければ送信側の待ち時間の範囲で取り直す。POST と受理記録の照会では、その世代と RuntimeHost の現在の世代が一致することが必要。 |
| 書き込み | `POST /diagnostics/match-loop` は一要求に JSON 1件、最大 8 KiB。要求を処理する枠は1つ、空きがなければ 503。認証・世代を本文より先に確認し、ヘッダーと実際に読んだサイズの両方で上限を確認する。本文の読み取りは最長2秒。 |
| 読み取り | ヘルス確認を従来どおり扱う。世代・受理記録の GET には別の処理枠がある。ただし受理記録の GET は書き込みと競合しないよう POST と同じ枠を取得し、空きがなければ 503。 |
| 障害と停止 | 書き込み前の不正な JSON は 400、サイズ超過は 413、世代不一致は 412。本文の読み取りを打ち切った場合は接続を閉じる。HTTP 側の待ちの取り消しで、実行中の同期ディスク書き込みが中断できるとは扱わない。ホスト停止時は接続を閉じ、MCAP の確定は書き込み側の停止順に従う。 |

初期案の 256 KiB・最大64件の一括 POST、配列内の各 ID の応答、応答送信専用の独立した期限は未実装です。

### 上限内に末尾用の枠を持つ

AppHost の通常送信待ちは最大64件です。これとは別に最終試行と最終有効観測を各1件保持し、同じ ID と内容なら1件として送信します。本文の上限は各 8 KiB です。RuntimeHost の受理台帳の上限は 8,192 件・8 MiB であり、AppHost の送信待ちや末尾枠を合算した上限ではありません。

最終試行は最新の確定した周回。最終有効観測は判断に使う現値を取得できた最新の周回で、判定不成立でも保持する。現値取得前の失敗では現値・観測 UTC を空にし、試行開始・失敗時刻、失敗箇所を残す。以前の比較元だけで有効観測に昇格させない。現値取得後の再読込失敗では、取得済みの現値を保持し、後段の失敗を追記する。両者が同じ ID のときは1件で両役を満たす。取得済みの現値が上限内に符号化できなければ期待 ID と時刻を保持し、古いレコードを代用せず診断失敗とする。

試合側は HTTP の応答やキューの空きを待ちません。キューに入らなかった記録も、送信台帳で未送信のまま区別し、最新の末尾は保持します。終了時は通常キューの排出を打ち切り、最終有効観測・最終試行・試合の終了記録を送る時間を確保します。送信中の内容は差し替えません。

| 条件 | 読み戻しと診断判定 |
| --- | --- |
| 最終試行と最終有効観測が異なる | 同じ確定 MCAP から両 ID を各1件読み戻す。最終試行は分岐・失敗箇所・試行時刻、最終有効観測は元時刻・現値と payload を照合する。片方でも欠落・不一致なら診断失敗。 |
| 同一 ID／有効観測が一度もない | 同一 ID は1件を両条件で検証。有効観測なしは既存 JSON に明示し、存在する最終試行を読み戻す。 |
| 中間だけ欠落 | 既存 JSON の送信台帳にある未送信・結果不明の ID と、実際の MCAP の ID を照合して欠落した周回を特定する。両末尾が検証できれば部分記録。 |

例として、送信停止中に有効な N を観測し、N+1 が現値取得前に失敗した場合、予約枠に N と N+1 が残る。始動失敗後に期限内で送信が復帰したら両方を優先し、同じ完成 MCAP に N の観測と N+1 の失敗が各1件あることを確認する。試合の開始失敗という結果は維持する。

### 受理契約

- 周回の照合キーは `(runId, loopName, iteration)` です。RuntimeHost は同世代で未受理の ID を同期で書き、既受理の ID は同じ UTF-8 本文の場合だけ成功とします。本文はスキーマ版・観測時刻を含み、HTTP のヘッダーや送信時刻を含みません。
- POST の応答はその一件だけを示します。初回の書き込みと内容が一致する再受理は 202、同じ ID で内容が異なれば 409、受理台帳の上限であれば 507。受理は書き込み処理が完了したことを示し、ファイルの最終確定を示しません。複数件の受理一覧や一括再送はありません。
- 送信結果が不明なら、同世代の `GET /diagnostics/match-loop/receipt` で受理記録と本文の照合値を確認します。条件を満たして再送するのは、元の POST が一時的な 503 を返し、末尾用に同じ本文が残る場合です。応答が途切れたというだけで全件を再送せず、残る不明分は完成 MCAP の読み戻しで判定します。
- 一度固定した世代は変更しません。世代が変われば POST・受理記録の取得は 412 となり、新しい世代に再送したり、複数のファイルを合算したりしません。子プロセスの再起動自体を拒む一回限りの起動許可は未実装です。

| ケース | 実装上の扱い |
| --- | --- |
| 同じ ID、同じ内容 | 202。追加の MCAP 書き込みなし。 |
| 同じ ID、異なる内容 | 409。最初に受理した内容を残し、競合を診断の失敗として扱う。 |
| 受理応答を失った | 受理記録で同世代と同じ内容を確認し、確認できなければ完成 MCAP を読む。 |
| 書き込みが失敗した | 受理済みにはせず、完成ファイルの検証で成功とみなさない。 |

### AppHost の15秒期限

試合判断の終了後は新しい周回の受付を閉じます。試合制御の取り消しとは別に、残りの通常送信、末尾2件と終了記録、受理記録の確認を合わせて最大15秒で打ち切ります。このうち7秒を末尾の送信に残し、通常キューの排出が終わらなければ取り消します。結果への送信台帳では次を ID 単位で区別します。

| 期限時の状態 | 意味 |
| --- | --- |
| 未送信 | 送信 API に一度も渡していない。満杯で破棄した記録は別に数える。 |
| 結果不明 | 送信を試みたが、単件の応答や照会で確定できない。切断や期限切れは書き込み未到達の証明にならない。 |
| 受理済み／明示拒否 | 単件の応答または世代と本文が一致した受理記録で判断する。一時的な 503 などで確定できなければ結果不明のまま。 |

AppHost は `windows-match-result.json` に試合結果と送信台帳を別の欄で保存して停止します。送信台帳は試合 ID・書き込み世代・両末尾 ID・各 ID の送信結果と本文の SHA-256 を持ちます。判断を受け取った時点で、送信の可否とは別にループ名ごとの最終番号 `generatedLastIterations` を残します。周回が一度もなければ空です。本文は持たず、同じ ID の再送を一行にまとめます。

### Ctrl+C の受け渡し

ランチャーの `RunAppHostAsync` は共有コンソールで Ctrl+C を受けると自分の終了を抑え、AppHost の終了と出力回収を待ちます。それだけでは同じコンソールの子プロセスへの通知は止まりません。AppHost が結果保存まで進めば、`PersistResultAndStopAsync` が `StopApplication()` を呼びます。Ctrl+C で AppHost や RuntimeHost が早く停止すれば、末尾送信やファイルの確定は保証できません。

初回を試合判断だけの取り消しにして診断を排出し、2回目で強制停止する方式は未実装です。子プロセスのコンソール分離、専用の通知経路、および Ctrl+C 後の完全な排出は今回の検証対象に含めません。

### RuntimeHost の停止順

ホスト停止時に RuntimeHost は HTTP リスナーを閉じます。既存の `McapDiagnosticsHostRunner` が呼ぶ `Complete` と、同期書き込み・受理台帳の更新は同じ排他区間を使うため、進入済みの書き込みを追い越して確定せず、確定後の書き込みも行いません。HTTP 応答を返せたかどうかは、この順序とは別です。

15秒は AppHost の送信期限であり、同期ディスク I/O の完了期限ではない。停止監視の期限内に RuntimeHost の正常終了を観測できない場合は検証不能として診断失敗を記録する。既存の停止・強制終了方針の中で扱い、I/O が止まったまま別の処理で Complete したり .partial を完成扱いしたりしない。

### 確定ファイルの特定と検証担当

ランチャーが試行専用の出力先と完成名を用意し、AppHost は同じ試行の RuntimeHost に渡します。RuntimeHost の書き込み処理が出力を排他的に開き、世代を生成します。期待する完成名は既存の結果 JSON にも残します。ランチャーは起動時に握った期待値とも照合し、最新ファイルの検索や世代をまたぐ合算は行わない。MCAP 自体にも runId・writer 世代をメタデータとして一度書く。観測がゼロでも帰属を照合できる。

| 終了経路 | AppHost と RuntimeHost | ランチャーの確認 |
| --- | --- | --- |
| 正常停止 | AppHost が送信集計を書いて停止を要求。RuntimeHost が正常に終了し、既存 Complete／FlushToDisk／close／rename を実行。 | AppHost の終了と writer の停止後、今回の完成名だけを開いて下記の検証を行う。 |
| 開始失敗で AppHost が非ゼロ終了 | 試合失敗の結果を保存し、観測済みの末尾を優先して期限内に送る。RuntimeHost 自身の停止が正常なら同じ手順で確定する。 | 非ゼロ返却の分岐より前に同じ検証を行い、元の試合終了理由と終了コードを保持する。 |
| Ctrl+C | 既存の共有コンソールに従って停止する。診断の排出やファイルの確定は保証しない。 | 結果 JSON とその試行の完成 MCAP が照合できる場合だけ診断を検証する。欠落や照合不能は診断失敗とし、試合の中断理由を置き換えない。 |

ランチャーは同じ MCAP を終端まで厳密に読み、試合 ID・世代・終了記録の必須項目、両末尾の内容と時刻を照合する。各ループの台帳は生成された 1 から最終番号まで揃っていなければならない。生成範囲が無い旧結果や、台帳にも記録されていない欠番は診断失敗。台帳に残る未送信・拒否・結果不明の記録は実際の MCAP と照合し、両末尾が揃い、台帳で説明できる途中の未記録だけなら部分記録とする。受理済みの欠落、重複、別試合、想定外の ID、内容不一致は診断失敗。結果は既存 JSON の診断欄だけに反映し、保存不能時は既存ランチャー出力に報告する。試合の結果・終了コードは診断とは独立させる。

診断報告の `status` は MCAP と当該試合結果を照合した読み戻し状態を表し、結果の書き戻しの成否は含まない。書き戻しを含む診断全体の合否は `passed` と検証コマンドの終了コードで判断する。試合の終了コード 0 は診断成功を意味しない。

## 現行コードの参照先

| 境界 | 定義 |
| --- | --- |
| Windows の初回提示待ち | [起動側の呼び出し](https://github.com/ibis-ssl/Duck/blob/4f36cbf82f78fda459224f823bbd2b2781112842/Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs#L128-L138)、[読み取りと取得時刻](https://github.com/ibis-ssl/Duck/blob/4f36cbf82f78fda459224f823bbd2b2781112842/Testing/Duck.Testing.RefereeDriver/GameControllerStateClient.cs#L265-L349)、[提示待ちの周回](https://github.com/ibis-ssl/Duck/blob/4f36cbf82f78fda459224f823bbd2b2781112842/Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs#L683-L737)、[提示条件の判定](https://github.com/ibis-ssl/Duck/blob/4f36cbf82f78fda459224f823bbd2b2781112842/Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs#L841-L871) |
| 継続観測の API 時刻 | [RefereeLifecycleObservation.ApiAcquiredAtUtc](https://github.com/ibis-ssl/Duck/blob/4f36cbf82f78fda459224f823bbd2b2781112842/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L99-L120)、[時刻を診断へ写す処理](https://github.com/ibis-ssl/Duck/blob/4f36cbf82f78fda459224f823bbd2b2781112842/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs#L418-L440) |
| 書き込みと停止 | [RuntimeHost の単件書き込み](https://github.com/ibis-ssl/Duck/blob/4f36cbf82f78fda459224f823bbd2b2781112842/Tracker/Tracker.RuntimeHost/RuntimeVisionDiagnosticsHttpService.cs#L255-L319)、[writer の受理と保存](../Tracker/Tracker.Diagnostics.Mcap/McapDiagnosticsLoggerProvider.cs)、[runner の確定順](https://github.com/ibis-ssl/Duck/blob/4f36cbf82f78fda459224f823bbd2b2781112842/Tracker/Tracker.Diagnostics.Mcap/McapDiagnosticsHostRunner.cs#L42-L61) |
| 生成範囲と読み戻し | [AppHost の送信台帳](Duck.Testing.AppHost/RuntimeMatchLoopDiagnosticSender.cs)、[AppHost の補助録画の照合](Duck.Testing.AppHost/MatchLoopRecordingVerifier.cs)、[ランチャーが検証を呼ぶ箇所](https://github.com/ibis-ssl/Duck/blob/4f36cbf82f78fda459224f823bbd2b2781112842/scripts/start-duck-simulation.cs#L306-L320) |

[^scope]: [診断記録の対象課題](https://github.com/ibis-ssl/Duck/issues/208)・[Windows 構成の調査](https://github.com/ibis-ssl/Duck/issues/128)。
