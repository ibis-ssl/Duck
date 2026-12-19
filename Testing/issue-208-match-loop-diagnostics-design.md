# 試合ループ診断を既存 MCAP に記録する設計案

Windows 開発試合を対象とする設計案。[^scope]

## 目的

AppHost の試合進行ループで判断に使った状態を、観測時刻とループ反復番号を保って、RuntimeHost が既に書いている一つの MCAP に保存する。等しい状態が連続しても、異なる反復の記録は統合しない。

MCAP の書き手は RuntimeHost の既存 McapDiagnosticsLoggerProvider に限定する。既存 listener の endpoint reference を使い、同じポート上に内部書き込み route を追加する候補とする。新しい公開ポート、別ログ、第二の MCAP、試合制御の変更、#177 の録画・再計算、#204 のボール配置は対象外とする。

## 対象構成と接続境界

リポジトリのルートから `dotnet run --file scripts/start-duck-simulation.cs -- --play-match` で起動する Windows 開発試合を対象とする。ランチャーは AppHost に `Testing:Mode=base`、`Testing:RuntimeHostOnWindows=true`、開発用 UDP 転送と試合結果ディレクトリを設定する。AppHost は Windows 上で `dotnet Tracker.RuntimeHost.dll` を `duck-host-runtime` として起動し、同じ AppHost プロセスに `WindowsDevelopmentMatch` を登録する。Simulator、CM4、Game Controller、Crane は Docker 側で動作する。Windows と Docker を結ぶ既存 UDP 転送は Vision と Tracker の通信用である。

試合診断は Windows AppHost から `duck-host-runtime` の既存 `vision-health` EndpointReference を使って `127.0.0.1:39108` の同じ listener に送る。現行 GET はヘルス確認用で、設計では認証付き POST を追加する。既存の Windows RuntimeHost 内の `McapDiagnosticsLoggerProvider` が、本文ログと型付き診断を同じ MCAP に書く。POST は Windows 開発試合でのみ有効にし、起動ごとの capability token と runId を照合する。token はログや応答に出さない。

## 制限事項

通常の `base` 起動に試合進行サービスが付くのは、ランチャーが開発試合の結果ディレクトリを設定した場合。旧 DCP の `Testing:Mode=match` は Docker 内の Duck を使う別経路で、同モードに `RuntimeHostOnWindows=true` を指定すると起動時に拒否する。今回の接続設計は既存の Windows 開発試合の範囲で成立する。旧 DCP match や Docker RuntimeHost へ型付き診断を展開する場合は、ネットワーク公開境界と認証を扱う別の提案とする。

## 処理の流れ

![Windows 開発試合の診断記録と読み戻し](issue-208-match-loop-diagnostics.dio.svg)

| 図の担当 | 配置と責務 |
| --- | --- |
| 1 ランチャー | Windows。今回の runId・出力先を割り当て、終了後に完成 MCAP を読み戻す。 |
| 2 AppHost sender | Windows。判断ごとの確定記録を待たずに受け取り、末尾を保持して送る。既存結果 JSON に送信集計を残す。 |
| 3 既存 RuntimeHost listener | Windows。loopback POST を別処理枠へ渡し、writer の個別受理結果を HTTP で返す。GET は独立して応答する。 |
| 4 RuntimeHost ホスト／runner | Windows。AppHost から資源のホスト停止を受け、RuntimeHost の停止後に runner が writer の Complete を呼ぶ。 |
| 5 既存 writer | Windows。同期書き込みと ID 台帳更新を同じ排他区間で行う。Complete で単一 MCAP を確定する。 |
| 6 確定 MCAP | Windows。単一ファイル。ランチャーが runId・世代・欠落・末尾・重複・payload を照合する。 |
| Docker の対戦・審判 | Simulator、CM4、Game Controller、Crane。既存の試合通信を維持する。診断の入力先は Windows loopback。 |

### 記録形式と適用範囲

