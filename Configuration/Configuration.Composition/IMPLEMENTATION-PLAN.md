# 設定合成ライブラリの実装計画

Issue #249 と設計 #152 を基準に、独立した `Configuration.Composition` C# ライブラリを段階的に実装する。

## 実装状態

- 実 YAML fixture と `CompositionRequest` → `IConfigurationComposer.ComposeAsync` → `CompositionResult` の経路を実装し、候補値とファイル位置付き出典を返す。
- 条件なしの相対取り込み、型付き引数、型・形不一致、循環、許可ルート、取消、読込・展開・値の上限を実装した。
- Issue #254 では、親の引数を確定した後、子を開く前に `when` を判定する。

## 責務と公開境界

- 公開 API は設計案の `CompositionRequest`、`IConfigurationComposer.ComposeAsync`、`CompositionResult` を起点にする。
- YAML 読込と位置付きノード検査、型付き引数の束縛、相対取り込みと安全制約、値の合成と出典記録を内部責務として分ける。
- 展開中の可変状態は一回の Compose 呼出しに閉じ込め、成功時だけ不変の構成・候補・出典を公開する。失敗、上限超過、取消では `Configuration` を返さない。
- `when` の構文と型は Celly で調べる。合成要求ごとの予算と取消は CEL の演算結果から分離する。

## 検証単位

1. `TypedArguments` の実 YAML 2 枚を、Compose 要求の明示的な型付き引数と条件なしの相対取り込みで展開し、最終 `port: 8001`、`enabled: true`、候補 8000/8001 と各ファイルの出典を確認する。
2. 型不一致、循環、許可ルート外、深さ・ファイル数・バイト数・値数の上限、取消、不正な `when` を個別に拒否し、失敗結果に構成がないことを確認する。
3. 真・偽・条件なしの出典、偽の子の未読、入れ子の累積上限を実 YAML で確かめる。
4. YAML ライブラリと公開 API の依存境界を確認し、Duck／Aspire の参照がないことを確かめる。

## 設計上の選択と非目標

- YAMLDotNet は設計 #152 の選定に従い、外部 YAML 型を内部変換に閉じ込める。
- 最小の公開値型と内部の構文・展開モデルを分け、C# オブジェクト実行や独自の式解析器を持ち込まない。
- Duck／AppHost 接続、NuGet 公開、旧形式互換は扱わない。
