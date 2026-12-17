# DebugHost の録画設定を単一の MCAP から復元する

## 目的・概要

`CaptureOn` で記録したファイルを別の場所に移しても、録画時の設定と記録を一緒に確認できるようにする。復元先は再生中の記録だけとし、稼働中のトラッカーの設定は変更しない。

対象は [DebugHost の記録と再生](../../Tracker.DebugHost/README.md) であり、RuntimeHost の試合録画は対象外とする。