既存の `/diagnostics` は表示用本文ログ。型付き記録は同一 MCAP の別トピック `/duck/match/loop_diagnostic` に専用 JSON Schema で保存する。logTime は元観測時刻、publishTime は writer の記録時刻とする。開始準備とキックオフ進捗にも同じ周回区切りを適用し、試合判断に関係しない health polling・transport readiness は除く。

### 周回単位

ループごとに 1 始まりの iteration を採番する。キーは runId、loopName、iteration。既存 requestSequence は別フィールドとして保持し、提示待ちでは null。各周回の await 前に記録枠を用意し、既存の読み取りが返した値と、その値を使った判定結果を同じ枠に順番に追加する。各ループ本体の finally で一度だけ凍結して診断境界へ渡す。continue、return、throw でも同じ境界を通る。計測は既存判定の再実行や追加の API 呼び出しを伴わず、診断の例外で元の結果を置き換えない。成立しなかった条件や未到達の判定は区別する。

時刻は入力ごとに持つ。UDP は元パケットの PacketTimestamp と受信側の UTC を区別し、API は既存取得箇所でレスポンスを取得した UTC を保持する。API が生成時刻を返さない場合、その値は取得時刻として扱う。RefereeLifecycleObservation の型には取得 UTC がないので、既存の観測生成点からメタデータを渡す。前回状態や提示待ちに渡された初回 UDP 値は元の入力の時刻を引き継ぐ。読み取り失敗時は試行開始・失敗時刻を付ける。診断出力時刻で入力時刻を上書きしない。

### 捕捉位置

| 既存の順序と位置 | 実際に消費する入力 | 枠に追加する判定結果 |
| --- | --- | --- |
| AppHost の WaitForFirstKickoffOfferAsync で各 ReadContinuationStateAsync が返り、HasFirstKickoffOffer を評価する箇所 | initial.Udp.NextCommand と元 UDP 時刻、そこから得る BLUE / YELLOW / null。今回の API state の有無、Command、Phase、Stage、NextCommand、NextCommandForTeam、ContinueActions の順序と Type / State / HasContinuationIssues / ForTeam。API 取得時刻を周回ごとに付ける。 | チーム、STOP 状態・前半準備・次指令、次チーム、READY_AUTO かつ問題なしの対象チームの NEXT_COMMAND の判定。最初の不成立条件と continue、成立による return、読み取り・待機の失敗または取消。250ms 待機の失敗も同じ周回に含める。 |
| `start_initial` の各待機試行（初回 HALT/STOP、HALT 後の STOP、NORMAL_START 確認） | 待機 cursor、比較元の initial または preparation と現 UDP の counter / packet timestamp / command。初回は比較元なし。 | HALT から RESUME_FROM_HALT、STOP から既存 NEXT_COMMAND 経路、取得失敗、不正・古い応答、または新しい NORMAL_START の確認。各待機を別の iteration とする。 |
| `start_preparation` の NEXT_COMMAND 後の while 各周 | 直前 UDP（初回は STOP）と現 UDP の counter / packet timestamp / command。既存の追加観測では cursor、現 UDP と lifecycle の command・counter、API/UDP 整合判定の入力。 | PREPARE_KICKOFF 到達で break、既存の途中状態対応で continue、鮮度・整合不成立または取得失敗で throw。 |
| `normal_start_readiness` の while 各周 | PREPARE_KICKOFF の基準スナップショットと現 UDP の command / counter / timestamp / stage / 黄チーム名 / 両得点 / next command、前回 cursor と現 sequence。API の command・phase・stage・各チームと得点、期待チーム、次指令と次チーム。既存の再読込値は別時刻で記録し、command / phase / stage / next command / team / 両得点と NORMAL_START / UNKNOWN / READY_AUTO / 問題なしを照合。 | 新しい NORMAL_START と整合 API なら既開始で return true。準備が変われば throw、API 不整合や未準備なら continue、準備成立なら return false で既存の送信へ。再読込未到達と読取失敗を区別する。 |
| `initial_clock_progress` の AppHost while 各周と RefereeMatchProgress.Observe | 確認済み kickoff counter と現 UDP counter、cursor と requestSequence、現 UDP/API の stage・command、API phase、正の残り時計、packet timestamp。既存の first があれば、その counter / command / packet timestamp / 残り時計と元時刻を現値と並べる。 | kickoff counter 不一致は失敗。対象外・時計なし・鮮度不足は待機継続。最初の適格サンプルを基準に保持し、同じ指令で packet timestamp が増え、時計が基準より厳密に減った周に Evidence が成立。等値は待機継続。 |
| 継続ループの WaitForNextAsync 直後から onObservation まで | 渡した cursor、返った RequestSequence、前回 UDP と今回 UDP の counter と packet timestamp、今回の command / stage / next command。AppHost の既存コールバックが使う secondHalfSetup、BlueTeamOnPositiveHalf、stage と command。 | 待機失敗、sequence 非増加、状態後退、ForceStart 境界、既存の後半準備コールバックの該当有無と送信結果。コールバックから同じ枠へ追記する。 |
| pendingAction 判定から UDP POST_GAME 判定まで | pending の action / Before / Stage、今回 UDP と比較に使う前回 UDP。新鮮さ判定の counter / packet timestamp、効果判定の command / stage。 | 効果確認済みで pending 解除、状態変化なしで continue、期待効果不一致で失敗。続いて POST_GAME の新鮮さ判定と終了または失敗。 |
| UDP/API 整合確認と初回の SelectNormalMatchContinueAction | UDP stage / command / next command、観測時点の API command / phase / stage / stage clock、API snapshot の有無と next command / team。 | 整合しない場合の continue、初回候補なしの continue、または最初の候補。 |
| 候補あり時の既存 ReadContinuationStateAsync と各再判定 | 2回目の判断入力として、再取得した state の有無、取得時刻、command / phase / stage / stage clock / next command / team、ContinueActions。観測時 API と別に保存する。 | 読取失敗、文脈不一致、初回 ForceStart の文脈不一致による continue。再取得の時計で候補を選び直した結果、候補なし、候補変更、ForceStart の再確認結果（ログだけで進む箇所を含む）。 |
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

