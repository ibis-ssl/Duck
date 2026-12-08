# Duck #128 FA780 診断基準（2026-12-08 UTC）

この基準は、短縮受入の子タスク `4106bc75-2c47-4e8c-840e-fc68a20f5c7d` に関する既存の4試行を記録する。明示 `legacy` は黄 ID 0–10 の全11台のフィードバックを両条件で受理した。黄 ID 3 の指令が同じ Simulator 機体に適用され、その指令で動いたことは、いずれの条件でも確認できていない。[Duck #128](https://github.com/ibis-ssl/Duck/issues/128) の正式受入は **短縮 0/3、通常尺 0/1**。青 AI と試合運用の AutoRef は未起動。TIGERs と ER-Force はパッシブなトラッカーとして起動した。

## 実行したソースと入力

Duck は `c529b5e607103ff5ad3dc2374e11017a7f6b1a5c`。これは [Duck PR #212](https://github.com/ibis-ssl/Duck/pull/212) の `6a67f5b50f9d1dc8973cea1291b0b2f8ae24a274` から派生した。差分は `Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs` の1ファイル。準備付き Windows 診断でのみ試験設定値 `legacy` を許し、Crane の既存 launch コマンドへ `feedback_format:=legacy` を追加する。値の指定なしでは Crane の既定 `common` が有効。標準 `--play-match` の固定検査に差分はない。

イメージ ID は FA780 の Docker の実参照（`linux/amd64`）。タグは各試行での参照名を示す。

| 役割 | 実参照 | Docker イメージ ID | ソースの照合 |
| --- | --- | --- | --- |
| Crane | `ghcr.io/ibis-ssl/crane:pr1601-0b1ba513-scenario` | `sha256:87902e01d5869e81ffe8a079d9a6a731aeabd28564877a6d3eaede4e9f7b6441` | [PR #1601](https://github.com/ibis-ssl/crane/pull/1601) の `0b1ba513ff95c50bcc00f016b3182fba65330510`。改行変換を避けた `git archive` から既存 Dockerfile の `scenario` をローカルビルド |
| Simulator | `ghcr.io/ibis-ssl/framework-simulatorcli:latest` | `sha256:f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79` | OCI revision `a52b6bdecd97a277544dd6f275afbf4483781e12` |
| CM4 sim | `ghcr.io/ibis-ssl/orion-cm4-sim:latest` | `sha256:42fd7c96958333d71bb22f072979edf8d980ea0fd17514fd304324c6966179bc` | ソース SHA 未確定。旧構成の記録にある `d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a` と実イメージの対応は確認できていない |
| Game Controller | `robocupssl/ssl-game-controller:latest` | `sha256:8f2b3ec272240afdcaa96f35d8052e43472d5ade604517c74e467b1ffb1bfd73` | OCI revision なし |
| ビューア | `ghcr.io/ibis-ssl/ssl-vision-client:develop` | `sha256:dfb78244f7f5c10d258dec97fe637181768b378870c345c959f47ae3035a18ea` | OCI revision `29410e53f94c85f464c5e8c68cd54a5d9bf17493` |
| TIGERs パッシブトラッカー | `tigersmannheim/sumatra:latest` | `sha256:9ad3f65410f1c33b5b00400390dd3fb85c35ba6d76500fa68b4d51b4c3cd90c1` | OCI revision なし |
| ER-Force パッシブトラッカー | `roboticserlangen/autoref:2025.1.0` | `sha256:de4f06a9bcfad524b3bae2015f92bb3fc3a209295eb668a34d5a0b329616bf68` | OCI revision `da862ea353d877fbbb66dd73827543b78364dc6a` |

## 診断の起動条件

- Windows RuntimeHost と Docker Desktop で `dotnet run --file scripts/start-duck-simulation.cs -- --windows-match-diagnostic --prepare-missing --half-seconds 20` を実行した。GC は自動の通常キックオフ、前後半各20秒、休憩2秒、`prepare-timeout` 3秒。
- 診断のイメージ指定は `Testing__Simulator__ImageTag=latest`、`Testing__Cm4Sim__ImageTag=latest`、`Testing__GameController__ImageTag=latest`、`Testing__Crane__ImageTag=pr1601-0b1ba513-scenario`。`common` は `Testing__WindowsMatch__CraneFeedbackFormat` 未指定、`legacy` は同変数に `legacy` を設定した。
- Crane は黄チーム、`sim:=true`、`speak:=false`、`visibility_graph`。Simulator は `-g 2020B --realism None --ibis-port 12346 --ibis-team-color yellow --ibis-feedback-addr 127.0.0.1`。CM4 診断電文は入力 UDP 12345、Simulator 向け出力 UDP 12346。フィードバックは UDP `50100 + ID`。Duck 標準の診断 UDP 転送は各試行で同じ構成と .NET ランタイム基底 `sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3` を使った。
- 継続比較の手動 O 中継は、試行 O `local-20261206T212232Z-1b29f763a473491991644f89412f0d0c`（Duck `a28b2cbe9b5d79427f27ab8cd765179fe4a74d46`）の `trial-o-yellow-relay.pl` をそのまま再利用。ファイル SHA-256 は `3359c1a8b81f56b584f3da6346e43dd8438904696ef5cc279085aa4fda89321a`。一時コンテナが CM4 とネットワーク名前空間を共有し、127.0.0.1 の UDP `12400 + ID`（0–10）から受けた65バイトを 127.0.0.1:12345 へ転送する。中継は宛先機体 ID を付与せず、ペイロードを変更しない。中継ありの2試行は、上記 Crane 候補イメージ内の Perl 5.38.2（実行ファイル SHA-256 `3c035de4fbf090969421d4d5d5ec06ad939e342e79351e4f817906ff7e7e8dc8`）を使用した。試行 O の青 AI や AutoRef は今回の構成に含まれない。

## 観測結果

| 中継と受信形式 | フィードバックと試合時計 | 黄 ID 3 の指令経路 |
| --- | --- | --- |
| なし / 既定 `common` | ID 5 で有効11、CRC拒否3,133、サイズ拒否0。GC は `RUNNING` に入ったが、Duck は `start_timeout` でプレイ中の時計進行を確認できなかった | 12403 に1,880件。12345 に65バイトの入力0件。Simulator 向け12346の32,673フレームで ID 3 の有効スロット0件 |
| なし / 明示 `legacy` | ID 0–10 で各3,512件受理、拒否0。`RUNNING` 中に16.985秒 → 5.687秒 | 12403 に2,181件。12345 に65バイトの入力0件。Simulator 向け12346の35,136フレームで ID 3 の有効スロット0件。座標の変化は観測したが、送信した指令との対応は未確認 |
| 手動 O / 既定 `common` | ID 3 の `available_feedback=false` を観測。`RUNNING` 中の時計は16.993秒 → 11.354秒 | 12403 に2,380件、うち2,378件に対応する65バイトの電文を12345で観測。補足サンプルの Simulator 側 ID 3 スロットで、照合可能な指令値が ID 3 宛の送信と一致したのは0件、他の宛先 ID との一致は3,727件。CM4 の ID 3 制御ログと座標の変化を観測。ID 3 宛指令との対応は未確認 |
| 手動 O / 明示 `legacy` | ID 0–10 で各3,474件受理、拒否0。`RUNNING` 中に16.980秒 → 2.370秒 | 12403 に2,218件、対応する65バイトの電文を12345で2,218件観測。補足サンプルの Simulator 側 ID 3 スロットで、照合可能な指令値が ID 3 宛の送信と一致したのは1件、他の宛先 ID との一致は4,029件。同一 ID への安定した適用と、その指令による移動は未確認 |

中継ありの補足照合は、Simulator 向け電文に残る指令値を使った約12秒間の観測で、起動直後の時計観測とは別の区間。UDP 入力ポートでの捕捉、CM4 の制御出力、座標の変化はそれぞれ観測した。これらを同一指令の到達から実動まで連結した証拠は得られていない。

| 条件 | 起動記録の試行 ID | ローカル記録 |
| --- | --- | --- |
| なし / `common` | `local-20261208T040236Z-35e1d173a3d6491d9421355cb7d4c6fb` | AppHost、GC 状態、`windows-match-result.json` の `runningImages` と `start_timeout` |
| なし / `legacy` | `local-20261208T040401Z-0cf40ead69c4446f9810e52c2eaa18fc` | AppHost のプレイ確認、GC 状態、フィードバック集計と UDP 観測 |
| 手動 O / `common` | `local-20261208T040727Z-0cd560249b2641fbb5b38e3540fc714c` | AppHost のプレイ確認、GC 状態、UDP 観測と補足照合 |
| 手動 O / `legacy` | `local-20261208T040954Z-583f0e755523496b9e7bf378867e3587` | AppHost のプレイ確認、GC 状態、フィードバック集計、UDP 観測と補足照合 |

各試行の `startup-mode-*.txt` に同じ Duck SHA と Windows 診断モードが残る。準備記録は同じ入力参照を示し、起動時の Docker 確認で実イメージ ID を照合した。中継なしの `common` 以外は観測後に診断を停止したため、最終結果 JSON は生成されなかった。試行専用のリソースは片付け済み。生ログはこのブランチに含めていない。

残る確認は、同一の黄 ID の指令を Crane 送信、CM4 受信、Simulator 適用、移動まで結び付けることと、青 AI・AutoRef を含む正式経路で規定の試合を完走すること。
