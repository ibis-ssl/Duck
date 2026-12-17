# Windows 開発中継の送信失敗診断（#269）

対象：main `9b7e7d5` に対する実装 `47dca26`。旧 #215 の診断だけを移し、#211 の試合時間変更は含めていない。

## 変更

従来の重大ログでは、どの宛先への送信が失敗したか分からなかった。
Windows だけ、送信時のソケット例外に転送方向とその時点の宛先を付ける。
AppHost はエラー名・OS コードと元例外を同じ重大ログに残し、終了値 1 を維持する。
送信先の解決は各送信につき1回。再送・送信先変更・新しいログファイルはない。

## 検証

Windows、.NET SDK 10.0.405。次の10件は全件成功。

```sh
dotnet test Tracker/Tracker.Tests/Tracker.Tests.csproj --filter "FullyQualifiedName~DevelopmentUdpTransferTests|FullyQualifiedName~WindowsDevelopmentVisionRegistersMatchingReceiverAndSender|FullyQualifiedName~WindowsTransferBindFailureMarksAppHostFailed"
```

- 受信は実際の UDP を使い、送信だけにネットワーク到達不能を注入した。Vision の標準試合とマルチキャスト、Tracker の動的な公開ポートの3条件で、重大ログ・元例外・終了値・初回成功通知なしを確認した。
- 双方向の成功、通常取消、受信ポートの競合、Linux と同じ診断なしの中継で元例外が維持されることを確認した。
- 上記に `WindowsDevelopmentMatchTests` を加えた214件は213件成功。残る `LegacyControlOptionStaysSilentWhileEvidenceOptionWritesPlacementReceipt` は Windows で Linux 専用 CLI を実行したため、変更対象外の [Program.cs](../Testing/Duck.Testing.DevelopmentUdpTransfer/Program.cs#L7-L8) が開始時に拒否した。両呼び出しの `PlatformNotSupportedException` を確認した。

Linux コンテナ本体の実行、実障害の再現、試合完走はこのローカル検証には含めない。
