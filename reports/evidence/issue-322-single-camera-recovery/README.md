# 片側欠測の合成再生

この資料は [比較レポート](../../issue-322-single-camera-recovery.md) の再現用です。パッチは実験の記録です。通常の製品コードとして適用しないでください。

## 準備

.NET 10と一時作業ツリーを使います。このPRの作業ツリーはそのままにします。

```bash
evidence="$PWD/reports/evidence/issue-322-single-camera-recovery"
base="37ec9f8e7529afc728aecdd0f4f7475c1f4f0ce9"
test_root=$(mktemp -d)
git worktree add --detach "$test_root/duck" "$base"
git -C "$test_root/duck" submodule update --init SslProto
project="$test_root/duck/Tracker/Tracker.Core/Tracker.Core.csproj"
out="$test_root/duck/Tracker/Tracker.Core/bin/Release/net10.0"
mkdir "$test_root/base"
# 比較用の名前はトラッカー本体だけ。共通のプロトコルの名前は変えない。
sed -i '/<PropertyGroup>/a\    <AssemblyName>Duck322Ref</AssemblyName>' "$project"
dotnet build "$project" -c Release
cp "$out/Duck322Ref.dll" "$out/SslProto.dll" "$test_root/base/"
git -C "$test_root/duck" restore -- Tracker/Tracker.Core/Tracker.Core.csproj
```

実験を1つ選びます。別の実験に替えるときは、直前に適用した差分を先に `git apply -R` で戻します。

```bash
patch="output-only.patch"  # secondary-correction.patch / measured-motion.patch
git -C "$test_root/duck" apply "$evidence/$patch"
dotnet build "$project" -c Release
dotnet build "$evidence/Replay.csproj" -c Release \
    -p:BaselineDir="$test_root/base" -p:CandidateDir="$out"
replay="$evidence/bin/Release/net10.0/Replay.dll"
```

## 再生して比べる

両者に同じロボット撮影、問い合わせ時刻、速度指令を入れます。カメラを交互に処理し、欠測側はパケットを渡しつつ青0番の検出だけを空にします。速度の半到達は、連続2点で初めて目標の半分に達した時刻です。

```bash
# 補正を継続する案の比較。23,040系列。
dotnet "$replay" 5,9,12,20 0,50,90,150 2,5,7 971500 24 hold,release,slow,running,braking 0,13 offset > partial-a.csv
# 出力だけを補助する案、または整合条件を足した案。25,920系列。
dotnet "$replay" 6,11,15,18 0,45,75,105,160 1,3,6 517200 18 hold,release,fast,slow,running,braking 0,13 offset > partial-b.csv
# 44 ms悪化した1系列。phase=0、camera=0、offset=+4、seed=517208。
awk -F, 'NR==1 || ($1=="fast"&&$2==11&&$3==0&&$4==6&&$7==0&&$8==105&&$9==517208)' partial-b.csv
```

`blindSq0`、`blindSq1` は欠測中の平面速度誤差の二乗和です。条件ごとに二乗和を合計し、`blindCount` の合計で割って平方根を取ります。`gapXY0`、`gapXY1` も同様です。 `sustained0`、`sustained1` は基準と候補の半到達時刻です。`lateChanged` は主カメラ復帰2撮影間隔後以降の変更数です。

撮影をまとめる試験は `-p:ReplayKind=Grouped` をビルドに加えて、引数なしで実行します。位置・速度の二乗和は `v0/v1`、`x0/x1`、点数は `count`。それぞれ同じ方法で集計します。
