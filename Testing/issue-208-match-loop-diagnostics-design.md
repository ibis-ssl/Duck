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
| ① ランチャー | Windows。今回の runId・出力先を割り当て、終了後に完成 MCAP を読み戻す。 |
| ② AppHost sender | Windows。判断ごとの確定記録を待たずに受け取り、末尾を保持して送る。既存結果 JSON に送信集計を残す。 |
| ③ 既存 RuntimeHost listener | Windows。loopback POST を別処理枠へ渡し、writer の個別受理結果を HTTP で返す。GET は独立して応答する。 |
| ④ 既存 writer | Windows。同期書き込みと ID 台帳更新を同じ排他区間で行う。停止時には書き込みを閉じてから確定する。 |
| ⑤ 確定 MCAP | Windows。単一ファイル。ランチャーが runId・世代・欠落・末尾・重複・payload を照合する。 |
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
| 継続ループの WaitForNextAsync 直後から onObservation まで | 渡した cursor、返った RequestSequence、前回 UDP と今回 UDP の counter と packet timestamp、今回の command / stage / next command。AppHost の既存コールバックが使う secondHalfSetup、BlueTeamOnPositiveHalf、stage と command。 | 待機失敗、sequence 非増加、状態後退、ForceStart 境界、既存の後半準備コールバックの該当有無と送信結果。コールバックから同じ枠へ追記する。 |
| pendingAction 判定から UDP POST_GAME 判定まで | pending の action / Before / Stage、今回 UDP と比較に使う前回 UDP。新鮮さ判定の counter / packet timestamp、効果判定の command / stage。 | 効果確認済みで pending 解除、状態変化なしで continue、期待効果不一致で失敗。続いて POST_GAME の新鮮さ判定と終了または失敗。 |
| UDP/API 整合確認と初回の SelectNormalMatchContinueAction | UDP stage / command / next command、観測時点の API command / phase / stage / stage clock、API snapshot の有無と next command / team。 | 整合しない場合の continue、初回候補なしの continue、または最初の候補。 |
| 候補あり時の既存 ReadContinuationStateAsync と各再判定 | 2回目の判断入力として、再取得した state の有無、取得時刻、command / phase / stage / stage clock / next command / team、ContinueActions。観測時 API と別に保存する。 | 読取失敗、文脈不一致、初回 ForceStart の文脈不一致による continue。再取得の時計で候補を選び直した結果、候補なし、候補変更、ForceStart の再確認結果（ログだけで進む箇所を含む）。 |
| READY_MANUAL と送信の判定 | 選び直した action の API 名、リスト内の Type / ForTeam / State / HasContinuationIssues、attemptKey の candidate / UDP counter / API stage と HashSet.Add の既存戻り値。 | UNKNOWN 対象で READY_MANUAL かつ問題なしの候補有無、試行済みによる continue、ローカル送信完了と pending 設定、または送信例外で結果不明。後続周回の効果確認で送信結果を上書きしない。 |

既存の本文診断は一部の境界で発行され、状態によって重複排除も行う。周回記録はその出力ではなく判断ループが所有する。最初のスナップショットが既に POST_GAME の場合はループ前の終了であり、周回番号を発行しない。期限による終了では当該周回に待機・読取・送信の取消箇所を残し、外側の既存処理が MaximumTimeReached を返す。外部取消は従来どおり伝播する。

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

送信待ちと送信中を合算して最大 8,192 件・8 MiB。うち 1 件・8 KiB を末尾用に予約し、通常枠は最大 8,191 件・8 MiB − 8 KiB とする。送信中も応答処理で解放するまで元の枠を占有する。バッチを組むための本文コピーは従来の 256 KiB 上限内の単一作業バッファとし、レコードの滞留先として使わない。個々の記録は従来どおり 8 KiB 以下。

新しい観測はまず末尾枠に置く。以前の末尾が未送信なら通常枠へ移し、件数かバイト上限で移せなければ、中間欠落として数えて置き換える。送信側は通常枠の空きに末尾を移せるときだけ、末尾を送信中にする。送信中のデータは上書きせず、新着は予約枠に入る。観測生成終了時に最終 recordId と元時刻を固定し、通常枠が満杯なら未送信の中間を必要な分だけ破棄して、最終レコードを次の送信可能なバッチで優先する。進行中の要求はその既存期限に従い、最終レコードがすでに送信中または受理済みなら同じ ID を追加生成しない。

枠の更新は試合側を単一 producer とし、送信側との受け渡しは原子的な所有権移転で行う。試合側は空き・送信・再試行を待たず、同期 I/O や待機ロックを使わない。最新観測が上限内に符号化できなければ、最終 ID と元時刻だけを固定長の状態へ保持し、古い値を最終扱いせず診断失敗とする。

### 結果の識別

| 条件 | 記録・診断結果 |
| --- | --- |
| 満杯で旧末尾や未送信中間を破棄 | 既存 result JSON の診断欄に loop ごとの件数、先頭・末尾 iteration、上限理由を出す。範囲の両端は欠落の目安であり、その間の全件欠落を意味しない。生成した loop ごとの最終 iteration と、同じ MCAP で読み戻した recordId を突き合わせ、欠番を特定する。再送の結果不明は破棄件数に入れない。 |
| 最終 recordId と元時刻・内容が確定した MCAP にある | 末尾保存を確認する。中間欠落があれば診断は部分記録として表示する。 |
| 最終記録が上限超過、送信不能、応答不明、または完成ファイルに見当たらない | 上限超過や未送信は診断失敗。応答不明は読み戻しで解消し、完成 MCAP がない、読めない、最終 ID がない、内容が一致しない場合は診断失敗とする。既存 result JSON の試合終了理由と別の欄で扱う。 |

