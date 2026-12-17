# 設定合成ライブラリ

`Configuration.Composition` は Duck や Aspire に依存せず、YamlDotNet で YAML `version: 1` を読み込み、型付き引数、相対ファイル取り込み、値の合成と出典記録を行います。

## 呼び出し

[実例の入口](../../Testing/Configuration.Composition.Tests/Fixtures/TypedArguments/entry.yaml)と[共通設定](../../Testing/Configuration.Composition.Tests/Fixtures/TypedArguments/parts/base.yaml)を、相対位置を保って `/config` 以下に置いた例です。共通設定のポート番号 8000 を入口で 8001 に変更します。

```csharp
using Configuration.Composition;

IConfigurationComposer composer = new YamlConfigurationComposer();
var request = new CompositionRequest(
    EntryFile: "/config/entry.yaml",
    Arguments: new Dictionary<string, ScalarValue>
    {
        ["entryPort"] = ScalarValue.FromInteger(8001)
    },
    Limits: new CompositionLimits(),
    AllowedRoots: ["/config"]);

CompositionResult result = await composer.ComposeAsync(request, cancellationToken);
if (!result.IsSuccess)
{
    // Diagnostics にはエラーの種類と、取得できた場合は行と列が入ります。
    return;
}

ResolvedConfiguration configuration = result.Configuration!;
ResolvedValueTrace port = configuration.Values["/instances/worker/settings/port"];
```

成功結果は `Instances` に採用済みの設定、`Values` に採用値・全候補・出典・適用順、`Includes` に取り込みの採否、`Sources` に入力ファイルの SHA-256 を持ちます。失敗と取消では `Configuration` を返しません。

YAML 文書は `version`、`parameters`、`includes`、`instances` の構造に限ります。引数は `bool`、`int`（符号付き64ビット整数）、有限の `double`、`string` で、暗黙の型変換をしません。子の引数は直近の親が `{ parameter: name }` で明示して渡します。取り込み先は記述元 YAML からの相対パスで解決し、入口とすべての取り込み先が `AllowedRoots` に収まる必要があります。

## 条件付き取り込み

比較モードでカメラが4台以上のときだけ、子ファイルを読み込む例です。

```yaml
version: 1
parameters:
  cameraCount: { type: int, default: 4 }
  mode: { type: string, default: "comparison" }
includes:
  - file: comparison.yaml
    when: 'cameraCount >= 4 && mode == "comparison"'
```

3台なら子ファイルは不要です。`Includes` の `ConditionResult` は除外なら `false`、採用なら `true`、条件なしなら `null` です。
条件の誤りは除外にせず合成を中止します。[使用できる式と上限](../Design/configuration-composition-design.md#cel-式評価)を参照してください。

## 試験

```sh
dotnet test Testing/Configuration.Composition.Tests/Configuration.Composition.Tests.csproj
```

実 YAML fixture で `8000` → `8001` の候補、最終値 `8001` と `enabled: true`、値の行・列・出典を確認します。型不一致、重複キー、循環、許可ルート外、深さ・ファイル数・バイト数・値数の上限、取消、不正な `when` では部分結果を返さないことも確認します。

[合成規則と上限](../Design/configuration-composition-design.md) ／ [Duck での利用設計案](../Design/duck-configuration-composition-usage.md)