| 境界 | 設計 |
| --- | --- |
| 起動条件と認証 | 標準ランチャーの `--play-match` が有効な Windows 開発試合で、AppHost がその回の `duck-host-runtime` 子プロセスに限り専用有効化設定・runId・起動ごとの capability token を渡す。RuntimeHost は Windows、`Testing:Mode=base`、非コンテナ、既存 listener の IPv4 loopback bind、有効化設定と資格情報がそろった場合のみ POST を登録する。通常の GET 有効化設定や base 指定だけでは POST は 404。要求元も loopback に限定し、AppHost が既存 EndpointReference 経由で送る runId と token を本文の読取前に検証する。token は定時間比較し、記録しない。既存 URL prefix とポートを共用する。 |
| 逐次 listener | GET の分岐と応答は現行どおり。POST はヘッダーと受付可否を判定し、空きがあればコンテキストの所有権を固定数の別処理へ即時移す。accept ループは本文、writer、POST 応答を await しない。空きなし・停止中は待機なしで 503 にして閉じる。拒否応答が送れない場合はその接続だけ abort する。 |
| POST の処理枠 | 初期案は専用の処理枠1つ、受付待ちバッファ0。フレーミングと型を検査し、実際に読んだサイズでも既存案の 256 KiB / 64 件を上限にする。本文の受信は受付から最大2秒。応答送信にも独立の短い期限を設け、期限切れ時は abort して枠を解放する。writer 待ちは POST 処理側に閉じ込め、GET が同じ待機や排他に入らない。同期 writer を呼ぶ場合も実行枠を固定し、要求ごとの無制限な Task 起動を避ける。 |
| 停止 | listener 側は受付ゲートを閉じ、停止トークンで読取・応答を取り消し、listener と保持している HTTP コンテキストを閉じる。停止経路は POST ハンドラーやクライアントへの応答を join しない。writer 側の処理に渡すものは検証済みデータのみとし、HTTP コンテキストを保持させない。停止と受付の競合は受付ゲートで所有者を確定し、停止後に新規の writer 呼び出しを開始させない。実行中の同期 writer I/O を HTTP の取消で強制中断できるとは仮定しない。writer 側の確定順は下記の RuntimeHost の停止順に従う。 |
| 要求の障害 | 認証不一致は拒否、スキーマやフレーミング不良は 400、サイズ超過は 413、受信期限切れは 408 または切断。本文 EOF、応答書き込み時の切断、停止による取消は要求内で処理し、ホスト障害に載せない。本文検証前の失敗では writer を呼ばない。writer 呼び出し後の応答消失からは書き込み結果を推定しない。 |
| writer の障害 | 検証済み入力を渡した後に writer 自体が失敗したことを、writer 呼び出し境界で判別する。クライアントが先に切断していてもその失敗を握りつぶさず、既存の writer／host 障害契約へ伝える。例外型だけで判定せず、本文・応答の I/O と writer I/O の発生箇所を分ける。 |

