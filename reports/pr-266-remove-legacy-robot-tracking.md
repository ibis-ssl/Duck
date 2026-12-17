# ロボット追跡の一本化と旧録画の互換性（PR #266）

[ロボット追跡の仕様](../Tracker/Design/Core/Details/tracker-robot-comparison.md) · [録画の再生方法](../Tracker/Tracker.CaptureReplay/README.md#試合録画の通常再生と再計算)

## 何が変わるか

[削除前の main（710a094）](https://github.com/ibis-ssl/Duck/tree/710a0940c613f118db580115df12365f3b912df3) で RuntimeHost の既定だった ER-Force 方式を、Core 単独利用・DebugHost でも使う。
旧ロボット追跡のカメラ別状態、合成、近接判定、専用の角速度制限と実行分岐は削除した。復元にはこの変更を取り消す。製品内に旧実装は保存しない。

- **変更しないもの**：ER-Force 由来の追跡計算、ボール追跡、接触判定用の機体識別子、比較用の部分切り替え。対照計算は球の 1 軸処理を共有し、旧追跡エンジンではない。
- **旧データ**：方式欄のない録画と `Duck` を記録した録画は旧方式として識別する。保存した結果と設定はそのままに、再計算は拒否する。通常再生の整合性検査には形状情報のみを渡す。
- **設定と比較**：旧方式の指定はエラー。製品経路の比較は `--parts runtime --parameters sim`。旧 `--parts duck` は別の値に読み替えない。

## 削除前後の照合

| 確認 | 入力と判定 | 結果 |
|---|---|---|
| 実 RuntimeHost | [#264 の検証](pr-264-er-force-robot-comparison.md)で使った走行と交差の 2 系列を各 120 パケット、ループバックで受信 | 29 + 29 フレーム。削除前の ER 方式と全機体・球・撮影時刻が一致 |
| 本家との照合 | 青 0 の位置・速度・向き・角速度の 6 成分を既存の本家実行結果と照合 | 全 58 件で各成分の最大絶対差 0。指令値なし。実機や試合全体の性能を示す値ではない |
| 録画と送信 | 上記 2 系列で録画した採用入力から再計算し、保存フレームから通信形式を再生成 | 機体の再計算結果が一致。送信 58 件の内容と再生成したパケットが一致 |
| 旧 MCAP | 削除前の `Duck` 録画 2 本を通常再生し、同じファイルに再計算を指定 | 通常再生の出力は削除前とバイト一致。再計算だけを終了コード 2 で拒否 |
| 本家設定の単体比較 | `compare-robots` に `extracted.tsv` と `query57.tsv` をそれぞれ `--parts er --parameters native` で入力 | 18,019 行と 20,362 行の出力がそれぞれ削除前とバイト一致 |
| 製品設定の比較 | 配布 YAML の `sim` を解決し、製品比較列の全エンジン設定と照合 | 全項目一致。単眼の `brake` 12 件で、再生既定の 100 ms を適用した場合は 9 件目から 4 観測、修正後は配布設定の 10 ms で 3 件目から 10 観測を採用 |

## 自動テストと配布確認

.NET SDK 10.0.401、Release で下記 219 件が成功。方式欄の有無、重複検出、候補期限、比較表の全構成と単独実行の一致を含む。

```bash
dotnet test Tracker/Tracker.Tests -c Release -m:1 --filter 'FullyQualifiedName~TrackerEngine|FullyQualifiedName~Robot|FullyQualifiedName~RuntimeMatchRecording|FullyQualifiedName~CaptureReplay'
```

クラウドの全体試験には Docker 未導入、Unix ソケットやネットワーク情報の取得制限に起因する失敗がある。上の件数は全体試験の合格数ではない。
Release 以外の成果物を参照する子プロセス試験は RuntimeHost を Debug でもビルドしてから個別に成功した。

配布用の `prepare.sh` は入力一覧・固定ハッシュ 20 件を検証してソース書庫を生成した。`test-publish.sh` の模擬試験も成功。
実際の Docker イメージは PR の非発行検査（レジストリへの書き込みなし）で確認する。検査の対象パスに Core、MCAP、RuntimeHost の C# と配布 YAML を加えた。公開処理や権限は変更していない。
