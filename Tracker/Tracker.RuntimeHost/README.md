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