### 上限内に末尾用の枠を持つ

送信待ちと送信中を合算して最大 8,192 件・8 MiB。最終試行と最終有効観測のために各1件・8 KiB をこの上限の内側に予約する。通常枠は最大 8,190 件・8 MiB − 16 KiB。送信中も応答処理で解放するまで通常枠を占有し、予約枠と同一 ID を共有する場合は immutable payload を共有する。件数・バイトの合算は二重計上せず、バッチ作業バッファは既存の 256 KiB を上限とする。

最終試行は最新の確定した周回。最終有効観測は判断に使う現値を取得できた最新の周回で、判定不成立でも保持する。現値取得前の失敗では現値・観測 UTC を空にし、試行開始・失敗時刻、失敗箇所を残す。以前の比較元だけで有効観測に昇格させない。現値取得後の再読込失敗では、取得済みの現値を保持し、後段の失敗を追記する。両者が同じ ID のときは1件で両役を満たす。取得済みの現値が上限内に符号化できなければ期待 ID と時刻を保持し、古いレコードを代用せず診断失敗とする。

試合側は送信・空き・再試行を待たず、予約枠を原子的に更新する。両方の役割から外れた未送信記録を通常枠に移せない場合は中間欠落として数える。観測生成終了時に両 ID を固定し、未送信の中間を必要な分だけ破棄して両 ID を優先する。送信中のデータは上書きせず、受理済み ID は新規生成しない。

| 条件 | 読み戻しと診断判定 |
| --- | --- |
| 最終試行と最終有効観測が異なる | 同じ確定 MCAP から両 ID を各1件読み戻す。最終試行は分岐・失敗箇所・試行時刻、最終有効観測は元時刻・現値と payload を照合する。片方でも欠落・不一致なら診断失敗。 |
| 同一 ID／有効観測が一度もない | 同一 ID は1件を両条件で検証。有効観測なしは既存 JSON に明示し、存在する最終試行を読み戻す。 |
| 中間だけ欠落 | 既存 JSON の loop ごとの破棄件数と範囲、生成範囲と MCAP の ID から欠番を識別する。両末尾が検証できれば部分記録。 |

例として、送信停止中に有効な N を観測し、N+1 が現値取得前に失敗した場合、予約枠に N と N+1 が残る。始動失敗後に期限内で送信が復帰したら両方を優先し、同じ完成 MCAP に N の観測と N+1 の失敗が各1件あることを確認する。試合の開始失敗という結果は維持する。

### 受理契約

