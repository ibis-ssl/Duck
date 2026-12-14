# Duck トラッカーを Docker で使う

[公開イメージ](https://github.com/orgs/ibis-ssl/packages/container/package/duck-tracker)はログイン不要です。
ホストに .NET を入れる必要はありません。
Crane から選ぶ場合は、[Crane #1607 の Compose 手順](https://github.com/ibis-ssl/crane/pull/1607)を参照してください。

## 公開版を取得する

```bash
image=ghcr.io/ibis-ssl/duck-tracker
docker pull "$image:main"
docker image inspect "$image:main" \
  --format '{{index .Config.Labels "org.opencontainers.image.revision"}}'
```

表示されるのはビルド元のコミットです。**`:main` は公開版を指し、Git の最新コミットとは限りません。**

- コミットを指定する場合は `:sha-<40桁のコミットID>` を使います。
- 再試験では `docker pull` が表示したダイジェストで固定します（`@sha256:<64桁の値>`）。

## 手元の変更を試す

この PR の [Dockerfile.source](Dockerfile.source) を使います。
変更をコミットした作業コピーのルートで、Bash から実行してください。

```bash
git submodule update --init \
  SslProto/src/external/{ssl-game-controller,ssl-simulation-protocol}
revision=$(git rev-parse HEAD)
docker build -f Tracker/Tracker.RuntimeHost/Dockerfile.source \
  --build-arg DUCK_REVISION="$revision" -t "duck-tracker:$revision" .
```

既存の [Dockerfile](Dockerfile) は、ソースではなく `dotnet publish` の出力をイメージにする場合に使います。
どちらもローカルでのビルドだけでは GHCR に公開しません。

## 公開版に含まれるもの

配布用のビルドでは、次のファイルを追加します。

- `/usr/share/duck/source.tar.gz`：Duck の対象ソース、2 種類の SSL 通信定義、Fizzy と Protobuf のソース、ビルド手順
- `/app/licenses/SOURCE`：各ソースの版と取得先。許諾文は `/app/licenses` と `/usr/share/dotnet` にあります。

Duck 本体は MIT です。再配布時は各部品の条件を確認してください。
[Game Controller](https://github.com/RoboCup-SSL/ssl-game-controller) と [Simulation Protocol](https://github.com/RoboCup-SSL/ssl-simulation-protocol) のリポジトリには GPLv3 の許諾文があります。

## 公開版の更新条件

初回の[公開処理](https://github.com/ibis-ssl/Duck/actions/runs/49161407165)は完了しています。
[初回版 `c0cc15dd`](https://github.com/ibis-ssl/Duck/commit/c0cc15dd6070a7b4a67e3c3d9c255472da9a7bc7) では匿名取得と同梱ソースの一致を確認しました。実機での動作確認はしていません。

[自動更新](../../.github/workflows/dotnet-test.yml)はまだ無効です。
この変更を `main` に入れるだけでは公開しません。自動更新を始める場合は、別の PR で公開ジョブの既定オフ (`false`) を解除し、リポジトリの Actions 変数 `DUCK_TRACKER_GHCR_ENABLED` を `true` に設定します。変数の設定だけでは公開されません。

有効化後は `main` への push でテストと配布物の検査に合格した版だけを公開します。
コミット別のタグは上書きしません。`:main` は更新直前に Git の `main` と一致した場合だけ更新します。
PR のテストや手動実行では公開しません。
