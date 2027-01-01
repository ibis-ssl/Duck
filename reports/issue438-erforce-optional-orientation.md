# Issue #438 機体の任意方位を元実装に合わせる

## 仕様

比較基準：Duck `02fbed254caa93eb804959d29d87dc501fc2bc9d`、固定ER-Force `9814d05763a426f24e5bb134ad7ae2607c64b71e`。親課題は [#413](https://github.com/ibis-ssl/Duck/issues/413)。

Visionの機体番号と方位は、[固定元の通信仕様](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/protobuf/ssl_detection.proto#L12-L20)および[公式Vision通信仕様](https://github.com/RoboCup-SSL/ssl-vision/blob/master/src/shared/proto/messages_robocup_ssl_detection.proto)で任意項目である。固定元は[機体番号の欠落を除外](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/tracker.cpp#L570-L572)し、[方位の取得関数](https://github.com/robotics-erlangen/framework/blob/9814d05763a426f24e5bb134ad7ae2607c64b71e/src/amun/processor/tracking/robotfilter.cpp#L45-L56)の既定0 radを観測値として使う。Duckは方位が省略された有効な検出も除外していた。

今回、機体観測入口の方位有無判定1条件を外す。機体番号・必須位置の判定、非有限値の分離、時計、配信方式、外部通信形式、設定はそのまま維持する。内部の無効機体数は、方位だけを省略した有効観測を除外数に含めない。これにより、従来除外されていた機体が公式出力の候補になり得る。詳細は[追跡仕様](../Tracker/Design/Core/Details/tracker-architecture-estimation.md#機体の受信順と候補時刻現行製品)に記載する。

## 同一入力の比較

単一カメラ、青8番、位置(1000,250) mm、10 ms間隔の8回の合成観測を各条件でprotobufに直列化し、同じ原バイト列（48個）を使った。固定元は固定protobuf定義とlibprotobuf 3.21.12から生成した読取側、固定版の機体番号による分離および観測値生成関数を実行した。固定元全体の世界照会ではなく、原版の入口と観測値だけを照合する。Duck変更前は固定機体追跡ソースの局所実行、変更後は実Release Core DLLによる同一バイト列の再入力である。

| 条件 | 固定元の受理／8 | 変更前の受理／公開機体行 | 変更後の受理／公開機体行 | 変更後の無効検出数 |
| --- | ---: | ---: | ---: | ---: |
| 方位 0.3 rad | 8 | 8 / 8 | 8 / 8 | 0 |
| 明示 0 rad | 8 | 8 / 8 | 8 / 8 | 0 |
| 方位のみ省略 | 8 | 0 / 0 | 8 / 8 | 0 |
| 番号のみ省略 | 0 | 0 / 0 | 0 / 0 | 8 |
| 番号・方位とも省略 | 0 | 0 / 0 | 0 / 0 | 8 |
| 方位 NaN | 未計測 | 0 / 0 | 0 / 0 | 8 |

省略時の固定元観測方位は明示0と同じ0 radである。変更後のDuckでは両条件の最終候補の位置(-0.25,1) m、速度(0,0) m/s、方位4.371139×10⁻⁸ rad、角速度2.9946795×10⁻¹¹ rad/s、観測数8が一致した。方位が厳密な0でないのは既存の単精度角度変換による丸めである。

新規契約試験は8周期の移動する機体を製品の選択世界へ入れる。各周期の受理数・無効数・必須項目棄却・観測時機体と世界公開機体、位置・速度・方位・角速度、公式出力を確認する。方位省略と明示0の公式パケットは8/8の全バイトが一致する。窓内の差は変更前に最大1台/周期（8/8周期）、変更後は0台/周期である。

## 実RuntimeHost

Linuxクラウドで実Release RuntimeHostを子プロセスとして起動し、ループバックのみに隔離した。Geometry 1件、Vision 8件（方位省略の青8番、番号欠落機、方位NaNの青9番を同梱）を実UDPで送信した。

| 確認 | 結果 |
| --- | ---: |
| 入力と完成MCAPの原データ・順序・バイト一致 | 9 / 9 |
| 周期数（待機／送信） | 39（30 / 9） |
| 受信UDPとMCAP送信記録のバイト一致 | 9 / 9 |
| 青8番のみを持つ出力 | 9 / 9 |
| 番号欠落・NaN機体の公開数 | 0 |
| HTTP診断 | 200 |
| 配信失敗／入力拒否／リセット／キュー廃棄 | 0 / 0 / 0 / 0 |
| 正常停止の終了値 | 0 |

完成した合成MCAPのSHA-256は `2c63e2737d0d179c02dcd6f1bd1edbe194c4d4bd833a2dba16940221386f8550`。認証されていない合成送信元のため、厳格な受信準備完了の条件は未成立。試験終了までの実時間によって配信回数は変動し得るため、UDPと同一試行のMCAPを照合した。

## 検証

- Linuxクラウド、.NET SDK 10.0.405。固定SSL Proto、Core、RuntimeHostをReleaseでビルドした（Core DLL SHA-256 `7b1a133cb872fae53fb23b8a11589cf39ec20f1d25a8d314ca3171189cdbebb8`、RuntimeHost DLL SHA-256 `9d69b59d297bf5e1a59afc40901b59944c05f09d08508c634b752b450433dd28`）。
- 実製品DLLとxUnit 2.9.3を参照した限定リフレクション実行で88/88成功（新規6条件、既存5試験クラス82条件）。既存クラスは原文を使用し、新規試験は既存試験と共通の補助関数ごと抜き出した。正式なテストホストの全関連試験とは区別する。限定コンパイルにはアセンブリ世代の互換警告がある。
- 正式な受入コマンドは次の通り。

```sh
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj -c Release --filter 'FullyQualifiedName~ErForce'
```

- 上記のローカル試行1回目はSslProtoのコンパイラ終了137。単一プロセスとGC上限をコマンド単位で指定してSslProtoの単独ビルドに成功した。正式試行2回目はDebugHostのコンパイラ終了137によりテストホスト起動前に終了1。ホストには観測時に利用可能メモリ約1.5 GiB、作業領域の空き約0.2 GiBしかなく、資源制約の可能性が高いが、終了137の直接の終了主体は未特定である。既存依存に関するNU1902/NU1903/NU1904警告（YamlDotNet、Aspire、MessagePack）とASPIRE010警告も記録した。依存・CI設定の変更は対象外とする。全関連試験は正式CIを条件として残す。
- 実試合の発生頻度、JOログ全体、固定元公式AutoRef全体、Windowsと実機、全スタックの検証は今回の合成検証の範囲外。物理的な正解や親Issue #413全体の完了を示す結果ではない。
