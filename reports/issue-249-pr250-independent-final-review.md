# 設定合成ライブラリの独立最終レビュー

**合格。未解消の必須修正は 0 件です。** この判定は [Duck #249](https://github.com/ibis-ssl/Duck/issues/249) の [Draft PR #250](https://github.com/ibis-ssl/Duck/pull/250) で、次の実装コミットだけを対象とします。

- reviewed_implementation_head: `1012f55414cd0e8db6d1a789e8141514fbcf9042`
- 対象ブランチ: `issue-249-yaml-composition`（取り込み先 `main`）
- 独立担当: 実装・通常レビューと別の独立担当（GPT-6.3 Astra）。初回と修正確認は同一担当です。

## 判定の経緯

[初回の実装](https://github.com/ibis-ssl/Duck/tree/69582f97237e516908bef1527c506dbd3fc9323b) では、実ファイルの読み込み、型付き引数、条件なしの相対取り込み、採用値と出典、失敗時に構成を返さない契約について、必須修正が 1 件ありました。通常レビューの必須修正は解消済みです。

**IF-249-01（重大度：中、必須修正、解消済み）**
大文字小文字を区別しない辞書で `port=8001` だけを渡すと、別の引数 `Port` にも同じ値が入りました。未指定の必須引数がある場合まで合成に成功していました。

[修正差分](https://github.com/ibis-ssl/Duck/compare/69582f97237e516908bef1527c506dbd3fc9323b...1012f55414cd0e8db6d1a789e8141514fbcf9042) では、`YamlConfigurationComposer.BindArguments` が入力辞書の実際のキーと値を列挙し、`StringComparer.Ordinal` で照合します。同じ独立担当がこの指摘に限定して修正と証拠を確認し、重大度の変更なしで解消と判定しました。全範囲の再レビューではありません。

| 実 YAML での条件 | 修正後の実測結果 |
| --- | --- |
| `port` と `Port` を宣言し、後者に既定値 9000 を指定 | それぞれ 8001、9000 |
| 後者を必須にして未指定 | `InvalidArgument`、`Configuration` は `null` |

## 証拠と確認範囲

- **実装担当の実測**：[試験記録](https://github.com/ibis-ssl/Duck/blob/1012f55414cd0e8db6d1a789e8141514fbcf9042/reports/issue-249-configuration-composition-implementation-20261214.md) と [実ファイルを使う試験](https://github.com/ibis-ssl/Duck/blob/1012f55414cd0e8db6d1a789e8141514fbcf9042/Testing/Configuration.Composition.Tests/YamlConfigurationComposerTests.cs)。Linux、SDK 10.0.401 で修正前に 2 件の失敗を再現し、修正後の `dotnet test Testing/Configuration.Composition.Tests -c Release --no-restore` は 23 件すべて合格。独立担当自身は再実行していません。
- **同じ実装コミットの自動 CI**：[実行 49129232992](https://github.com/ibis-ssl/Duck/actions/runs/49129232992) の [test](https://github.com/ibis-ssl/Duck/actions/runs/49129232992/job/151128133860) は成功。[ASPIRE-NET-002](https://github.com/ibis-ssl/Duck/actions/runs/49129232992/job/151128135803) と [ASPIRE full-stack](https://github.com/ibis-ssl/Duck/actions/runs/49129232992/job/151129272051) はスキップです。上の 23 件とは別の証拠です。
- **対象外・制約**：Windows と実ホストでの動作、ハードリンクや Windows 固有の別名の同一性は保証しません。CEL による条件評価、Duck への起動接続、配布は本判定に含めません。初版は `when` を明示的に拒否します。

## 記録の扱い

この文書は判定を保存する管理用の記録（`report_attestation_commit`）であり、マージの承認ではありません。予約 `duck-249-pr250-independent-final-20261214`（所有者 `review-enforcer`）に従い、上記実装を第一親とする 1 コミットで `reports/issue-249-pr250-independent-final-review.md` だけを追加します。管理用コミット自体を実装の審査対象とはしません。管理用 SHA は作成後にリポジトリ外の引き継ぎに記録します。

以後のコミット追加でこの完了判定は無効になります。再び完了とするには、通常の修正検証と、同じ独立担当による指摘・CI 差分に限った再確認が必要です。
