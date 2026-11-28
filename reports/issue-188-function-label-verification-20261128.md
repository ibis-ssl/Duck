# #188 本人指摘：図の実装関数名と対応表の整備・検証

## 対象

- Duck Issue #188 / Draft PR #194、ブランチ `docs/issue-188-runtimehost`。
- 開始時の PR HEAD：`283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f`。main：`6cfdd691dd2cd3bbd0a042caf4da173e473313a0`。開始時のローカル作業木はクリーン。既存ブランチの正常な早送りのみ実施。
- CodexSkill の取得済み main：`c0b9801abc69da1c86a2fb0e0d7fa53da70154d3`。現行 drawio-diagrams と設計書テンプレートを参照。
- 本人指摘：各図の各処理ブロックに実装関数名を書き、直下に同じ処理名・関数名・短い説明を表で併記する。実装定義にない関数を創作しない。
- 変更は設計書、3つの編集可能な SVG、およびこの新規検証記録のみ。コード、設定、製品の挙動、旧通常・独立レビュー報告は変更しない。旧レビュー結果をこの改訂の承認として利用しない。

## 更新内容

| 図 | ブロック数 | 実装関数と概念の扱い |
| --- | --- | --- |
| [全体](../Tracker/Design/RuntimeHost/runtime-host-overview.dio.svg) | 6 | Add、AddRuntimeHost、ProcessLatestPacket、ProcessPacket、CaptureRenderTickSnapshot。外部製品は外部実装 |
| [単体](../Tracker/Design/RuntimeHost/runtime-host-standalone.dio.svg) | 21 | 設定、受信、バッファ、周期、確定、生成・送信の関数を付記。起動失敗、出力なしは独立した関数ではなく分岐結果。別レーンは維持 |
| [開発](../Tracker/Design/RuntimeHost/runtime-host-development.dio.svg) | 7 | Windows の ExecuteTransferAsync、共通転送 ForwardAsync、RuntimeHost の ProcessDatagram・ProcessLatestPacket・Publish。外部送受信元は外部実装 |

[設計書](../Tracker/Design/RuntimeHost/runtime-host-plan.md) の各図直下に対応表を追加した。表は図と同じ処理名（改行の代わりに空白）と関数名を使い、定義行への固定コミットリンクと短い説明を持つ。対象コードは開始時の固定コミット `283530ab0da38f43cbc2e8d46bcd1a204ed0dc2f`。同名の RunAsync は型名も表記して受信側・周期側を区別した。設定の検証は ApplyOverrides 内の ValidateProfileArguments、Resolve 内の ResolveProfile、AddRuntimeHost の起動時検証登録を指す。処理名と実装関数名を混同しない。

代表的な定義は RuntimeVisionReceiverService.cs 155行の ProcessDatagram、RuntimeVisionPacketBuffer.cs 15行の StorePacket・36行の TryTakeLatestBatch、RuntimeHostOperationLoop.cs 30行の ProcessLatestPacket、TrackerCoordinator.Dispatch.cs 11行の DispatchResult、UdpTrackerPacketPublisher.cs 70行の Publish、UdpTransfer.cs 97行の ForwardAsync。すべての関数名は設計書の表から該当定義行へ遡れる。実装変更はない。

## 新しい改訂に対する検証

| 項目 | 結果 |
| --- | --- |
| 埋め込みモデルと SVG | content から mxfile を展開し、34ブロックのラベル、各モデルの ID・親・接続を確認。静的 SVG のテキスト列とモデルのラベル列が一致。矩形の位置・大きさ、接続元・接続先と経由点を静的 SVG の座標と照合し一致 |
| 単体の分岐 | 受信と周期の横断接続は buffer → check のみ。復号失敗後・保存後の受信復帰、未処理なし、確定なし、UDP 無効／有効の各接続が残る |
| 図直下の表 | モデルのブロック数と表の行数が 6／21／7、全34行一致。関数・外部実装・分岐結果のラベルは表と一致 |
| 固定コミットの実装定義 | 表の38件の定義リンク（22種類）を git show で展開。該当行に public/private/internal/protected の宣言と一致する関数名があることを確認 |
| 相対リンク | 20件の参照ファイルが存在 |
| 文書検査 | 対象設計書の textlint、cspell、許可一覧を再実行しすべて終了0。cspell 指摘0 |
| GitHub Markdown API | gfm による HTML は画像3枚、表12個を返した |
| 差分検査 | git diff --check 終了0 |

図は Inkscape で SVG から直接 PNG として原寸と幅360 pxを描画した。3図とも各出力の終了0。画像を目視し、日本語と実装関数名、矢印と分岐、文字切れ・重なりを確認した。長い関数名のため全体の配置を広げ、単体図の判定枠・最新状態更新枠・設定検証枠を広げた。

| 図 | 原寸 | 360 px幅 |
| --- | --- | --- |
| 全体 | 615×682 px | 360×399 px |
| 単体 | 660×1974 px | 360×1077 px |
| 開発 | 540×1095 px | 360×730 px |

Draw.io CLI のモデル再描画を各 SVG から別々に試行したが、未導入で終了127。Draw.io 本体での再描画、編集往復は未確認で、XML/静的描画の一致を編集往復成功とは扱わない。実ブラウザー、実機、製品・追加テスト、手動 CI は実施しない。検証記録は既存の文書検査対象外の reports/ に置く。設定・許可一覧は変更しない。

本改訂の技術 HEAD は保存コミット作成後に外部で返す。PR #194 と #188 の正式関連を維持し、旧証跡への変更は行わない。新 HEAD の通常・独立レビューと自動 CI の判定は後続工程で行う。

通常 push 後、設計・図のコミット `8eecd862249c9d525a4245355c5fc39dbd6af002` の GitHub blob HTML でも画像3枚・表12個を確認し、3図の raw データがローカルファイルと一致した。上記寸法は実際の PNG ヘッダーから取得した値。