- 照合キーは 周回確定時の `(runId, loopName, iteration)`。送信元は型付きレコードの符号化済み UTF-8 を確定し、再送では同じバイト列を使う。照合対象はそのレコードの schema 版、元時刻などの全フィールドを含むバイト列。HTTP のバッチ構造、送信時刻、writer の生成時刻は含めない。
- provider 内の台帳は記録 ID と受理済みバイト列を持ち、同じ `gate` の中だけで参照・更新する。初出 ID は、台帳容量と格納領域を先に確保して仮登録し、同期 writer 呼び出しが正常に戻った後、追加割当てを伴わず受理済みに変える。仮登録は外へ見せない。失敗したら仮登録を無効化して `writeFailure` を保持し、それ以降の新規書き込み・受理応答を停止する。途中でバイトが出ていても書き直さず、既存の失敗ファイルの扱いを使う。型付き channel の登録失敗も同じ扱い。台帳容量は起動時に件数・バイトの上限を設定し、未登録 ID の枠不足は書く前に明示拒否する。受理済み ID の追い出しは行わない。
- POST の応答には各 ID の結果を返す。正常に戻った書き込み、または受理済みの同じバイト列との一致だけを受理として列挙する。応答は `gate` を解放して送信する。バッチは複数レコードの順次処理で、全体の巻き戻しは行わない。結果が返らなければ送信元は未確認として扱う。受理は当該 writer への同期書き込みを示す。完成ファイルの確定と読み戻しは下記の停止順に従う。
- AppHost は試合ごとに writer 起動世代を一つだけ割り当て、再送を同じ runId・起動世代へ限定する。既存 provider はプロセス再起動で新規出力を作るため、試合所有側で子の起動資格を消費済みとして保持し、同一試合の再起動を抑止する。再起動機構が起動資格を再利用できる場合は、provider 構築前に AppHost 側の一回限りの起動認可を要求する。所有側の状態を失った場合も同じ試合の起動を拒む。最初の writer 喪失や世代不一致はその試合の診断失敗とし、台帳の再構築、後継への再送、別ファイルとの合算は行わない。

| ケース | 期待結果 |
| --- | --- |
| A・B・C のうち A と B の writer 書き込みが完了し、C の前に処理が途切れて無応答 | 同世代への全件再送で A・B は既受理、C だけを初回書き込み。切断後にも C が書かれていた場合は C も既受理。読み戻しでは各 ID が1件。 |
| 同じ ID・同じ内容 | 既受理の結果を返し、writer 呼び出しなし。 |
| 同じ ID・別内容 | 当該 ID の競合を返す。既存レコードと台帳を保持し、競合を診断失敗として扱う。 |
| B の writer が失敗 | B は未受理、後続の C は未処理。以前の受理は完成を保証しない。既存の writer 故障経路に渡し、当該 MCAP を成功扱いしない。 |
| 同じ試合中に RuntimeHost が停止・再起動 | 旧世代の診断を失敗にし、後継へ送らない。同じ試合の二度目の provider 起動を拒む。別出力が存在する場合も二本を統合して成功扱いしない。 |

### AppHost の15秒期限

判断終了時に producer を閉じ、最終試行と最終有効観測それぞれの ID・該当する時刻・符号化済み payload の SHA-256 とループ別の生成範囲を固定する。試合制御用の取消とは別に単調時計で最大15秒の送信期限を計る。期限では新規送信・再試行を終了して HTTP 側の待ちを取り消す。送信側の状態遷移と期限時の集計を直列化して、以下を ID 単位で区別する。

| 期限時の状態 | 意味 |
| --- | --- |
| 未送信 | 送信 API に一度も渡していない。満杯で破棄した記録は別に数える。 |
| 結果不明 | 一度は送信 API に渡したが確定的な個別応答がない。部分バッチ、切断、期限取消を含む。取消は writer 未到達の証明に使わない。 |
| 受理済み／明示拒否 | D208-04 の個別結果。以前の送信が不明で、その後にバッチ全体を受け付けなかった応答しか来ない場合は結果不明を維持する。 |

