# Duck #179 / PR #212 IFR-01・IFR-04 実装修正・検証記録

## 対象

- 公開ブランチ: `review/issue-128-fixed-input-integration`
- 公開技術親: `3c5f6ae0a84f375b35fc7a0cebd64abd1f8106b1`
- 技術候補: `880481cbbd617374254c01815f7f3f872881b0f9`
- 範囲: 独立レビュー必須指摘 IFR-01 と IFR-04 の修正のみ。
- 未公開だった通常記録コミット `1d5510d5ec6a9a1ecc89c2259ddd0e232e17619d` はこの候補に含めていない。

## 修正

- IFR-01: 標準試合の承認表示、事前照合、承認後の照合、実 pull が共通の `SelectReference` を使用する。ユーザーに表示する参照が `PlatformReference` の場合、実際の Docker pull 引数も同一文字列であることを回帰テストで確認する。以前の固定 `PinnedReference` 表示を前提としていた既存テストも、選択された実参照を確認するよう更新した。
- IFR-04: 配布定義検査は標準 DCP の Simulator と Game Controller の digest pin が `if (options.MatchMode)` によって選択されることを照合する。各分岐を単独で `if (!options.MatchMode)` に反転する負例を追加した。共有 `CraneTag` の固定値と通常 base の設定式の検査を復元したため、`CraneTag` を `latest` に変更する負例は拒否される。標準試合で選ぶ `scenario-develop` とは区別し、診断用タグの検査に標準試合の判定を混ぜない。
- 設計書で Windows 診断用の固定5参照と標準試合の実登録・ビルド基底イメージ一覧を区別した。
- タグ、digest、lock、CI 定義、画像、実行時間は変更していない。

## ローカル検証

- `python3 scripts/tests/test-linux-distribution-definitions.py`: 48 passed。
- `python3 -m unittest discover -s scripts/tests -p 'test_*.py' -v`: 101 passed。
- `.NET` の `FixedInputPreparationTests` クラス: 71 passed、0 failed、0 skipped。追加した表示と pull の一致テストを含む。
- `git diff --check`: 成功。
- SDK: .NET 10.0.401。欠けていた2つの宣言済み SSL protocol submodule を記録済み SHA `9b0765fe7a07a55124f6ee957d4559348462d227` と `1e719a8d410cc84847ec69104da44fed13738291` で初期化してから .NET テストを実行した。submodule の記録値は変更していない。
- .NET restore/build は既存依存パッケージの vulnerability advisory と既存コード警告を出したが、焦点テストは成功した。

自動 PR CI、手動 CI、Windows 実機、Docker Desktop、FA780、試合実行はこの確認では行っていない。通常レビューの再判定と独立レビューは未実施。
