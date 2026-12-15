# RuntimeHost の練習領域と試合録画（#278）

[親課題 #27](https://github.com/ibis-ssl/Duck/issues/27) ／ [観測領域の仕様](../Tracker/Design/Core/Details/tracker-architecture-observation-region.md)

## 変更前に確認したこと

基点は `6a44de28cf28989f2f786c2d2aa90c924386fa9a`。#229 で追跡候補の絞り込みは導入済みだが、RuntimeHost の設定解決は矩形を渡さない。`RuntimeMatchRecordingSession` は常に `AreaSelection.Enabled=false` を書き、設定の読取側も全域以外を拒否する。

## 確認する範囲

- 起動時に矩形を指定すると内側の観測だけを追跡し、未設定時は全域を使う。不正な矩形は受け付けない。
- 他の設定を再読み込みしても、追跡と記録には起動時の領域を使う。
- 生成した MCAP だけを別のディレクトリへコピーし、領域外を含む元入力と実際の判断領域を読み返す。

DebugHost の起動、再生画面、再計算コマンドと AppHost は変更対象外。
