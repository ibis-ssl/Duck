# Windows 標準試走の Crane 録画切り替え

[通常尺試走の課題 #206](https://github.com/ibis-ssl/Duck/issues/206) の容量対策です。前回は Duck の録画とは別に Crane が約13.3 GBのROSバッグを書き、後半途中に共有ディスクの安全基準で試走を止めました。

## 確認条件

- Windows 標準試走のときだけ、Crane の別録画を既定で無効にし、設定で有効に戻せる。
- Duck の試合ログ録画は既定どおり。Windows 診断、他の起動経路、Crane 単独起動は変更しない。
- AppHost が設定の既定値、明示値、不正値を区別し、生成する Crane の起動指令を確認する。
- 実試走を行うまでは、通常尺の完走も容量対策の実測も未確認とする。

## 実装と検証

- AppHost は `Testing:WindowsMatch:CraneRecordingEnabled` を読み、Windows 標準試走の Crane にだけ `record:=false` または `record:=true` を渡します。配布 YAML も、項目のない旧 YAML も、既定は無効です。起動時の環境変数 `Testing__WindowsMatch__CraneRecordingEnabled=true` で上書きできます。
- FA780 の .NET SDK 10.0.405 で、Docker を起動せず、変更前の設定・資源登録34件と、変更後の設定・資源登録・Windows MCAP 53件がすべて成功しました。既定、明示の有効・無効、不正な値、別の起動経路に録画引数が漏れないことを検証しました。
- 実際の Crane コンテナ内の録画有無、空き容量の推移、通常尺の完走は未確認です。Crane 本体、配布イメージ、Duck の記録処理は変更していません。