AppHost は既存 `windows-match-result.json` に試合結果と診断の送信時点の情報を別の欄で保存してから既存の停止に進む。読み戻し用に runId・writer 世代・両末尾の情報、および writer に渡り得た ID と payload SHA-256 の照合情報を引き渡す。照合情報はレコード本体を持たない。同じ ID の再送は一行にまとめ、台帳の上限を超える場合は黙って照合情報を捨てず、診断の検証不能を明示する。

### Ctrl+C の受け渡し

固定基点のランチャーは `RunAppHostAsync` で共有コンソールの Ctrl+C を受け、自分の終了を抑えて AppHost の終了と出力回収を待つ。このハンドラーだけでは子プロセスへの同じコンソール通知を止められない。AppHost の既存の結果保存経路は `PersistResultAndStopAsync` の最後に `IHostApplicationLifetime.StopApplication()` を呼ぶ。

開発試合ではランチャーを Ctrl+C の入口にし、AppHost と RuntimeHost をランチャーの Ctrl+C 配信範囲から隔離する。初回はランチャーが既存の親子プロセス境界に設ける専用の制御通知（起動時に渡す継承パイプ等）で AppHost の試合判断用 token だけを取り消す。AppHost は受付済みの判断を抜け、両末尾を固定して producer を閉じる。排出完了または独立した15秒期限まで AppHost ホストと RuntimeHost を維持する。結果保存後に AppHost が `StopApplication()` を呼び、ホストの資源停止経路で RuntimeHost に正常停止を届ける。POST listener はホストから停止を受けて受付を閉じる。

ランチャーは二度目の Ctrl+C または既存の強制中断経路で協調停止を打ち切る。この場合は完成ファイルが残っていても当該試行の診断成功を報告しない。ランチャーは中断状態を既存結果欄または既存出力に記録し、試合の中断扱いを保持する。

### RuntimeHost の停止順

RuntimeHost はホスト停止を受け、既存 listener の HTTP 受付停止で新規 POST を遮断し、本文・応答の待ちを取り消す。HTTP 側の停止はハンドラーの join を行わない。writer への進入は provider 側でも閉じ、書き込み開始判定と停止の境界を同じ排他契約で直列化する。境界より前に進入した同期書き込みは、成功・ID 台帳更新または故障記録まで同じ gate 内で完結する。残りのバッチ項目は進入できない。McapDiagnosticsHostRunner が呼ぶ `Complete` は同じ gate を取得してから実行するため、進入済みの書き込みを追い越さず、確定後の書き込みも起きない。HTTP 応答の送信はこの順序の条件に含めない。

15秒は AppHost の送信期限であり、同期ディスク I/O の完了期限ではない。停止監視の期限内に RuntimeHost の正常終了を観測できない場合は検証不能として診断失敗を記録する。既存の停止・強制終了方針の中で扱い、I/O が止まったまま別の処理で Complete したり .partial を完成扱いしたりしない。

### 確定ファイルの特定と検証担当

ランチャーが確保した今回専用の成果物領域に、AppHost が唯一の RuntimeHost 子へ runId・writer 世代と結び付く明示的な出力先を渡す。既存 provider がその場所に排他的に一つだけ作成する。対応する完成名を起動時に決め、既存結果 JSON に記録する。ランチャーは起動時に握った期待値とも照合し、最新ファイルの検索や世代をまたぐ合算は行わない。MCAP 自体にも runId・writer 世代をメタデータとして一度書く。観測がゼロでも帰属を照合できる。

| 終了経路 | AppHost と RuntimeHost | ランチャーの確認 |
| --- | --- | --- |
| 正常停止 | AppHost が送信集計を書いて停止を要求。RuntimeHost が正常に終了し、既存 Complete／FlushToDisk／close／rename を実行。 | AppHost の終了と writer の停止後、今回の完成名だけを開いて下記の検証を行う。 |
| 開始失敗で AppHost が非ゼロ終了 | 試合失敗の結果を保存し、観測済みの末尾を優先して期限内に送る。RuntimeHost 自身の停止が正常なら同じ手順で確定する。 | 非ゼロ返却の分岐より前に同じ検証を行い、元の試合終了理由と終了コードを保持する。 |
| Ctrl+C | 初回は試合判断だけを取り消し、排出完了または15秒期限までは RuntimeHost を維持する。その後に AppHost ホストを止め、RuntimeHost を正常停止させる。 | 協調停止を観測できれば同じ検証。二度目・強制中断・停止期限切れ、結果 JSON 欠落、照合不能は診断失敗として既存の出力に報告する。中断の終了扱いを保持する。 |

