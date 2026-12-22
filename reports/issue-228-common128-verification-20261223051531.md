# 課題 #228：Windows 標準試合の共通フィードバックを購読方式に合わせる

[下書き PR #382](https://github.com/ibis-ssl/Duck/pull/382) で、明示した `--feedback-profile common128` だけを更新する。通常の試合は従来の `legacy` のまま。ここで確認したのは起動構成と起動前の拒否であり、Windows で試合が成立したことではない。

## 何を切り替えたか

公開 PR の先端は `3cb5fa40c84e0e144152b6ed15e071c74a138197`。Duck main `6d03ccc03a9a5160a70171686d29e935f7c91eec` を取り込み、実装 `bee10440`、通常レビュー対応 `5869d44eaf9606d5b85b82fcec9820ac0b4df692` を検証した。

旧 common128 の CM4 `cb33ccca` と Crane `70e45a6c` に対する Linux 試験3件は新しい組の結果に数えない。[Crane 公式の固定構成](https://github.com/ibis-ssl/crane/blob/20ea45aa/docker/scenario/docker-compose.yaml#L35-L58)に合わせて Simulator は `c7a7f7d` のまま、CM4 を `5bd75c01`、Crane を `match-20ea45aa…` にした。[公式 CI の試合ジョブ](https://github.com/ibis-ssl/crane/actions/runs/50729167945/job/156545388581)で取得された3タグと、レジストリ上の [Linux/amd64 の配布物](evidence/issue-228-common128/images.json)を突き合わせた。Crane の公式 CI は Duck の試合検証ではない。

| 対象 | 確認した契約 | 根拠 |
| --- | --- | --- |
| 帰還 | Simulator → CM4 は `50100 + ID`。Crane は `50900 + ID` のソケットから CM4 の `12360 + ID` に購読を送り、同じソケットに128バイトの応答が返る。共有名前空間内で完結する。 | [設計と固定ポート](../Testing/duck-development-udp-design.md)、[Crane 受信実装](https://github.com/ibis-ssl/crane/blob/20ea45aa/crane_robot_receiver/src/robot_receiver_node.cpp)、[CM4 購読実装](https://github.com/ibis-ssl/Orion_CM4/blob/5bd75c01a3bdb1aeacdf6a7e76524c623d841ba6/cm4/bridge/cm4_sim.cpp) |
| 構成 | `common128` は対応する3イメージ、機体別の指令、Duck 専用追跡ポートを選ぶ。旧 CM4 の `--in-port` と `--feedback-relay-port-base` を渡さない。 | [資源設計](../Tracker/Design/Testing/aspire-apphost-resources.md)、[ランチャー試験](../Tracker/Tracker.Tests/SimulationLauncherTests.cs)、[資源モデル試験](../Tracker/Tracker.Tests/BaseSimulationResourceRegistrationTests.cs) |
| 入力の競合 | `Testing:Simulator:IbisPort` が共有する Linux 側の固定 UDP に重なる場合だけ、資源起動前に止まる。Windows 側だけの転送や TCP は別扱い。外部プロセスなどによる占有の検出ではない。 | [固定 UDP 集合と全ポートの境界試験](../Tracker/Tracker.Tests/AppHostApplicationModelTests.cs)、[AppHost の実行結果](evidence/issue-228-common128/checks.txt) |

## 通常レビューと修正確認

通常担当は `bee10440` に対して必須1件 **NR-228-01（中）** を指摘した。予約済みの `12350`（CM4設定）、`39111`（Linux転送）、`11012`（録画）、`50401`（Crane駆動状態）を入力にしても AppHost が Docker 確認まで進んだ。既定の `12346` は通り、`50911` は意図どおり拒否された。

`5869d44` で共通形式の判定を一か所に集め、録画と転送などは資源生成と同じ値を参照するようにした。機体別ポートは CM4 の担当 ID 0～10 と Crane の受信 ID 0～11 を区別した。同じ通常担当が焦点試験70件と AppHost 起動9条件を再確認した。4件とも Docker 確認の前に拒否され、既定・隣接する空き番号・従来形式が通ることも確認できた。通常レビューの必須残件は0件。

## 検証範囲と残件

クラウド Linux、.NET SDK 10.0.401 で製品の AppHost をビルドし、次のフィルターに該当する試験だけを含む軽量構成で検証した。実装担当70件、通常担当70件はいずれも失敗・スキップ0件で、同じ試験の再確認である。

```sh
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj \
  --filter 'FullyQualifiedName~Common128Rejects|FullyQualifiedName~SimulationLauncherTests|FullyQualifiedName~BaseRegistrationUsesDcp'
```

実装担当は製品 AppHost を17条件で直接起動した。Docker 実行ファイルを `/bin/false` に置き換え、重複10条件はその呼び出し前に停止、それ以外の7条件はポート検査を通り Docker の識別で停止した。[実行結果と両担当の試験集計](evidence/issue-228-common128/checks.txt)を参照。Docker を実行した結果でも UDP の実通信を観測した結果でもない。

Duck の全試験、候補に対する公開 CI、Windows Docker Desktop の実試合は未実施。Windows の標準試合では、固定した3イメージを一緒に起動し、同じ機体 ID の指令、CM4 の受理、Crane の購読ソケットへの返信、生ビジョン上の動きを一試合で照合する。実機ロボットの試験と外部レコーダーの変更は対象外。

## 追加検証：共通形式の Simulator 入力に 12345 を使う場合

公開版 `e8365876` は、共通形式でも従来の CM4 指令用 `12345` を予約し、実際には使える設定を拒否した（指摘 IF-382-01、中）。固定した共通形式の CM4 は `12400 + ID` で機体指令を受け、`12345` は使わない。修正後はその番号を従来のホストネットワークだけで予約する。既定値 `12346` と `legacy` の検査は変更していない。

共通形式の期待集合を従来構成から独立させた全ポート試験は、製品修正前に1件失敗、修正後は既存の対象試験と合わせて71件すべて成功した。製品 AppHost の8条件では `common128:12345`、`common128:12346`、`legacy:12345` がポート検査を通り、`common128:12400` と NR-228-01 の4例はすべて Docker 確認の前に拒否された。[追加検証の結果](evidence/issue-228-common128/checks.txt)は実装担当の観測で、レビューの合否や Windows での実通信を示すものではない。
