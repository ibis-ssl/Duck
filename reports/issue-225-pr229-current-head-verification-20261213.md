# Issue #225 / PR #229 現HEADの通常検証報告

## 対象と作業境界

- リポジトリ: `ibis-ssl/Duck`
- Issue / PR: [#225](https://github.com/ibis-ssl/Duck/issues/225) / [#229](https://github.com/ibis-ssl/Duck/pull/229)（draft）
- 作業ブランチ: `task/issue-225-tracker-observation-region`
- 検証対象HEAD: `7abf6a25c382c79c48fd3c87f60c01fc32d001a4`
- PRの比較基点: `1288c3d38b47eea93f176c42331dafb97acddcef`
- Duck `origin/main`（2026-12-13取得）: `def7de8f52033ca2ec6df087feec2950b0269ccc`
- CodexSkill `origin/main`（2026-12-13取得）: `1cfa88051b1fa9c7e08ce47052ed7002a7ea035c`
- HEADは比較基点を含む。検証開始時の作業木はclean。
- 検証方式: Cloud Codex Linuxでローカル実行可能。Dockerと.NET SDK 10.0.401を利用。
- コミット: この報告のみ。push: なし。CI待機: なし（既存の自動PR CIを読み取り）。マージ: なし。

作業範囲は通常検証報告の整備に限定した。製品コード、テストコード、設計本文、図、独立最終レビュー報告を変更していない。FA780・Windows・共有サービスへの接続や操作も行っていない。

## 差分の範囲と履歴の区別

`293ff06954996b290abbb0a44ff7c57b334fb49d`（旧実装・全体検証の対象）から `7abf6a2` までのコミット差分は、次の3ファイルである。

- `reports/issue-225-pr229-independent-final-review.md`（38622aeの独立最終レビュー証明コミットで追加）
- `Tracker/Design/Core/Details/tracker-architecture-observation-region.md`
- `Tracker/Design/Core/Figures/observation-region-field-example.dio.svg`

`38622ae40a68bb489224d33c27939e6e726f3dd9..7abf6a25c382c79c48fd3c87f60c01fc32d001a4` では設計Markdownと新規図の2ファイルだけが変わっている。`35ea2c8357350570b9226048d9adc322b4639e4b..7abf6a2` で `Tracker/Tracker.Core` と `Tracker/Tracker.Tests` に差分がないことを確認した。従って、293ff06に対する実装の技術判定はその実装範囲に限って参照し、今回追加された説明・図に対するレビューとは区別する。

過去の報告は変更していない。

- `reports/issue-225-normal-review-verification-20261207.md` は旧HEADと当時のテスト・環境比較の報告。
- `reports/issue-225-pr229-independent-final-review.md` は技術判定対象293ff06の独立レビュー報告。判定は `pass_with_held`、必須指摘0件、留保は対象外のWindows標準ユーザー起動確認。
- 本報告は、それらを上書き・差し替えない。

## 現HEADのレビューとCI

親から受領した現版のレビュー結果は、対象差分の範囲を区別して記録する。

- 通常再レビューは `befc1e31a5384b0f1db37a4917bce5d1b32344ad..7abf6a25c382c79c48fd3c87f60c01fc32d001a4` の設計Markdown・図2ファイルを対象とし、必須指摘0件との結果だった。
- 独立再レビューも同じ2ファイルの差分を対象とし、必須指摘0件との結果だった。左右X境界ラベル、背番号7の凡例色、起動設定の未対応注記が確認された。
- これらは文書・図に関する再レビュー結果であり、293ff06を対象にした実装の独立最終レビュー報告とは別である。親から受領した結果の記録であり、今回独立レビューを実行していない。
- GitHubのPRレビューAPIには投稿済みレビューが見つからなかった。現HEADのレビュー結果は、リポジトリ内の通常・独立レビュー報告として保存されていない。受領した情報にレビュアー名やdispatch/profile証拠は含まれないため、ここでは補っていない。

既存自動PR run `49108657432` は `7abf6a2` を対象とした照会で完了・successを確認した。`test` jobと `Run dotnet test` はsuccess。`ASPIRE-NET-002 Linux packet flow` と `ASPIRE full-stack Linux acceptance` はskip。今回手動でCIを起動していない。Actions情報にテスト件数は含まれないため、本runの成功・失敗・テスト単位のskip件数は記載しない。

## 現HEADのSimulator比較

### 環境と実行方法

- 実行環境: Cloud Codex Linux、対象ソースHEAD `7abf6a25c382c79c48fd3c87f60c01fc32d001a4`。
- 一時ハーネスは `Tracker.Core` / `SslProto` を対象HEADからProjectReferenceしてビルドした。終了後、一時ファイルとコンテナを削除した。
- SDK: .NET SDK `10.0.401`。既存パッケージキャッシュと空feedを指定し、依存の外部取得は行わなかった。
- Simulator: `ghcr.io/ibis-ssl/framework-simulatorcli@sha256:f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79`。実イメージID `sha256:5cff7265c6542832cea1fa2038ee14ba93251e50fdd30329aeb95f3cfdf79449`、`linux/amd64`。
- SimulatorはDocker `--network none` と `--localhost` で専用コンテナ起動。受信比較プログラムは同じnetwork namespaceのsidecarとして接続し、Visionのloopback UDPを受信した。実機・Docker外・共有配信先へ送信していない。追跡UDP publisherは無効、publisher実装はno-op。

再現コマンドの形（実行済みフラグを記録。変数値・一時ハーネスのソースは現在残っていないため、このままでは再実行不可）:

```sh
REPO_ROOT=/path/to/Duck
SDK_ROOT=/path/to/dotnet-sdk
DOTNET_BIN="$SDK_ROOT/dotnet"
TEMP_ROOT=/path/to/temporary-work
NUGET_CACHE=/path/to/existing/nuget-cache
SIMULATOR_IMAGE='ghcr.io/ibis-ssl/framework-simulatorcli@sha256:f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79'
SIM_CONTAINER=duck225-current-simulator
APP_DIR=/app

# Existing worktree HEAD must be 7abf6a25c382c79c48fd3c87f60c01fc32d001a4.
docker pull "$SIMULATOR_IMAGE"
docker run -d --name "$SIM_CONTAINER" --label duck225.task=issue225-current-recheck --network none "$SIMULATOR_IMAGE" ./bin/simulator-cli -g 2020B --realism None --ibis-port 12346 --ibis-team-color yellow --localhost
DOTNET_CLI_HOME="$TEMP_ROOT/dotnet-home" NUGET_PACKAGES="$NUGET_CACHE" "$DOTNET_BIN" publish "$TEMP_ROOT/harness/Harness.csproj" --configuration Release --runtime linux-x64 --self-contained true --output "$TEMP_ROOT/publish" --source "$TEMP_ROOT/empty-feed"
chmod -R a+rX "$TEMP_ROOT/publish"
docker run --rm --name duck225-current-harness --network "container:$SIM_CONTAINER" --mount "type=bind,src=$TEMP_ROOT/publish,dst=$APP_DIR,readonly" --entrypoint "$APP_DIR/Harness" "$SIMULATOR_IMAGE" 8
```

一時プログラムは生UDP datagramをprotobufとしてデコードし、同じ受信bytesから別々にparseした入力を2つの独立した実 `TrackerEngine` / 公開 `TrackerCoordinator` に投入した。一方は `ObservationRegion=null`、他方は `TrackerObservationRegion(1000, 1500, 1000, 1500)`。両方とも `ReorderWindowNs=0`、`MergeWindowNs=0`、`PublishUdp=false`。`ITrackerObserver.OnWorldFrameCommitted` で確定フレームと `SourceDetections` を数えた。

前回の実行ログは以下の通り。

| 測定 | 領域なし | 外側矩形 | 入力または比較結果 |
| --- | ---: | ---: | --- |
| 受信したSimulator生Vision datagram | — | — | 501件。SHA-256は全501件で異なる |
| ボールを含む入力 | — | — | 501 datagram |
| 領域内/外/境界上の入力ボール | — | — | 0 / 501 / 0 |
| 確定フレーム | 501 | 501 | 両側で同数 |
| 追跡ボール状態 | 501 | 0 | 領域なし側の最終ボール `X=0.0 mm`、外側設定ではなし |
| 元の確定SourceDetection | 501 | 501 | 両側で同数 |
| 元のロボット観測 | 11,022 | 11,022 | 両側で同数 |
| 領域内/外/境界上の入力ロボット | — | — | 0 / 11,022 / 0 |
| 追跡ロボット状態 | 11,022 | 0 | この矩形では全入力ロボットも外側 |
| 入力packetのシリアライズ前後一致 | — | — | true |

入力はSimulatorからの実出力であり、前の38622ae検証の500件という結果を今回に流用していない。受信packetは2系統へ別々にparseし、領域設定の有無で入力を書き換えていない。同一packetの処理前後で `ToByteArray()` が一致し、両方の確定フレームで元 `SourceDetections` と元ロボット観測数が等しかった。MCAPやホスト録画は行っていないため、これは今回の一時比較で入力packetが変更されなかった証拠であり、録画ファイルの永続化検証ではない。

実Simulator出力の全ボール・全ロボットが設定矩形外で、境界上の観測もなかった。この実入力では、領域内観測、同番号ロボットの内外組、四辺・角の境界包含を比較できていない。これらの分岐は今回のSimulator実測に含まれず、合成入力の既存契約試験とは別の証拠である。

初回に受信ポート10006へbindした試行では入力を受信せず、同一network namespaceのloopback UDPポート10020へbindし直した後に501件を受信した。前者は有効な比較結果として数えていない。

なお、現在残るのは上記集計・コマンドの報告記録のみで、元の一時作業ディレクトリ、Simulatorコンテナ、生Vision datagram、個別packet hashは保存されていない。一時ハーネスのソースも元ファイルとしては残っていない。したがって、同じ入力による再生や当時の一時ソースの完全一致を確認していない。別途作成された再構成ハーネスは再実行しておらず、今回の実測値の再現性証拠には数えない。新たなSimulator起動は新しい入力データとなるため、この報告では行っていない。

## 図と文書の確認

現HEADのMarkdownは同じディレクトリから `.dio.svg` を埋め込み、本文例と図に `MinXMm=-3000`、`MaxXMm=3000`、`MinYMm=-2000`、`MaxYMm=2000` を対応させている。図ソースには全フィールドと練習領域、原点、+X / +Y、背番号7の内外、四辺・角を含む表示、凡例内の黄色7がある。通常・独立再レビューによる2ファイルの確認結果は上記の通り。

今回、SVG XML lint、新しい画像/PDFレンダリング、Markdown lintは実行していない。`git diff --check 38622ae..7abf6a2` は成功。

## 過去結果との境界

- 旧通常検証報告の1,772成功・3失敗・4スキップは別HEADに関する履歴である。
- 293ff06全体試験の1,775成功・0失敗・4スキップ、および38622aeのSimulator比較500件も過去結果であり、本HEADの今回の実測値に流用していない。
- GitHub Actions APIの `head_sha` は、`47884178921` が `293ff06954996b290abbb0a44ff7c57b334fb49d`、`47886014733` が `38622ae40a68bb489224d33c27939e6e726f3dd9`、`49108657432` が本報告の対象 `7abf6a25c382c79c48fd3c87f60c01fc32d001a4` を示す。3 runはいずれも別のHEADである。
- 過去のFA780通常起動は1回だけ行われた。現HEADの実機確認はしていない。Windows標準ユーザー起動、FA780再試験、通常ホストからの領域指定、録画・再生経路も未確認。

## 残る作業と最小再開手順

1. 親が本報告と現HEADレビュー記録を確認する。レビュー結果は親からの記録であり、GitHubの投稿済みレビューや現HEADのリポジトリ内通常・独立レビュー報告ではない。
2. 本報告は7abf6a2の直後に配置するローカル報告コミットとして用意した。コミット後のpushは行っていない。
3. 7abf6a2以降へ報告などのコミットを追加する場合は、独立最終レビューの証明対象293ff06と証明コミット38622aeの後続変更になる。CodexSkillの `report-output-manager` / `review-enforcer` 規則に沿って、対象HEADを固定し直し、必要な通常検証・レビューと、同一独立レビュアーによる必要なbounded closureを親が判断する。旧独立報告を変更せず、本報告にも独立証明を付与しない。
4. 7abf6a2の実装コードは35ea2c8以後変わっていない。現HEADの自動CI成功と上記Simulator比較を確認済み。差分が報告ファイルだけなら、全体試験再実行で今回未確認の領域内・境界観測や元入力欠落は補えない。新しいHEADを検証対象とする場合、そのHEADに紐づく自動CIを通常のPR更新後に確認する。手動CI・追加実機確認は今回実施していない。
5. マージ前の通常ホストやFA780で領域有効時の機能確認が必要な場合、現行起動設定からはObservationRegionを指定できないため、後続実装で設定経路が用意された後に別スコープで行う。

### 未確認・留保

- 今回の実Simulator出力に領域内や境界上の観測がなく、境界包含・同番号内外は実データで比較していない。
- 現HEADのレビュー結果は親提供記録であり、投稿済みGitHub review objectやリポジトリ内現版レビュー報告がない。
- 今回のSVG XML lint、画像/PDFレンダリング、Markdown lintは未実施。
- 現HEADの全体テスト件数とテスト単位のskip件数はActions run metadataから確認できず、記載していない。CI上でskipになった2つのASPIRE job名は記載した。
- Simulator loopback比較はクラウド内検証であり、実ホスト・実カメラ・実運用記録での確認を代替しない。
