# #249 実ファイルからの YAML 設定合成

## 対象

[PR #250](https://github.com/ibis-ssl/Duck/pull/250) の基点 `915c6e5` に、条件なしの取り込みと型付き引数を実装した。親 #150 の条件評価、サービス起動との接続、配布は含めていない。

## 確認した動作

- 入口から同じ子を二度使い、引数を変えて 8000、8001 を指定。入口で同じ 8001 を重ねた場合も、3 候補のファイル、行・列、経路と適用順を保持し、最後の値を採用した。
- 既に読み込んだ整数に文字列を重ねると、型不一致になり途中の構成を返さない。
- `when` は真偽値の false も文字列の true も未対応と判定した。存在しない子の読込エラーにすり替わらない。
- 循環、許可範囲外、重複キー、上限超過、取消では構成を返さない。

## 検証の経過

Linux x64、SDK 10.0.401、.NET 10。読込パスの先頭文字判定で発生した CS1503 を文字用の呼び出しに直し、既存 11 件に合格した。
追加試験で、文書ごとのノード数のリセットと、キーのアンカー・タグ・合成キーの見逃しを検出した（16 件中 4 件失敗）。
文書構築前にキーを含めて検査し、同じ要求の取り込み先まで累計するよう修正した。さらに構造深さと条件指定の試験を加えた。

| 確認 | 結果 |
| --- | --- |
| `dotnet test Testing/Configuration.Composition.Tests --no-restore -c Release` | 18 件合格、失敗・スキップなし |
| `dotnet list Configuration/Configuration.Composition package --no-restore --include-transitive` | YamlDotNet 18.1.0 のみ。Duck・Aspire 参照なし |
| `dotnet sln Duck.slnx list` | 製品・試験プロジェクトを確認 |

## 残る確認

Windows 固有の別名・ハードリンクは検証対象外。シンボリックリンクの解決後のパスを比較するため、別のパスで同一実体を示す場合の識別は保証しない。独立レビュー、全体試験、CI の合否はこの記録の対象外。

## 通常レビュー指摘への対応

`7ac67c9` では、`network: { port: 80 }` と `network: {}` をどちらの順で重ねても、実設定にポートが残るのに出典一覧は親の空写像も採用済みとしていた。公開 API から実ファイルを読み込む回帰試験で両順序の失敗を再現した。

合成後に子を持つ写像は、その子だけを出典一覧に残す。両順序でポート番号とその指定元が一致し、空写像同士なら空の採用値と両方の出典を保持することを確認した。
Linux、SDK 10.0.401 で `dotnet test Testing/Configuration.Composition.Tests -c Release --no-restore` を実行し、追加 3 件を含む 21 件すべて合格した。

## IF-249-01 引数名の大文字と小文字

`69582f9` の公開 API に、実 YAML で `port` と `Port` を別々に宣言し、大文字小文字を区別しない辞書で `port=8001` だけを渡した。値の検索に呼出側の辞書を使っていたため、`Port` の既定値 9000 が 8001 に置き換わり、既定値を省いた必須引数でも合成に成功する不具合を 2 件とも再現した。

実際に列挙した引数を `StringComparer.Ordinal` の辞書に登録し、同じ綴りの値だけを採用するよう変更した。既定値ありなら 8001 と 9000、なしなら `InvalidArgument` で構成なしとなる。Linux、SDK 10.0.401 で `dotnet test Testing/Configuration.Composition.Tests -c Release --no-restore` を実行し、追加 2 件を含む 23 件すべて合格した。

## 公開 API の日本語 XML コメント

`5861282` を基点に、設定合成ライブラリだけで XML ドキュメント生成を有効にした。外部から参照できる型とメンバーを対象とし、非公開の実装型の中だけで使うメンバー、生成コード、別プロジェクトは編集していない。既存の独立レビュー記録は以前の実装に対するもので、この変更の合格を示さない。

### 公開シンボル一覧

括弧は位置指定レコードのコンストラクター引数と、同名のプロパティを示す。

| 区分 | 型と公開メンバー |
| --- | --- |
| 単一値の型 | `ScalarValueKind`: Boolean、Integer、Double、String |
| 単一値 | `ScalarValue`: Kind、Boolean、Integer、Double、String、FromBoolean、FromInteger、FromDouble、FromString |
| 設定値の形 | `ConfigValueKind`: Scalar、Mapping、Sequence |
| 設定値 | `ConfigValue(Kind)`、`ConfigValue.Scalar(Value)`、`ConfigValue.Mapping(Values)`、`ConfigValue.Sequence(Values)` |
| 読込上限 | `CompositionLimits(MaximumDepth, MaximumFiles, MaximumFileBytes, MaximumTotalBytes, MaximumValueDepth, MaximumValues)` |
| 要求と実行 | `CompositionRequest(EntryFile, Arguments, Limits, AllowedRoots)`、`IConfigurationComposer.ComposeAsync`、`YamlConfigurationComposer.ComposeAsync` |
| エラー | `CompositionErrorCode`: InvalidRequest、InvalidYaml、InvalidStructure、DuplicateKey、InvalidArgument、TypeMismatch、UnsupportedCondition、IncludeCycle、IncludeOutsideAllowedRoot、FileNotFound、FileTooLarge、TotalBytesExceeded、DepthLimitExceeded、FileCountExceeded、ValueLimitExceeded、Cancelled、IoError |
| 成否 | `CompositionDiagnostic(Code, Line, Column)`、`CompositionResult(Configuration, Diagnostics)` と IsSuccess |
| 設定 | `ResolvedConfiguration(Instances, Values, Includes, Sources)`、`ResolvedInstance(Name, Kind, Settings)` |
| 値と出典 | `ValueOrigin(File, Line, Column, IncludePath, ApplicationOrder)`、`ValueCandidate(Value, Origin)`、`ResolvedValueTrace(AdoptedValue, AdoptedFrom, Candidates, ApplicationOrder)` |
| 取り込みとファイル | `IncludeDecision(ParentFile, IncludedFile, Line, Column, ApplicationOrder)`、`SourceFileFingerprint(File, Sha256, Length)` |

### 漏れと動作の確認

Linux、SDK 10.0.401。変更前に `-p:GenerateDocumentationFile=true -warnaserror:CS1591` を指定すると、公開 API の説明不足を 117 件検出した。

1. `dotnet build Configuration/Configuration.Composition --no-restore -c Release -warnaserror:CS1591` は警告 0、エラー 0。ドキュメント生成をプロジェクトで有効にしたため、生成オプションの追加指定は不要。
2. 生成した `Configuration.Composition.xml` を C# で読み、異なる 117 項目（型 21、列挙値 24、プロパティ 51、コンストラクター 15、メソッド 6）すべての要約に日本語があることを確認した。引数説明 98 件（レコードの型とコンストラクターへの重複出力を含む）と戻り値説明 6 件も日本語で、検出した漏れは 0 件。検査用の一時プログラムの復元では ILCompiler 10.0.12 に NU1903 が出たが、製品への参照追加はない。
3. 変更した C# ファイルから XML コメントの行を除くと、基点の内容と一致した。`dotnet test Testing/Configuration.Composition.Tests --no-restore -c Release` は 23 件すべて合格した。
