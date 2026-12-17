# Duck #144 の文書検査とルート README の修正

[親課題 #144](https://github.com/ibis-ssl/Duck/issues/144) の5文書を全文で検査した。[子課題 #348](https://github.com/ibis-ssl/Duck/issues/348) では [ルート README の5行](https://github.com/ibis-ssl/Duck/compare/647e3e7407688707822ac74c115d04580213e6d5...e83704dc99f862d65dd2cc0b729013d4385b4e8c) を変更した。読みやすさの指摘は合計45件から43件（警告41件から39件、参考4件は変化なし）、許可語検査の指摘は1,515件から1,512件に減った。Aspire 試験環境の設計書は変更前から両検査に合格した。

## 検査結果

比較した版は [課題起票時](https://github.com/ibis-ssl/Duck/tree/985ce8e7eb9357bd08c2b76ebb33a85fd304f59f)、[変更前の main](https://github.com/ibis-ssl/Duck/tree/647e3e7407688707822ac74c115d04580213e6d5)、[README 修正後](https://github.com/ibis-ssl/Duck/tree/e83704dc99f862d65dd2cc0b729013d4385b4e8c)。各欄は「Yomiyasu 厳格モードの全指摘数（警告 `warn` と参考 `info` の合計） / 許可語検査の指摘数」。各文書で、Yomiyasu は警告かエラーが残ると終了値1、許可語検査は未登録語が残ると終了値1になる。該当しない場合は終了値0だった。

起票時の49件は警告44件、参考5件。参考のうち工程台帳の1件は変更前の main で解消済みで、作業台帳の4件が残る。参考だけでは検査は失敗しない。

| 対象（変更前の行番号） | 起票時 | 変更前 | 修正後 |
| --- | ---: | ---: | ---: |
| [ルート README](https://github.com/ibis-ssl/Duck/blob/647e3e7407688707822ac74c115d04580213e6d5/README.md) | 6 / 57 | 2 / 4 | 0 / 1 |
| [試験手順](https://github.com/ibis-ssl/Duck/blob/647e3e7407688707822ac74c115d04580213e6d5/Testing/README.md) | 0 / 46 | 1 / 10 | 1 / 10 |
| [Aspire 試験環境](https://github.com/ibis-ssl/Duck/blob/647e3e7407688707822ac74c115d04580213e6d5/Tracker/Design/Testing/aspire-simulation-test-environment.md) | 0 / 181 | 0 / 0 | 0 / 0 |
| [工程台帳](https://github.com/ibis-ssl/Duck/blob/647e3e7407688707822ac74c115d04580213e6d5/Tracker/Design/phases-status.md) | 3 / 1,447 | 2 / 1,465 | 2 / 1,465 |
| [作業台帳](https://github.com/ibis-ssl/Duck/blob/647e3e7407688707822ac74c115d04580213e6d5/Tracker/Design/tasks-status.md) | 40 / 25 | 40 / 36 | 40 / 36 |
| 合計 | 49 / 1,756 | 45 / 1,515 | 43 / 1,512 |

### 起票時から残る指摘

起票時の文書に今回の main の辞書を適用すると、工程台帳だけが1,447件から1,442件に減った。差は英字の MCAP が1件、形態素の merge が4件。辞書の差と文書の差を混ぜないため、以下は両版を同じ辞書で比較した。

- Git の行差分で変更のない行を対応付け、検査の種類と表記が一致した指摘を重複数まで数えた。変更前の1,515件のうち、工程台帳1,407件と作業台帳7件は起票時と同じ行に残っていた。ほかの101件は追加・編集された行にあり、すべてを新しい問題とは断定できない。
- Yomiyasu は作業台帳の39件で、変更のない行の指摘種別と対象文も一致した。箇条書きの割合は文書全体の判定なので、この39件には含めていない。

## 直した箇所と残した理由

| 文書・行 | 指摘と判断 |
| --- | --- |
| ルート README 9、22、67 | 「シミュレーター」を試験手順と同じ「シミュレータ」に変更。録画の指定には「ファイルパス」を使った。どちらも登録済み。 |
| ルート README 56、59 | 「ます」が3回以上続く箇所を直した。ロボットとボールで追跡方式が異なる点と、別の設定ファイルを指定する操作を明記した。YAML は必要な形式名なので残した。 |
| 試験手順 1、11、16、27、29、51 | 箇条書きの割合は34.5%。文書全体の警告で、1行目が誤っているわけではない。用語はゲームコントローラー、ビューワー、設定ファイル名、形式名、ROS バッグ。ほかの試験手順の変更と混ぜていない。 |
| 工程台帳 1、378 | 箇条書きが43.8%。「正本」はどの資料を判断の基準にするかを指す。言い換える場合も、作業状況文書と課題本文の両方を残す。 |
| 工程台帳 388、392 など | 英語で記録した検証結果や状態名が多い。388行に87件、392行に88件。識別子と当時の合否を保ち、説明文だけを日本語に直すのが次の候補。 |
| 作業台帳 1、343、389、411、515、519 | 箇条書きが76.7%。389行は「正本」、343、411、515、519行は否定による対比。515、519行は過去の判断と修正の範囲を区別するため、機械的に否定を外さない。 |
| 作業台帳の下記34行 | 行末のコロン。完了条件など下位項目を紹介する見出しなので、各項目と階層を保って記号だけを見直せる。 |

作業台帳のコロン：210、297、341、346、351、362、367、373、384、393、397、407、414、418、426、431、435、441、445、449、455、459、464、468、474、478、484、491、495、501、506、511、516、520行。

**許可語の提案：YAML。** [README 59行](https://github.com/ibis-ssl/Duck/blob/e83704dc99f862d65dd2cc0b729013d4385b4e8c/README.md#L59) の「別の YAML ファイルで起動するには」と、[試験手順 29行](https://github.com/ibis-ssl/Duck/blob/647e3e7407688707822ac74c115d04580213e6d5/Testing/README.md#L29)・[51行](https://github.com/ibis-ssl/Duck/blob/647e3e7407688707822ac74c115d04580213e6d5/Testing/README.md#L51) で形式名を明示するために使う。単に「設定ファイル」とすると、形式を読み取れない。辞書への登録はしていない。ファイル名 apphost.yaml は別の判定で、YAML の登録だけで解消するとは限らない。

## 行ごとの未登録語

変更前の行番号で示す。修正後はルート README の59行の YAML だけが同文書に残り、ほかの4文書の結果は変わらない。

件数は検査が出した指摘の延べ数。たとえば、英字の match は英字検査と形態素検査で別々に指摘される場合がある。形態素検査は正規形にカタカナが含まれる名詞も拾う。同一行・同一種類の同じ表記は「×回数」でまとめた。

<details>
<summary>ルート README：4件</summary>

| 行 | 件数 | 英字検査 | 形態素検査 |
| ---: | ---: | --- | --- |
| 9 | 1 | — | シミュレーター |
| 22 | 1 | — | シミュレーター |
| 59 | 1 | YAML | — |
| 67 | 1 | — | パス |

</details>

<details>
<summary>試験手順：10件</summary>

| 行 | 件数 | 英字検査 | 形態素検査 |
| ---: | ---: | --- | --- |
| 11 | 2 | — | ゲーム、コントローラー |
| 16 | 1 | — | ビューワー |
| 27 | 2 | — | ゲーム、コントローラー |
| 29 | 3 | apphost.yaml、YAML×2 | — |
| 51 | 2 | YAML | バッグ |

</details>

<details>
<summary>工程台帳：1,465件（英字829、形態素636）</summary>

| 行 | 件数 | 英字検査 | 形態素検査 |
| ---: | ---: | --- | --- |
| 5 | 3 | kickoff | kickoff、ローカル |
| 7 | 25 | HEAD、match、image、GC、PREPARE、wire、Yellow×2、Blue×2、KICKOFF、team、stage、score | match、image、wire、Yellow×2、Blue×2、KICKOFF、team、stage、score |
| 9 | 19 | wire、relay、flush、image、Planner、full-match、gate | wire、ケース×2、フィルター、relay、flush、コード、image、Planner、match、gate、ローカル |
| 49 | 2 | main | main |
| 59 | 9 | run、raw、Issue、POST_GAME | MATCH、run、Issue、POST、GAME |
| 60 | 12 | branch、HEAD×2、Draft、base、push、run、exact | ローカル、Draft、run、exact |
| 61 | 7 | medium、finding×2、ResourceId、reviewer、severity | medium |
| 62 | 27 | skip、JAR、focused、test、exact-HEAD、pull_request、tests×2、desktop、policy、publish×2、workflow_dispatch、full-stack、job、success | skip、test、exact、pull、request、policy、workflow、dispatch、stack、job、success |
| 63 | 33 | run、digest×2、Hub、latest、tag、native、archive、EOF、RefereeRecords、VisionDetectionRecords、observer、source×2、failure、allocated、address、MATCH、capture、tuple、false | run、digest×2、native、archive、observer、source×2、address、MATCH、tuple、false |
| 64 | 18 | normal、fix、verification、report、JAR、reviewer×2、HEAD、closure、path、passed、scope | fix、report、closure、ギャップ、path、MATCH |
| 65 | 10 | game-log、JAR、resource、environment、callback | game、log、モデル、resource、environment |
| 66 | 21 | Skill×2、gap、work-context、task-manager、review-worker、report、workflow、high | Skill×2、work、context、task、manager、review、worker、report、workflow、high、ルール |
| 67 | 29 | Feedback、classification、main、active、manager-only-coding-delegation、source×2、edit、ledger、fix、feedback、row、Skill、bounded、implementation、follow-up、worker | main、manager、only、coding、delegation、source×2、fix、Skill、implementation、follow-up、worker |
| 68 | 24 | dotnet×2、test×2、failed、passed、skipped、exact-HEAD、workflow_dispatch、success×2、publish、HEAD | ゲート、test×2、ローカル×2、skipped、exact、workflow、dispatch、success×2 |
| 70 | 7 | initial、source-attribution、status | initial、source、attribution、status |
| 84 | 2 | — | コード、レビュアー |
| 86 | 1 | IFR | — |
| 87 | 2 | — | アプリ、レビュアー |
| 91 | 4 | Issue、Draft | Issue、Draft |
| 92 | 11 | Issue、OPEN、HEAD、gh-stack、base、rebase、stack | Issue、OPEN、stack×2 |
| 93 | 10 | run、HEAD、referee、vision、tracker | run、ソース、コード、referee、vision |
| 94 | 6 | run×2、tracker | run×2、ソース |
| 98 | 2 | Draft | Draft |
| 124 | 2 | Issue | Issue |
| 126 | 4 | GC | コード×3 |
| 127 | 3 | GC×2 | コード |
| 129 | 2 | Issue | Issue |
| 130 | 5 | task | task、issue、bridge、de |
| 132 | 2 | localhost、bind | — |
| 134 | 1 | HEAD | — |
| 135 | 2 | Red | Red |
| 137 | 6 | tasks-status.md、reports | status、issue、bridge、implementation |
| 138 | 10 | Draft、lint、Issue、close、merge | Draft、lint、Issue、close、merge |
| 386 | 6 | Issue、status、update | Issue、status、update |
| 388 | 87 | At、implementation、HEAD、the×3、offline、motion、verifier、has、passed×2、normal、review×2、are、closed、Exact-head、run×2、standard、test、job、packet-flow、and×2、full-stack、acceptance、were、skipped、Issue、remains×2、incomplete、live、was、not、because、primary、evidence、that、current、version、matches、is×2、unavailable、Draft、unmerged、Independent、final、pending | implementation、the×3、motion、review×2、closed、Exact、run×2、standard、test、job、packet、and×2、stack、acceptance、were、skipped、Issue、incomplete、live、MATCH、not、because、primary、evidence、current、version、Draft、Independent、final、pending |
| 390 | 6 | Issue、status、update | Issue、status、update |
| 392 | 88 | At、source、HEAD、the×3、offline、verifier、has、passed×2、normal、review×2、and×3、are、closed、Exact-head、run×2、standard、test、job、packet-flow、full-stack、acceptance、were、skipped、Issue、remains×2、incomplete、live、was、not、because、primary、evidence、that、current、version、matches、is×2、unavailable、Draft、unmerged、fresh、independent、final、pending | source、the×3、review×2、and×3、closed、Exact、run×2、standard、test、job、packet、stack、acceptance、were、skipped、Issue、incomplete、live、MATCH、not、because、primary、evidence、current、version、Draft、independent、final、pending |
| 396 | 6 | HEAD、main×2、origin | main×2 |
| 397 | 9 | Match、Planner×2、adapter | Match、Planner×2、モデル、adapter |
| 399 | 13 | HEAD、full-stack×2、run、Vision、helper、Planner | stack×2、run、Vision、helper、Planner |
| 400 | 4 | Draft、Issue | Draft、Issue |
| 401 | 3 | exact-head、HEAD | exact |
| 403 | 6 | Match、Planner、adapter | Match、Planner、adapter |
| 405 | 9 | passed、failed、skipped、native、verifier、skip | skipped、native、skip |
| 409 | 3 | focused、test | test |
| 410 | 24 | HEAD、fail、Vision、wrapper、detection、field、parser、merge、false、pass×2、unknown、packet | fail、Vision、detection、field、parser、merge、false、pass×2、unknown、packet |
| 411 | 20 | wrapper、wire、field×2、detection、motion、evidence、malformed、suffix、passed、fix、verification | wire、field×2、detection、motion、evidence、suffix、fix |
| 412 | 8 | HEAD×3、push、Draft、full-stack | Draft、stack |
| 416 | 18 | commit、Reader、wrapper、detection、motion、evidence、malformed、suffix、unknown、field | commit、Reader、detection、motion、evidence、suffix、unknown、field |
| 417 | 29 | medium、closed、detection、duplicate、unknown、malformed、probe、true×2、false×2、focused、reader、suite、passed | レビュアー、medium、closed、ソース、detection、duplicate、unknown、probe、true×2、false×2、reader、suite |
| 418 | 1 | CodexSandboxOffline | — |
| 419 | 12 | HEAD×2、full-stack、run、Match、Controller、helper | stack、run、Match、Controller、helper |
| 420 | 6 | Draft、push、source、uniqueness | Draft、source |
| 424 | 23 | Issue×2、POST_GAME、open×2、Draft、base、branch、HEAD×2、run、success、main | Issue×2、POST、GAME、open×2、Draft、run、success、main |
| 425 | 18 | host、run、participant、ready、Recorder、archive、tracker、receive、count、Issue | ローカル、host、run、participant、archive、receive、count、Issue |
| 426 | 26 | run×2、artifact、host、geometry、active、GC、tracker×2、stdout、recorder、packet、counts、source、valid、scope、HEAD×2 | run×2、host、geometry、packet、source、MATCH×2 |
| 427 | 15 | artifact、diagnostics、input、count、planner、image、pins、packet、protocol | input、count、planner、image、packet、protocol |
| 428 | 1 | HEAD | — |
| 430 | 24 | current、HEAD×2、run、failure、failed、passed、skipped、TimeoutException、DockerCliProcessRecoveryException、success、flaky、rerun、full-stack、job、skip | current、run、skipped、success、コード、stack、job、skip |
| 432 | 2 | run | run |
| 434 | 10 | base、HEAD、MatchController、archive、verifier、bounded、diagnostic | archive、diagnostic、回帰テスト |
| 435 | 39 | run、MatchController、log、ball-only、setup、GC、continuation、STOP×2、FORCE_START×2、archive、replay、NORMAL_SECOND_HALF、Vision、ball、motion、acceptance | run、log、counter×3、ball×2、only、setup、STOP×2、FORCE×2、START×2、archive、replay、HALF、Vision、motion、acceptance |
| 436 | 19 | STOP×2、NEXT、FORCE_START、END_GAME、run、MaximumTimeReached、ball_sensor_active | コード、STOP×2、NEXT、FORCE、START、GAME、run、ball、sensor、ブロック |
| 437 | 32 | Referee×2、STOP、NextCommand、FORCE_START×4、continuation×2、state、READY_MANUAL、issues、planner、packet、protocol | Referee×2、STOP、FORCE×4、START×4、state、MANUAL、planner、packet、protocol |
| 438 | 32 | reader、Referee、driver、suite、skip、MatchLinuxBindPermissionsTests、native、verifier、dynamic-skip、failure、archive、replay、records、RecordStreamComplete、true×2、motion、Passed | ローカル、reader、Referee、driver、suite、skip×2、native、ケース、archive、replay、true×2、motion |
| 439 | 11 | HEAD、full-stack、MATCH、POST_GAME、commit、push | stack、MATCH、POST、GAME、commit |
| 443 | 17 | FORCE_START、continuation、next-command、team、Referee、ball、trace、truncated | FORCE、START、next、team、Referee、counter、ball、trace、コレクション |
| 444 | 11 | ForceStart、ball、trace×2、timeline | シリアライズ、counter、ball、trace×2、timeline |
| 445 | 11 | focused、tests、passed×3、skipped、failed、native、verifier | skipped、native |
| 446 | 7 | trace、bounded、collection、planner | trace、collection、planner |
| 447 | 8 | exact-HEAD、HEAD、MATCH、POST_GAME | exact、MATCH、POST、GAME |
| 449 | 9 | ForceStart、STOP、negative、edge、coverage | STOP、negative、edge、coverage |
| 450 | 22 | closure、matrix、ForceStart、POST_GAME、stale、STOP、effect、point、presence、Infinity、focused×2、tests | closure、matrix、POST、GAME、STOP、effect、point、presence、Infinity |
| 452 | 5 | passed、skipped、failed、focused | skipped |
| 453 | 8 | EOF、final、append、flag、fixture、focused | final、append |
| 454 | 8 | focused、test、skip、fail、verifier | test、skip、fail |
| 455 | 16 | NextCommandForTeam、null×2、read、next-command、team、stage、ForceStart、effect、focused | null×2、next、team、stage、effect |
| 456 | 9 | focused、skip、fail、verifier、diff、check | skip、fail、check |
| 461 | 15 | HEAD、run、success、full-stack、acceptance、job、skipped、MATCH | run、success、stack、acceptance、job、skipped、MATCH |
| 462 | 11 | closed、focused、passed×2、skipped、failed、native、verifier | closed、skipped、native |
| 463 | 23 | HEAD×2、MATCH、POST_GAME×2、run、MaximumTimeReached、fullMatchPassed、false、Draft、base、task | MATCH、POST×2、GAME×2、run、counter、false、Draft、task、issue |
| 464 | 11 | PATH、mode、match、workflow、HEAD | ローカル、PATH、mode、match、workflow、スクリプト |
| 469 | 16 | HEAD、medium×2、archive×2、raw、bytes、upload、tree、Issue | medium×2、archive×2、tree、Issue |
| 470 | 3 | POST_GAME | POST、GAME |
| 471 | 20 | workflow、archive-preservation、tar、SHA、binary、bytes、ZIP、recovery、archive、validator、log.gz、raw、copy | workflow、archive×2、tar、binary、log、copy |
| 472 | 27 | focused、tests、passed×2、diff、check、MATCH、report、tracking、commit、push、matching、normal、fix、verification、independent、reviewer、finding、closure | check、MATCH、report、tracking、commit、fix、independent、closure |
| 474 | 7 | run、STOP、FORCE_START | run、STOP、FORCE、START |
| 476 | 15 | run、HEAD、publish、resource、readiness、Vision、capture、artifact、upload、gate | run、resource、readiness、Vision、gate |
| 477 | 32 | Referee、counter、STOP、next、command、FORCE_START、stage、resource、live、logs、archive、rosbag、motion、verifier、records×2、Vision、active、window | Referee、counter、STOP、next、FORCE、START、stage、resource、live、archive、motion、Vision、window |
| 478 | 15 | STOP、NEXT、FORCE_START×2、POST_GAME、run | STOP、NEXT、FORCE×2、START×2、POST、GAME、run |
| 479 | 17 | HEAD、continuation、state、MaximumTimeReached、match、planner、protocol、FORCE_START、READY_MANUAL | state、ローカル、match、planner、protocol、FORCE、START、MANUAL |
| 480 | 12 | focused、test、passed×2、tracked、files、modified、commit、push | ローカル、test、commit |
| 481 | 14 | exact-head、run×2、HEAD、POST_GAME、Issue、Draft | exact、run×2、POST、GAME、Issue、Draft |
| 483 | 2 | run | run |
| 485 | 8 | run×2、setup、Vision | run×2、setup、Vision |
| 486 | 13 | PREPARE_KICKOFF_YELLOW、counter、Blue×2、timeout、state、PREPARE | KICKOFF、YELLOW、counter、Blue×2、state |
| 487 | 12 | planner、POST_GAME、run、STOP、FORCE_START | planner、POST、GAME、run、STOP、FORCE、START |
| 488 | 15 | HEAD、maximum-time、continuation、state、start、timeout、repo、PREPARE、run | maximum、time、state、start、オフライン、run |
| 490 | 3 | run、rosbag | run |
| 492 | 6 | image、digest、tmpfs | image、digest、ソフト |
| 493 | 18 | messages、Yellow、Robot、kick×2、dribble×2、power×2 | Yellow、Robot、フレーム、kick×2、dribble×2、power×2 |
| 494 | 10 | PREPARE、Blue×2、artifact、MATCH、run | Blue×2、MATCH、run |
| 495 | 5 | run、Yellow、command | run、Yellow |
| 497 | 13 | Yellow、robot×2、command、drop、Vision、coast-to-stop | Yellow、robot×2、Vision、coast、stop |
| 498 | 21 | PREPARE_KICKOFF_YELLOW、Vision、setup、Yellow、command、teleport、race、drop×2、Blue、ball、movement | KICKOFF、YELLOW、Vision、setup、Yellow、teleport、race、Blue、ball |
| 499 | 35 | log、drop×2、Blue×3、PrepareState、InterceptState、loop、warning、command、sequence、artifact、timeout、ball、off-center、own-half、violation、planner、run | log、Blue×3、loop、warning、sequence、ball、off、center、own、half、violation、planner、run |
| 502 | 1 | — | タイムアウト |
| 506 | 2 | — | MATCH、セッション |
| 529 | 1 | — | スキル |

</details>

<details>
<summary>作業台帳：36件（英字11、形態素25）</summary>

| 行 | 件数 | 英字検査 | 形態素検査 |
| ---: | ---: | --- | --- |
| 21 | 7 | provider、relay | コード、ゲート、provider、relay、レビュアー |
| 23 | 1 | Proto | — |
| 234 | 5 | match | MATCH×3、match |
| 248 | 2 | full-stack | stack |
| 286 | 2 | Issue | Issue |
| 628 | 1 | — | タイムアウト |
| 632 | 6 | packet-flow、Proto | MATCH、ジョブ、packet、ゲート |
| 634 | 2 | — | モデル、コンテナー |
| 636 | 2 | — | キックオフ、ランナー |
| 638 | 7 | platform、descriptor、RepoDigest | platform、descriptor、タグ、ゲート |
| 665 | 1 | — | ソース |

</details>

## 再検査の手順

各版で5文書を1文書ずつ検査した。Yomiyasu は [CodexSkill の固定版](https://github.com/ssaattww/CodexSkill/blob/5b102a5cbfa54ae6abe8eaf92fe226ab6a4e60d6/scripts/cloud-yomiyasu.sh) と同じ4ファイルの SHA-256 を照合した。許可語検査は各版の検査器、辞書、対象一覧と [指定された依存関係](https://github.com/ibis-ssl/Duck/blob/647e3e7407688707822ac74c115d04580213e6d5/tools/lint/requirements.txt) を使用した。

```powershell
$doc = 'README.md'
python -I -S -B "$yomiyasu/scripts/yomiyasu_lint.py" $doc --json --strict
python -B tools/lint/scripts/check-markdown-whitelist-sudachi.py --files $doc --list-unknown
node tools/lint/scripts/run-markdown-targets.js text --files README.md
node tools/lint/scripts/run-markdown-targets.js spell --files README.md
```

`$yomiyasu` は固定版を展開した場所、`python` は指定の依存関係を導入済みの実行環境。工程台帳は標準エラーに最初の200件しか出ないため、件数は `--list-unknown` の4列目を合計した。行番号は検査器を変更せず、デバッガで表示件数を制限する直前の `violations` を読み取った。先頭200件の順番と、全471分類の集計が通常実行と一致した。

ルート README の textlint は修正前後とも終了値0。CSpell は両方とも59行の YAML 1件で終了値1。コマンド6ブロック、インラインコード15か所、リンク18件、見出し8件は修正前後で一致した。起動操作や試合は実行していない。
