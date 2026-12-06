# Duck #128 / Draft PR #212 通常レビュー引継ぎ

2026年12月6日の通常レビューは**合格、必須指摘0件**。対象は `review/issue128-windows-match-unified` の `3ee2eb1baa5f454925d9e86926da40441d09baf5`、親は `9f911f2c738481d4a8d1f6d900eafccdea97b9f5`。この記録の技術判定は上記の対象コミットに適用する。 [対象コミット](https://github.com/ibis-ssl/Duck/commit/3ee2eb1baa5f454925d9e86926da40441d09baf5) [Draft PR #212](https://github.com/ibis-ssl/Duck/pull/212)

## 確認した範囲

- 引数なしと `--host-runtime` は Windows の `base`、`--play-match` は Windows ホストの通常試合を選ぶ。Docker 内の標準試合は `--play-docker-match`、Windows の診断は `--windows-match-diagnostic` で明示する。 [起動手順](https://github.com/ibis-ssl/Duck/blob/3ee2eb1baa5f454925d9e86926da40441d09baf5/Testing/README.md#L118-L157)
- Docker 試合と `--windows-match-diagnostic --prepare-missing` は、不足時に固定 Proto と固定イメージの取得計画を表示し、対話端末での `OK` 後に再照合する。イメージは取得先と固定参照を取得直前に確認し、取得後に照合する。検証済みの CM4 補助がない場合にだけビルダーを計画へ加える。 [準備の呼び出し](https://github.com/ibis-ssl/Duck/blob/3ee2eb1baa5f454925d9e86926da40441d09baf5/scripts/start-duck-simulation.cs#L89-L129) [取得の照合](https://github.com/ibis-ssl/Duck/blob/3ee2eb1baa5f454925d9e86926da40441d09baf5/scripts/start-duck-simulation.cs#L3160-L3246)
- 未初期化の固定 Proto が事前の作業ツリー検査で拒否される回帰は解消した。実際の Git 作業コピーで、拒否時は取得ゼロ、承認時はローカルの固定オブジェクトから Proto 2件を補完し、同じ HEAD でクリーンになることを確認した。無関係なファイルの削除・変更、固定 gitlink の変更・ステージ済み削除は拒否された。補完後はビルド前に HEAD とクリーン状態を再確認する。 [起動前の検査](https://github.com/ibis-ssl/Duck/blob/3ee2eb1baa5f454925d9e86926da40441d09baf5/scripts/start-duck-simulation.cs#L64-L77) [補完後の検査](https://github.com/ibis-ssl/Duck/blob/3ee2eb1baa5f454925d9e86926da40441d09baf5/scripts/start-duck-simulation.cs#L140-L146) [回帰テスト](https://github.com/ibis-ssl/Duck/blob/3ee2eb1baa5f454925d9e86926da40441d09baf5/Tracker/Tracker.Tests/FixedInputPreparationTests.cs#L31-L117)

## テストと受入状況

- 対象148件すべて成功、失敗・スキップ0件。内訳は `FixedInputPreparationTests` 95件、`SimulationLauncherTests` 24件、`WindowsDevelopmentMatchTests` 29件。
- `LauncherProcessContractTests` を含む追加実行は229件中228件成功、1件失敗。`LogWriteFailureTerminatesTheChildAndDescendant` は、統合前の Windows 側コミット `e2358d44ddc93feff850f281f7b20c074dc99b3f` でも同じ Linux 環境で実行し、子プロセスの終了を確認する同じアサーションで失敗した。 [統合前のコミット](https://github.com/ibis-ssl/Duck/commit/e2358d44ddc93feff850f281f7b20c074dc99b3f) [契約テスト](https://github.com/ibis-ssl/Duck/blob/3ee2eb1baa5f454925d9e86926da40441d09baf5/Tracker/Tracker.Tests/LauncherProcessContractTests.cs#L1741-L1794)
- 対象 SHA に一致する GitHub Actions の実行は確認できていない。FA780 と実 Docker での起動・通信・完走・片付けは未確認。正式受入は短縮 0/3、通常尺 0/1。Windows 診断と Docker 内試合は正式受入の回数に含めない。 [Issue #128 の受入条件](https://github.com/ibis-ssl/Duck/issues/128)