ランチャーは完成 MCAP のメタデータで runId・世代を検証し、型付きトピックで各 ID の出現回数、生成範囲に対する欠番、両末尾 ID・該当する時刻、スキーマと payload の SHA-256 を確認する。受理済み ID の欠落や重複、他の runId、想定外 ID、内容不一致、末尾欠落は診断失敗。結果不明だった ID は有無と内容を読み戻して解決し、両末尾が正しく中間だけが欠けた場合は部分記録とする。結果は既存 JSON の診断欄だけに反映し、保存不能時は既存ランチャー出力に報告する。試合の結果・終了コードは診断とは独立させる。

診断報告の `status` は MCAP と当該試合結果を照合した読み戻し状態を表し、結果の書き戻しの成否は含まない。書き戻しを含む診断全体の合否は `passed` と検証コマンドの終了コードで判断する。試合の終了コード 0 は診断成功を意味しない。

## コード出典（固定基点）

- [AppHost の match runtime 登録 / endpoint binding](https://github.com/ibis-ssl/Duck/blob/af7e78b39197bf30495327f46b28668e2cc11fda/Testing/Duck.Testing.AppHost/Program.cs)
- [WindowsDevelopmentMatch と EndpointReference 利用](https://github.com/ibis-ssl/Duck/blob/af7e78b39197bf30495327f46b28668e2cc11fda/Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs)
- [RuntimeVisionDiagnosticsHttpService の listener / GET-only route](https://github.com/ibis-ssl/Duck/blob/af7e78b39197bf30495327f46b28668e2cc11fda/Tracker/Tracker.RuntimeHost/RuntimeVisionDiagnosticsHttpService.cs)
- [RuntimeHost の provider / runner 登録](https://github.com/ibis-ssl/Duck/blob/af7e78b39197bf30495327f46b28668e2cc11fda/Tracker/Tracker.RuntimeHost/Program.cs)
- [McapDiagnosticsLoggerProvider の現行 channel / write / Complete](https://github.com/ibis-ssl/Duck/blob/af7e78b39197bf30495327f46b28668e2cc11fda/Tracker/Tracker.Diagnostics.Mcap/McapDiagnosticsLoggerProvider.cs)
- [McapDiagnosticsHostRunner の Complete / Dispose / 例外順](https://github.com/ibis-ssl/Duck/blob/af7e78b39197bf30495327f46b28668e2cc11fda/Tracker/Tracker.Diagnostics.Mcap/McapDiagnosticsHostRunner.cs)
- [RefereeDriver の observation / 判断 loop](https://github.com/ibis-ssl/Duck/blob/af7e78b39197bf30495327f46b28668e2cc11fda/Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs)
- [RefereeMatchProgress の kickoff loop state](https://github.com/ibis-ssl/Duck/blob/af7e78b39197bf30495327f46b28668e2cc11fda/Testing/Duck.Testing.RefereeDriver/RefereeMatchProgress.cs)
- [/diagnostics の既存表示](https://github.com/ibis-ssl/Duck/blob/af7e78b39197bf30495327f46b28668e2cc11fda/Tracker/Tracker.DebugHost/Components/Pages/Diagnostics.razor)

[^scope]: [診断記録の対象課題](https://github.com/ibis-ssl/Duck/issues/208)・[Windows 構成の調査](https://github.com/ibis-ssl/Duck/issues/128)。コード基点は `af7e78b39197bf30495327f46b28668e2cc11fda`。
