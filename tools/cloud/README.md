# Duck 開発環境の準備

関連: #155、PR #156

## SDK と検査設定

`toolchain.json` は Duck が管理する共通導入処理用の設定です。SDK の版と SHA-512 は Duck の設定値を使い、取得先 URL は共有側の規則から導きます。`yomiyasu` は固定版の任意導入を制御する真偽値です。

共有導入処理は、利用環境で選んだ `ssaattww/CodexSkill` の `main` を使います。新しい作業環境で実行した共有処理のコミットを確認し、検証結果に記録します。

## 初回準備の設定案

初回準備の前に、Duck の `package-lock.json` を扱える `npm` と `Node.js` を用意してください。ロックファイル内の `cspell` 9.8.0 は `Node.js` 20.18 以上を要求します。共通導入処理には `python3` が必要です。文書検査環境の準備では Python 3 の `venv` と `pip` も使います。これらが既存環境にない場合は必要な準備が未完了として報告し、ここでは自動導入しません。

初回準備では、上記の `main` を `/workspace/CodexSkill` に配置して共有導入処理を呼び、その後 Duck の準備処理を実行します。ここで関連先を取得し、`.NET` を復元・構築して文書検査環境を整えます。

```bash
#!/usr/bin/env bash
set -euo pipefail

export CODEX_CLOUD_TOOLS_HOME=/workspace/.duck-env
cd /workspace/Duck

bash /workspace/CodexSkill/scripts/install-cloud-tools.sh \
  --repo-root /workspace/Duck \
  --config tools/cloud/toolchain.json

bash tools/cloud/prepare.sh
```

`tools/cloud/prepare.sh` では `Tracker.Tests` を個別に復元・構築します。文書検査環境には Duck の `package-lock.json`、`tools/lint/requirements.txt`、`npm run lint:md:setup` を使います。固定版も `toolchain.json` の設定に従い、共有導入処理が外部キャッシュへ導入する仕様です。`Node.js` 本体は対象外です。全体テストは初回準備に含めません。

## 開始時の案内

この作業では子担当が実装を進め、親担当が指示とレビューを担います。

固定の案内先は `/workspace/Duck/tools/cloud/README.md` です。最初にここを読みます。`AGENTS.md` は存在する場合だけ読み、存在しないことを理由に停止しません。通常の作業開始では導入、復元、構築を繰り返しません。

```bash
cd /workspace/Duck
export CODEX_CLOUD_TOOLS_HOME=/workspace/.duck-env
export DOTNET_ROOT="$CODEX_CLOUD_TOOLS_HOME/dotnet"
export PATH="$DOTNET_ROOT:$PATH"
export DOTNET_CLI_HOME="$CODEX_CLOUD_TOOLS_HOME/dotnet-home"
export NUGET_PACKAGES="$CODEX_CLOUD_TOOLS_HOME/nuget-packages"
export NUGET_HTTP_CACHE_PATH="$CODEX_CLOUD_TOOLS_HOME/nuget-http-cache"
command -v dotnet
dotnet --version
```

通常シェルで見つかる実行ファイルは `/workspace/.duck-env/dotnet/dotnet`、版は `toolchain.json` の `dotnet_sdk.version` と一致する必要があります。一致しない場合は SDK 選択確認を失敗として報告し、通常開始時に共有導入処理を呼び直しません。開始時の設定は各シェルで行い、初回準備の値が後続のシェルに残るとは仮定しません。

文書検査は SDK 確認と分けます。検査には既存の `node`、`npm`、Duck 直下の `.venv` と指定済み Python 依存が必要です。どれかが欠ける、または検査が実行できない場合は文書検査を未確認と報告し、成功扱いにしません。通常開始時に依存導入を自動実行しません。

固定版は共有側の `cloud-yomiyasu.sh` から実行します。通常の開始では再導入や再取得をせず、対象 Markdown を引数に渡してください。続けて既存の `npm run lint:md` で Duck の用語・文章・綴りを検査します。

```bash
bash /workspace/CodexSkill/scripts/cloud-yomiyasu.sh run \
  --cache-root "$CODEX_CLOUD_TOOLS_HOME" \
  tools/cloud/README.md
npm run lint:md
```

## 必要時の DebugHost 起動

必要な作業でのみ、次を手動で実行します。準備処理や開始時の案内からは起動しません。

```bash
bash tools/cloud/start-debughost.sh
```

この入口は HTTP を `127.0.0.1:5289` に限定し、生 Vision を `127.0.0.1:12020`、公式追跡結果を `127.0.0.1:11012` で受信します。DebugHost は閲覧・記録専用で、出力先は `/workspace/.duck-env/packet-captures` です。

追跡結果も表示する場合は、別の作業シェルで既存の SDK/環境設定を適用し、RuntimeHost を起動します。Vision は両プロセスに供給してください。ユニキャストで別々に送る場合は次の RuntimeHost 側の入力ポートと DebugHost 側の入力ポートの両方に送信します。

```bash
dotnet run --project Tracker/Tracker.RuntimeHost --no-build --no-restore -- \
  --profile sim --VisionReceiver:MulticastAddress=127.0.0.1 \
  --VisionReceiver:ListenAddress=127.0.0.1 --VisionReceiver:Port=12021 \
  --Tracker:Profiles:sim:Publish:MulticastAddress=127.0.0.1 \
  --Tracker:Profiles:sim:Publish:Port=11012
```

公式結果を受信すると DebugHost の Tracked から配信元を選べます。RuntimeHost の追跡設定を変更する場合は設定変更後に再起動します。

## 新しい作業シェルでの確認

新しい環境の復元が未実施なら、通常シェルでの SDK 選択確認は未実施のまま残します。確認する場合は上の開始時の案内を使い、Duck の最上位から `command -v dotnet` と `dotnet --version` の結果だけを期待値と比べます。文書依存の準備・検査は別に記録し、追加の全体構築は行いません。
