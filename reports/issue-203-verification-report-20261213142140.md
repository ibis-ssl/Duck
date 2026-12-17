# Duck #203 / PR #246 — 通常レビュー検証・修正報告

## 対象と報告範囲

- repository: `ibis-ssl/Duck`
- PR: [#246](https://github.com/ibis-ssl/Duck/pull/246)、open / draft、base `main`
- verification target: `fdec061af011e960959c6f7111c5087dcde550ef`
- base SHA: `def7de8f52033ca2ec6df087feec2950b0269ccc`
- branch: `codex/issue-203-official-placement-only`
- 対象変更: `Testing/Duck.Testing.AppHost/WindowsDevelopmentMatch.cs`、`Testing/Duck.Testing.RefereeDriver/RefereeDriver.cs`、`Testing/Duck.Testing.RefereeDriver/RefereeDriverNetworkAdapters.cs`、`Tracker/Tracker.Tests/WindowsOfficialPlacementHandoffTests.cs`
- 報告モード: verification / fix report。独立最終レビュー報告ではない。

この報告は公開PRと既存ログの読み戻しから作成した。指示に従い試験を再実行していない。公開HEADはローカルチェックアウトでも `fdec061` と一致し、報告作成前の作業木はcleanだった。現在の唯一のリポジトリ差分はこの報告ファイルで、実装コミット、push、PR更新は行わない。

## 通常レビューの指摘と処置

PR #246 の[修正版確認コメント](https://github.com/ibis-ssl/Duck/pull/246#issuecomment-7669080544)とユーザーの訂正によれば、通常再レビューで製品指摘3件の解消が確認された。正当な失敗後の担当交代だけを一度許可し、通常配置は同じアウトIDで重複送信を抑止する。元の配置観測、失敗の種類と順序、同一GC・試合・目標、最新UDP/APIの配置担当とDIRECT再開先を再確認する。#247の固定送信先経路は維持されている。

GitHubの読み取りではPRは引き続きdraftで、正式なreview submissionとinline review threadは取得されなかった。したがって、3件の解消は通常レビュー確認コメント／ユーザー報告に帰属させ、独立最終レビューの完了とは扱わない。

## 試験結果の区別

| 検証群 | 結果 | 解釈・出典 |
|---|---:|---|
| 当初の反例入力30件 | 26/30 | 残る4件の試験入力は、GC 3.20.3の担当交代後もDIRECT再開先を旧チームのままにしていた。GCの実遷移を再現していない入力として区別する。 |
| GC 3.20.3の実際の再開先に直した30件 | 30/30 | 同じ試験意図の入力を、交代後の再開先も切り替わるGC挙動に合わせた結果。 |
| 境界条件を含む追加群 | 38/38 | 修正済み30件に境界8件を加えた結果。上記2つの30件結果と重複集計しない。 |
| 常設の担当交代回帰 | 現行4/4、前版0/4 | PR確認コメントが報告する現行 `fdec061` と前版の比較。 |
| 通常レビュー担当が実行した既存関連テスト | 83件成功 | 通常レビュー由来の結果。実装時のローカル218件とは別の集計。 |
| 現行HEADの自動CI | 成功 | `.NET tests`, [run 49119786043](https://github.com/ibis-ssl/Duck/actions/runs/49119786043)。HEAD `fdec061` を指定した公開APIの読み取り結果も `completed / success`。この作業でCIは起動していない。 |

通常レビュー群の各件数は、[PR確認コメント](https://github.com/ibis-ssl/Duck/pull/246#issuecomment-7669080544)と現在のPR本文の読み戻しに基づく。元の30件、GC準拠30件、追加境界8件、常設回帰4件、通常レビュー既存83件を別々に記載した。

## 実装時の別ローカル検証

以下は通常レビュー担当の83件と別の実装時証拠であり、今回の報告作業では再実行していない。

- 関連するローカルテスト: 218/218通過。保存済みTRX: `Tracker/Tracker.Tests/TestResults/issue203-handoff-final-218.trx`。
- より広い追加群: 290件中289件通過、1件失敗。失敗は今回の変更対象外の `SimulatorBallPlacementFixtureTests.OfficialPlacementSupportsOnlyMatchedGcSelectedNeutralRestart(neutral)` で、fixture送信後の simulator identity 不一致を報告した。保存済みTRX: `Tracker/Tracker.Tests/TestResults/issue203-final-regressions.trx`。
- 同じneutral fixtureの個別群: 3/3通過。保存済みTRX: `Tracker/Tracker.Tests/TestResults/issue203-neutral-fixture-check.trx`。

この1件を消去・成功扱いにはしない。単独の3/3結果と区別して記録する。

## 現場受入の未確認事項

FA780はこの報告作業では操作していない。次の受入段階はすべて未確認である。

1. 補助配置指令後に球が指定点へ到達すること。
2. Game Controllerが公式配置成功と判定すること。
3. 審判時計が再開すること。
4. 通常尺の試合が完走すること。

したがって、現在の確認はコード回帰・通常レビュー・同版自動CIまでであり、現場受入完了やマージ判断を意味しない。PRはdraftのままで、独立最終レビューも未完了。

## 作業状態と禁止範囲

- このターンは試験を再実行せず、既存TRX、PR、コメント、自動CIの読み取りだけを行った。
- コード、main、CI設定、FA780、共有中継は操作していない。手動CI、push、mergeも行っていない。
- 本報告作成ではPR本文・コメントを更新していない。
- 永続先: ローカル報告ファイルと、ユーザー指定に基づく非公開ChatGPT Libraryコピー。
