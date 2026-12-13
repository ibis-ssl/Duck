# Crane 用のトラッカーイメージを作る

Crane 側で必要なのは Docker イメージだけです。ビルド用 SDK と実行用の .NET はイメージ内にあり、ホストへの .NET の導入は不要です。

## 最新の main からビルドする

Git と Docker が使える環境で、新しい作業場所から実行します。
同じタグを使い回さず、取得したコミットをイメージ名とラベルの両方に残します。

```bash
git clone --branch main --single-branch https://github.com/ibis-ssl/Duck.git
cd Duck
git submodule update --init SslProto/src/external/{ssl-game-controller,ssl-simulation-protocol}
export DUCK_TRACKER_REVISION=$(git rev-parse HEAD)
docker build -f Tracker/Tracker.RuntimeHost/Dockerfile.source \
  --build-arg DUCK_REVISION="$DUCK_TRACKER_REVISION" \
  -t "duck-tracker:$DUCK_TRACKER_REVISION" .
docker image inspect "duck-tracker:$DUCK_TRACKER_REVISION" \
  --format '{{.Id}} {{index .Config.Labels "org.opencontainers.image.revision"}}'
```

出力の後半が `git rev-parse HEAD` と一致することを確認します。
別の Docker エンジンで使う場合は、`docker image save` と `docker image load` でイメージを移し、同じイメージ ID とコミットを確認してください。

## Crane に接続する

同じイメージをシミュレーションと実機で使用します。Crane では `DUCK_TRACKER_REVISION` に上記のコミットを指定して `tracker:=duck` を選びます。
Crane が `VisionReceiver__Port` と `Tracker__ActiveProfileName` を渡し、該当プロファイルの出力先だけを上書きします。

| 用途 | プロファイル | Vision 入力 | 追跡結果の送信先 |
|---|---|---|---|
| シミュレーション | `sim` | `224.5.23.2:10020` | `224.5.23.2:11011` |
| 実機 | `default` | `224.5.23.2:10006` | `127.0.0.1:11011` |

実機での送信先は同一 Linux ホスト内に限定します。Crane と Docker がホストのネットワークを共有することが前提です。
[通常の設定](appsettings.json) と、発行済みファイルを入力にする既存の [Dockerfile](Dockerfile) は変更しません。

## GHCR から取得する

初回公開までは上のローカルビルドを使います。公開後は `main` でテスト済みの最新版、`sha-<40桁のコミットID>` で発行元の版を取得できます。
試験や実機では、確認したダイジェストに固定して使います。

```bash
image=ghcr.io/ibis-ssl/duck-tracker
docker pull "$image:main"
export DUCK_TRACKER_IMAGE=$(docker image inspect "$image:main" --format '{{index .RepoDigests 0}}')
docker image inspect "$DUCK_TRACKER_IMAGE" \
  --format '{{index .Config.Labels "org.opencontainers.image.source"}} {{index .Config.Labels "org.opencontainers.image.revision"}}'
```

### 初回だけ管理者が確認すること

1. 組織内の非公開パッケージも含めて名前が競合しないこと、公開できる範囲、対応ソースの提供方法、各配布条件を確認します。
2. 確認が済むまで発行は無効です。有効にするには、Duck の Actions リポジトリ変数 `DUCK_TRACKER_GHCR_ENABLED` に `true` を設定します。
   以後、`main` への push で既存の `test` ジョブに合格し、発行前にも先頭のままの場合に限り、同一イメージに 2 つのタグを付けて発行します。PR や手動実行では発行しません。
3. 初回発行後、パッケージが Duck に紐付いたことを確認し、組織で許可された場合にのみ管理者が公開範囲を Public にします。ワークフローは公開範囲を変更しません。
4. ログイン情報のない環境で、発行直後のコミットとダイジェストを照合します。次の 3 回の取得がすべて成功し、source が Duck、revision が対象のコミットであることを確認します。

```bash
(
  set -eu
  export DOCKER_CONFIG=$(mktemp -d)
  trap 'rmdir "$DOCKER_CONFIG" 2>/dev/null || true' EXIT
  image=ghcr.io/ibis-ssl/duck-tracker
  revision=$(git rev-parse HEAD) # 発行対象の main のコミットで実行
  docker pull "$image:main"
  docker pull "$image:sha-$revision"
  ref=$(docker image inspect "$image:main" --format '{{index .RepoDigests 0}}')
  docker pull "$ref"
  test "$(docker image inspect "$ref" --format '{{.Id}}')" = "$(docker image inspect "$image:sha-$revision" --format '{{.Id}}')"
  test "$(docker image inspect "$ref" --format '{{index .Config.Labels "org.opencontainers.image.source"}}')" = https://github.com/ibis-ssl/Duck
  test "$(docker image inspect "$ref" --format '{{index .Config.Labels "org.opencontainers.image.revision"}}')" = "$revision"
  echo "$ref"
)
```

### 配布物とソース

Duck 本体は MIT です。イメージ全体の配布条件は本体だけでは決まりません。

- `SslProto.dll` は [ssl-game-controller](https://github.com/RoboCup-SSL/ssl-game-controller) と [ssl-simulation-protocol](https://github.com/RoboCup-SSL/ssl-simulation-protocol) の定義から生成した型を含みます。両リポジトリの LICENSE は GPLv3 です。
- [Google.Protobuf](https://github.com/protocolbuffers/protobuf/blob/4b0c3aacf0657fbf38253b38918d3358dd4319ec/LICENSE) は BSD-3-Clause、[Fizzy.McapSharp](https://www.nuget.org/packages/Fizzy.McapSharp/0.2.0) は MIT 表記で、ネイティブライブラリにも個別の条件があります。
- `/app/licenses` に本体と両サブモジュールの LICENSE、Protobuf の許諾文、Fizzy 同梱の第三者表示と MCAP の許諾文、ソースの参照先 `SOURCE` を収録します。.NET の表示は `/usr/share/dotnet` にあります。
- ソースを取得するには、Duck のクローンで `git checkout --detach <revision>` を実行し、冒頭のサブモジュール初期化手順で同じ版の定義を取得します。元の定義やビルド用 SDK は実行イメージに含めません。
