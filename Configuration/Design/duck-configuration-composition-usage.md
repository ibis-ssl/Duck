# Duck で設定合成を利用する設計案

Duck 単体と開発用 AppHost は、どちらも[設定合成ライブラリ](../Configuration.Composition/README.md)を使います。現在の起動手順は[RuntimeHost の単体起動](../../Tracker/Design/RuntimeHost/runtime-host-plan.md#単体起動と設定)と[開発用 AppHost の設定](../../Tracker/Design/Testing/aspire-apphost-yaml.md)、起動せずに調べる手順は[設定の採用元を確認する方法](#設定の採用元を確認する方法)を参照してください。

以下の起動順と設定例は構想時点の提案です。ビルド前の共通の起動計画や `--config`、`--instance` は未実装です。[設定合成ライブラリの設計案](configuration-composition-design.md#構造と設定値の例)には、合成規則と架空キーを使った一通りの合成例を載せています。

![起動順の設計案。単体と開発は設定の合成・検証までを共有し、成功時だけ選んだ側を起動する](duck-configuration-composition-startup.dio.svg)

左は Duck 単体、右は開発用 AppHost です。どちらか一方を選び、上から下へたどります。
[起動順の比較](#duck-単体と-apphost-の起動順)では、検証後に何を起動するかを説明します。

| 図の処理 | 構想時点の実装 | この設計案で変わる点 |
| --- | --- | --- |
| 設定を合成 | [`YamlConfigurationComposer.ComposeAsync`](https://github.com/ibis-ssl/Duck/blob/f0666ccf290690ae800d312cdabe5b740429447d/Configuration/Configuration.Composition/YamlConfigurationComposer.cs#L15) が設定をまとめる。 | 単体でも開発でも、準備の前に呼ぶ。 |
| Duck の設定は有効？ | 単体では [`RuntimeHostYaml.ConfigureAsync`](https://github.com/ibis-ssl/Duck/blob/f0666ccf290690ae800d312cdabe5b740429447d/Tracker/Tracker.RuntimeHost/RuntimeHostYaml.cs#L18-L57) が値を確かめる。 | 共通の検証処理 `DuckConfigurationValidator` を設ける。失敗時は準備に進まない。 |
| RuntimeHost を構築 | [`Host.CreateApplicationBuilder`](https://github.com/ibis-ssl/Duck/blob/f0666ccf290690ae800d312cdabe5b740429447d/Tracker/Tracker.RuntimeHost/Program.cs#L52-L54) の後で設定を読む。 | この呼び出しの前に設定を確定する。 |
| Duck だけを起動 | [`ValidateOnStart`](https://github.com/ibis-ssl/Duck/blob/f0666ccf290690ae800d312cdabe5b740429447d/Tracker/Tracker.RuntimeHost/RuntimeHostServiceCollectionExtensions.cs#L27-L49) で起動時にも検証する。 | 事前確認を加えても、起動時の検証を残す。 |
| 配布物と AppHost を準備 | [`Launcher.RunAsync`](https://github.com/ibis-ssl/Duck/blob/f0666ccf290690ae800d312cdabe5b740429447d/scripts/start-duck-simulation.cs#L35) が[配布物の作成とビルド](https://github.com/ibis-ssl/Duck/blob/f0666ccf290690ae800d312cdabe5b740429447d/scripts/start-duck-simulation.cs#L239-L263)を行う。 | 先にサービスの組み合わせを確かめる。 |
| Duck と外部サービスを起動 | [`AddPublishedContainer`](https://github.com/ibis-ssl/Duck/blob/f0666ccf290690ae800d312cdabe5b740429447d/Testing/Duck.Testing.AppHost/Program.cs#L232) などで登録し、[`builder.Build().Run()`](https://github.com/ibis-ssl/Duck/blob/f0666ccf290690ae800d312cdabe5b740429447d/Testing/Duck.Testing.AppHost/Program.cs#L1409) で起動する。 | AppHost が計画を再検証してから登録する。 |

## 既存構成との接続

既存実装では [RuntimeHost の起動](../../Tracker/Tracker.RuntimeHost/Program.cs)が設定を読み、[サービス登録](../../Tracker/Tracker.RuntimeHost/RuntimeHostServiceCollectionExtensions.cs)で型へ結び付け、`ValidateOnStart` を設定している。[起動手順](../../scripts/start-duck-simulation.cs)は RuntimeHost または開発用転送の配布物と AppHost を用意してから AppHost を起動する。そのため、構成の選択と検証を AppHost 内に閉じ込めない。

## Duck 側の責務境界と依存の向き

現行の[設定合成プロジェクト](../Configuration.Composition/Configuration.Composition.csproj)は .NET 10 を対象とする。名前空間は `Configuration.Composition`。Duck、Aspire、ホストの設定型を参照しない。起動計画の検証と準備の分担は、以下の表と図のとおり提案する。

| 担当 | 責務 |
| --- | --- |
| Duck 側の変換・検証 | 種別の解決、Duck 固有型への変換、未知の設定キー、有効値、引数間の関係、通信上の整合の検証。既存 `ValidateOnStart` も維持する。 |
| Duck 単体の起動 | 一つの Duck 設定を選び、検証完了後にホストとサービスを起動する。Aspire は参照しない。 |
| 開発用起動手順 | 起動計画を解決・検証してから、必要な配布物を作り、AppHost を構築する。 |
| AppHost | 検証済みの計画を既存の資源登録に変換し、開発用の外部サービスの起動、準備確認、所有、停止を管理する。 |

依存の向きは次のとおりとする。図中の Duck 側の処理と起動計画は通常の C# の型であり、Aspire の型を含めない。

```text
RuntimeHost ──> Duck 側の変換・検証 ──> Configuration.Composition
起動手順 ──> 同じ変換・検証を呼ぶ確認コマンド
AppHost ──> Duck 側の起動計画 ──> 既存の Aspire 資源登録
```

Duck 側の変換・検証と起動計画の型は、既に AppHost から参照されている `Tracker.RuntimeHost` の `Configuration` 配下に置く案とする。開発資源の論理的な設定もここで検証するが、Aspire や Docker の実行 API は持ち込まない。将来分離する場合も、Duck 固有の型を汎用ライブラリへ混ぜない。

## Duck／Aspire の設定例

`version`、`parameters`、`includes`、`instances` と `kind` は、現在の読み取り器が扱う構文です。一方、以下の例にある起動手順、開発資源用の種別、`parts` と `profiles` の配布構成は提案であり、そのままでは起動できません。`duck.runtime` の `settings` にある項目は、提案時の [RuntimeHost 設定](../../tools/Tracker.Performance/runtimehost-baseline.json)に基づきます。

### 本番で Duck 単体を使う最短例

利用者は `config/field.yaml` を編集する。共通部品の既定値でよければ、必要なのは次の取り込みだけである。

```yaml
version: 1
includes:
  - file: parts/duck-runtime.yaml
```

提案する起動方法は `Tracker.RuntimeHost --config config/field.yaml --instance duck`。この経路は外部サービスを起動しない。同じ入口に複数の設定がある場合は `--instance` で選ぶが、単体用の検証では外部サービスの宣言を許さない。

上記で配布する `config/parts/duck-runtime.yaml` の具体例を示す。`settings` 内の `VisionReceiver`、`RuntimeHost`、`Tracker`、`Tracker.Profiles.sim` の項目名と値は、現行の RuntimeHost 設定にあるものを使う。合成形式の `parameters` はこの値の一部を差し替える提案であり、提案時の `appsettings.json` に存在する宣言ではない。

```yaml
version: 1
parameters:
  instance: { type: string, default: duck }
  outputPort: { type: int, default: 11010 }
  sourceName: { type: string, default: ibis }
  uuid: { type: string, default: ibis }
instances:
  - name: { parameter: instance }
    kind: duck.runtime
    settings:
      VisionReceiver:
        MulticastAddress: 224.5.23.2
        Port: 10020
      RuntimeHost:
        OperationLoopIntervalMilliseconds: 16
      Tracker:
        Enabled: true
        PublishUdp: true
        SourceName: { parameter: sourceName }
        Uuid: { parameter: uuid }
        ActiveProfileName: sim
        Profiles:
          sim:
            Publish:
              MulticastAddress: 224.5.23.2
              Port: { parameter: outputPort }
            Engine:
              ReorderWindowNs: 10000000
```

これは基準版の `sim` と同じ 10020 の受信、11010 の出力、10 ms の待ち幅を明示した例であり、すべての本番現場の既定値を定めるものではない。その他の Duck の既定値は既存の設定型から補い、その出典を Duck 側の確定結果へ付加する。現場で使う入出力先は部品または場所別の部分設定で指定する。

### AppHost を使う開発の最短例

利用者は `config/local.yaml` を編集する。

```yaml
version: 1
includes:
  - file: profiles/development-base.yaml
```

配布する `config/profiles/development-base.yaml` は次の二つの部分構成を取り込む。

```yaml
version: 1
includes:
  - file: ../parts/duck-runtime.yaml
  - file: ../parts/development-services.yaml
```

`config/parts/development-services.yaml` は開発資源の選択だけを表す。ここで使う `duck.development.base`、`RuntimeInstance`、`RuntimePlacement`、`Lifetime` はこの設計で追加を提案する Duck 側の種別と設定名であり、現行の Duck 設定項目ではない。汎用合成ライブラリの実設定として扱わず、Duck 側の型・検証・AppHost 登録への対応付けを実装時に定義する。

```yaml
version: 1
instances:
  - name: simulation
    kind: duck.development.base
    settings:
      RuntimeInstance: duck
      RuntimePlacement: windows
      Lifetime: session
```

`duck.development.base` は既存の基本開発構成に対応する Duck 側の種別である。既存の模擬環境、Game Controller、Crane、選択配置で必要な開発用転送を既存の登録処理へ渡す。Duck 本体は `RuntimeInstance` の参照先を使い、二重に登録しない。任意の実行ファイル、シェル、イメージを設定から直接実行する仕組みは追加しない。固定イメージと資源管理の規則も既存処理に従う。

提案する利用コマンドは `dotnet run --file scripts/start-duck-simulation.cs -- --config config/local.yaml`。既存の起動手順を入口に保ち、内部で事前検証を行ってから AppHost を起動する。本番の単体起動はこの手順を必要としない。

### 親が複数の子を取り込み、条件で部分構成を選ぶ例

`config/comparison.yaml` の例を示す。子の相対位置は、その取り込みを記述したファイルのディレクトリから解決する。

```yaml
version: 1
parameters:
  cameraCount: { type: int, default: 4 }
  mode: { type: string, default: comparison }
includes:
  - file: profiles/development-base.yaml
  - file: sites/field-a.yaml
  - file: parts/comparison-services.yaml
    when: 'cameraCount >= 4 && mode == "comparison"'
    args:
      cameraCount: { parameter: cameraCount }
```

`config/sites/field-a.yaml` は現行 RuntimeHost 設定にある `VisionReceiver.InterfaceAddress` を部分設定で指定する提案例である。値 `192.0.2.10` は文書用の予約アドレスで、実際の利用時は受信側でマルチキャストに参加するインターフェースに割り当てられた IPv4 アドレスを使う。選択した取り込みは記述順に深さ優先で適用するため、後続の比較用構成でも `duck` に同じ項目があれば、後の有効値が採用される。

```yaml
version: 1
instances:
  - name: duck
    kind: duck.runtime
    settings:
      VisionReceiver:
        InterfaceAddress: 192.0.2.10
```

次の `comparison-services.yaml` でも `duck` の同じ実設定項目 `VisionReceiver.InterfaceAddress` を指定し、後から適用された `192.0.2.11` が採用される例にする。これも予約アドレスで、実運用の値を推奨するものではない。`duck.development.comparison`、`RuntimeInstance`、`CameraCount` はこの設計で追加を提案する開発計画の種別・設定名であり、現在の Duck 設定項目ではない。`comparison-services.yaml` は引数を自分で宣言する。

```yaml
version: 1
parameters:
  cameraCount: { type: int }
instances:
  - name: comparison
    kind: duck.development.comparison
    settings:
      RuntimeInstance: duck
      CameraCount: { parameter: cameraCount }
  - name: duck
    kind: duck.runtime
    settings:
      VisionReceiver:
        InterfaceAddress: 192.0.2.11
```

この例では入口の `cameraCount` は整数 4 で、`CEL` の条件もこの値を評価する。`args` で子の `cameraCount` に `{ parameter: cameraCount }` を明記しているため、子にも整数 4 が渡る。暗黙の継承ではない。出典には入口の `cameraCount` 宣言と取り込みの引数束縛位置を記録する。比較資源の識別、受信、Duck の出力を購読する意味は[既存の比較設計](../../Tracker/Design/Testing/tracker-comparison-debug-design.md)を維持する。条件が偽なら比較資源は計画に含まれない。比較用の引数は Duck の追跡処理の新しい設定項目には変換しない。

### 同種サービスを別名で二つ起動する例

同じ部品を違う引数で二度取り込むことは循環ではない。明示した引数は呼び出しごとの既定値に優先し、次の入口は二つの Duck 設定を作る。

```yaml
version: 1
includes:
  - file: parts/duck-runtime.yaml
    args:
      instance: duck-main
      outputPort: 11010
      sourceName: ibis-main
      uuid: ibis-main
  - file: parts/duck-runtime.yaml
    args:
      instance: duck-candidate
      outputPort: 11011
      sourceName: ibis-candidate
      uuid: ibis-candidate
```

本番では同じ確定設定を指定し、`--instance duck-main` と `--instance duck-candidate` を付けた二つの単体プロセスを利用者の実行環境が起動する。AppHost の開発ではこの二つを同じ計画から二資源として登録し、基本開発構成が必要なときだけ前項の外部資源を加える。AppHost で使う資源名はこの名前から決定的に作り、変換後の名前の衝突も Duck 側で拒否する。

上の例では出力先とパケット内の識別値も分けた。別名だけでは通信競合は解消しない。複数の送信者が同じ受信先を共有できる既存の通信契約と、排他的な待受先は区別し、Duck 側で判定する。複数受信の成立を本設計書だけで実証したとは扱わない。

## Duck 固有の変換・検証

Duck 固有の変換・検証では `ResolvedConfiguration` を提案型 `DuckConfigurationValidator` に渡す。既存の `IOptions<T>` の既定値、型への変換、`RuntimeTrackerConfigurationResolver` と共通の有効値検証を通し、Aspire 型を含まない `ValidatedDuckPlan` を作る。初版の種別表は `duck.runtime`、`duck.development.base`、`duck.development.comparison` の明示登録とし、未登録の種別は拒否する。外部サービスの網羅的な定義方式は追加しない。検証関数の名前は未決定であり、既存関数として扱わない。

既存の `ValidateOnStart` をライブラリへ移さず、Duck 側で同じ検証関数を事前検証にも使う。`IOptions<T>.Value` を起動前に全件評価し、既存の遅延解決で初めて見つかる不正も計画の段階で検出する。検証のために UDP ソケットやサービスを作らない。

## Duck 単体と AppHost の起動順

**設計案**：どちらの入口でも、設定に誤りがあれば起動せずにエラーを返します。
開発時は、配布物の作成や AppHost のビルドより先に設定を確かめます。

| 順番 | Duck 単体 | 開発用 AppHost |
| --- | --- | --- |
| 入口 | `--config config/field.yaml` を指定し、`--instance duck` で一つ選ぶ。 | 起動手順に `--config config/local.yaml` を渡す。 |
| 合成 | 共通部品に現場の設定を重ねる。 | Duck と外部サービスの設定をまとめる。 |
| 検証 | 型、値、識別名を確認する。外部サービスを含む設定は拒否する。 | 型、値、識別名に加え、サービスごとの参照先と通信先を確認する。 |
| 準備 | 選んだ一つの設定から RuntimeHost を作る。 | 計画に必要な配布物だけを作り、AppHost をビルドする。 |
| 起動 | `ValidateOnStart` を通して Duck だけを起動する。 | AppHost が計画を再検証し、Duck と外部サービスを登録して起動する。 |

開発時の準備確認、停止、後片付けは、引き続き AppHost が担当します。

### 検証した設定をそのまま使うには

| 場面 | 設計案 |
| --- | --- |
| ビルド中に設定ファイルが変わった | 起動直前にハッシュ値を照合する。不一致なら起動せず、設定を確認し直す。 |
| AppHost に計画を渡す | 検証済みの非機密項目だけを一時的に渡す。子プロセスは元のファイルを読み直さない。 |
| 実行ごとに識別子が変わる | 設定とは別の型で渡す。環境変数や引数で確定値を上書きしない。 |

### 開発用の事前確認で守ること

- 確認に使う RuntimeHost と合成ライブラリが未配布なら、この二つだけ先にビルドする。
- 確認中は AppHost を作らず、Docker の操作やサービスの登録もしない。ビルド対象は許可済みのものに限り、任意のコマンドは実行しない。
- 読み込んだ内容をそのまま解析・合成する。設定への引数は `--arg` で指定した値に限る。
- 計画は実行中だけ保持する。設定原文や計画を JSON として保存しない。

## 設定の採用元を確認する方法

### 現在使える確認コマンド

`config check` は設定を検査します。`config explain` は同じ検査に通った場合に、指定した項目の採用値、採用元、適用順を表示します。どちらも通常起動には進みません。
開発用 AppHost で採用元が「その他の設定」（秘密保存場所など）の場合、値だけが `(非表示)` になります。

| 入口と実行手順 | `config explain --key` で確認できる項目 |
| --- | --- |
| [Duck 単体](../../Tracker/Design/RuntimeHost/runtime-host-plan.md#起動せずに設定を確認する) | 受信ポート `VisionReceiver:Port` |
| [開発用 AppHost](../../Tracker/Design/Testing/aspire-apphost-yaml.md#起動せずに設定を確認する) | 模擬環境のポート `Testing:Simulator:IbisPort`、移動経路を決める方式 `Testing:Crane:Planner` |

### 現在の確認コマンドでポートを上書きする場合

設定ファイル（`.yaml`）の受信ポートに範囲外の整数 `65536` を書き、有効な値 `22222` を起動引数で指定した場合の結果です。

| 確認する入口 | 起動引数 | 結果と検査順 |
| --- | --- | --- |
| [Duck 単体](../../Tracker/Design/RuntimeHost/runtime-host-plan.md#起動せずに設定を確認する) | `--VisionReceiver:Port=22222` | 上書き後の値を範囲検査するので、`22222` を採用し、`0` で終了する。 |
| [開発用 AppHost](../../Tracker/Design/Testing/aspire-apphost-yaml.md#起動せずに設定を確認する) | `--Testing:Simulator:IbisPort=22222` | 設定ファイルの値を上書き前に範囲検査するので、`65536` を拒否し、`2` で終了する。 |

上書きしなければ、どちらも `65536` を拒否します。整数を引用符で囲み文字列にした場合も、どちらも起動引数で補正できません。

### 起動時に採用元を記録する案

通常はログを増やしません。`Logging:LogLevel` で対象の分類を `Debug` にした場合だけ、採用値と出典を項目ごとに一度記録します。

| 起動方法 | 記録する担当 | 記録する時点 |
| --- | --- | --- |
| Duck 単体 | `Tracker.RuntimeHost` | 検証後、サービスを開始する前 |
| 開発 | `Duck.Testing.AppHost` | 計画の再検証後、サービスを登録する前 |

事前確認中は記録しません。開発時も、子の RuntimeHost では記録しません。

#### ログの設定例と表示範囲

通常は `Warning` のまま、調べる側の分類だけを `Debug` にします。次は単体起動の例です。

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Warning",
      "Tracker.RuntimeHost": "Debug"
    }
  }
}
```

| 情報 | 扱い |
| --- | --- |
| 採用値と出典 | 安全を確認した項目だけを既存のログに渡す。型の既定値なら型名と項目名を示す。 |
| ファイル名や位置 | 安全と分類した場合だけログに載せる。単体の確認コマンドではファイル名を表示しない。 |
| 機密値、候補値、設定原文、条件式とその引数 | 説明、ログ、エラーに出さない。機密値は処理に必要な間だけメモリに置く。 |
| 分類前に起きたエラー | 種類と安全な行・列番号だけを示す。位置も不明なら種類だけを示す。 |

合成ライブラリは[出典と診断の情報](configuration-composition-design.md#結果と出典の例)を呼び出し側に返します。直接の画面出力や記録は行いません。

## Duck／Aspire の統合確認

実装後は、次の場面で両方の起動方法を試します。通信は別に試験します。

| 場面 | 確認する結果 |
| --- | --- |
| 同じ部品と引数で起動する | Duck の値、型、出典が一致する。開発用の配置情報だけが異なる。 |
| 読み込み、条件の評価、取り込みに失敗する | 循環を含めて検出し、ホストや外部サービスを開始しない。 |
| 型、構造、種別、値、参照先が不正、または未知の項目がある | 検証で拒否する。Docker 操作、資源登録、起動の呼び出しはすべて 0 回。 |
| 開発の準備に失敗する | 不正な計画ならビルドしない。ビルド失敗や設定変更があれば AppHost を起動しない。 |
| 単体で確認・起動する | AppHost と Docker がなくても動く。RuntimeHost の依存先と配布物に Aspire が入らない。 |
| 共通部分を切り出す | 合成ライブラリは Duck と Aspire に依存しない。通信形式、送信先、識別、準備確認、所有、停止の規則を変えない。 |

## 未実装の範囲

この設計案の `--config` と `--instance`、開発用の起動手順がビルド前に行う共通計画の検査、AppHost への計画の受け渡し、通常起動時の採用値の記録は未実装です。[現在の確認コマンド](#現在使える確認コマンド)は共通の起動計画を作らず、それぞれの設定を検査します。
機密値の新しい受け渡し方法は、読み手と保存期間が決まるまで追加しません。