### 始動失敗後に復帰する例

送信停止中に通常枠が満杯になり、提示待ちの周回 812 と 813 が順に末尾枠に到着したとする。812 は通常枠へ移せず、破棄を数える。始動が失敗して観測生成が閉じる時点で、813 の recordId・元の API 観測時刻・状態を最終として固定する。既存排出期限内に送信が復帰したら、813 を優先して既存 RuntimeHost writer に渡す。writer が正常停止して MCAP が確定した後、同じファイルの型付きトピックから 813 を読み戻し、元の時刻と内容を照合する。起動失敗という試合結果はそのまま、診断は「末尾あり・中間欠落あり」となる。送信が期限内に復帰せず、読み戻しでも 813 を確認できない場合は診断失敗を記録する。使用するファイルは既存の MCAP と既存の試合結果 JSON。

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

判断終了時に producer を閉じ、末尾 ID・元時刻・符号化済み payload の SHA-256 とループ別の生成範囲を固定する。試合制御用の取消とは別に単調時計で最大15秒の送信期限を計る。期限では新規送信・再試行を終了して HTTP 側の待ちを取り消す。送信側の状態遷移と期限時の集計を直列化して、以下を ID 単位で区別する。

| 期限時の状態 | 意味 |
| --- | --- |
| 未送信 | 送信 API に一度も渡していない。満杯で破棄した記録は別に数える。 |
| 結果不明 | 一度は送信 API に渡したが確定的な個別応答がない。部分バッチ、切断、期限取消を含む。取消は writer 未到達の証明に使わない。 |
| 受理済み／明示拒否 | D208-04 の個別結果。以前の送信が不明で、その後にバッチ全体を受け付けなかった応答しか来ない場合は結果不明を維持する。 |

AppHost は既存 `windows-match-result.json` に試合結果と診断の送信時点の情報を別の欄で保存してから既存の停止に進む。読み戻し用に runId・writer 世代・末尾情報、および writer に渡り得た ID と payload SHA-256 の照合情報を引き渡す。照合情報はレコード本体を持たない。同じ ID の再送は一行にまとめ、台帳の上限を超える場合は黙って照合情報を捨てず、診断の検証不能を明示する。

### RuntimeHost の停止順

RuntimeHost は 既存 listener の HTTP 受付停止で新規 POST を遮断し、本文・応答の待ちを取り消す。HTTP 側の停止はハンドラーの join を行わない。writer への進入は provider 側でも閉じ、書き込み開始判定と停止の境界を同じ排他契約で直列化する。境界より前に進入した同期書き込みは、成功・ID 台帳更新または故障記録まで同じ gate 内で完結する。残りのバッチ項目は進入できない。McapDiagnosticsHostRunner が呼ぶ `Complete` は同じ gate を取得してから実行するため、進入済みの書き込みを追い越さず、確定後の書き込みも起きない。HTTP 応答の送信はこの順序の条件に含めない。

15秒は AppHost の送信期限であり、同期ディスク I/O の完了期限ではない。停止監視の期限内に RuntimeHost の正常終了を観測できない場合は検証不能として診断失敗を記録する。既存の停止・強制終了方針の中で扱い、I/O が止まったまま別の処理で Complete したり .partial を完成扱いしたりしない。

### 確定ファイルの特定と検証担当

ランチャーが確保した今回専用の成果物領域に、AppHost が唯一の RuntimeHost 子へ runId・writer 世代と結び付く明示的な出力先を渡す。既存 provider がその場所に排他的に一つだけ作成する。対応する完成名を起動時に決め、既存結果 JSON に記録する。ランチャーは起動時に握った期待値とも照合し、最新ファイルの検索や世代をまたぐ合算は行わない。MCAP 自体にも runId・writer 世代をメタデータとして一度書く。観測がゼロでも帰属を照合できる。

| 終了経路 | AppHost と RuntimeHost | ランチャーの確認 |
| --- | --- | --- |
| 正常停止 | AppHost が送信集計を書いて停止を要求。RuntimeHost が正常に終了し、既存 Complete／FlushToDisk／close／rename を実行。 | AppHost の終了と writer の停止後、今回の完成名だけを開いて下記の検証を行う。 |
| 開始失敗で AppHost が非ゼロ終了 | 試合失敗の結果を保存し、観測済みの末尾を優先して期限内に送る。RuntimeHost 自身の停止が正常なら同じ手順で確定する。 | 非ゼロ返却の分岐より前に同じ検証を行い、元の試合終了理由と終了コードを保持する。 |
| Ctrl+C | 最初の取消で試合判断を止める。猶予が残る協調停止では別の送信期限を使い、その後 RuntimeHost を停止する。強制終了や停止期限切れでは確定を保証できない。 | 協調停止を観測できれば同じ検証。停止を観測できない、結果 JSON がない、または照合不能なら診断失敗として既存の出力に報告する。中断の終了扱いを保持する。 |

ランチャーは完成 MCAP のメタデータで runId・世代を検証し、型付きトピックで各 ID の出現回数、生成範囲に対する欠番、末尾 ID・元時刻、スキーマと payload の SHA-256 を確認する。受理済み ID の欠落や重複、他の runId、想定外 ID、内容不一致、末尾欠落は診断失敗。結果不明だった ID は有無と内容を読み戻して解決し、末尾が正しく中間だけが欠けた場合は部分記録とする。結果は既存 JSON の診断欄だけに反映し、保存不能時は既存ランチャー出力に報告する。試合の結果・終了コードは診断とは独立させる。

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
