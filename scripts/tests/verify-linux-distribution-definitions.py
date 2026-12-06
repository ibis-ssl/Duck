#!/usr/bin/env python3
"""固定参照と実際のLinux発行出力の配布定義を照合する。"""
from __future__ import annotations
import argparse, hashlib, json, os, pathlib, re, sys

class ContractError(Exception):
    """配布定義または実発行出力が固定契約を満たさない場合の診断。"""

RUNTIME = "mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3"
ASPNET = "mcr.microsoft.com/dotnet/aspnet@sha256:8af87eba5e7cdafb1514d7388be287365da97c132509e84dfe252ffd552398ca"
APPS = {
 "RuntimeHost": {"dockerfile":"Tracker/Tracker.RuntimeHost/Dockerfile","output":"Tracker.RuntimeHost","assembly":"Tracker.RuntimeHost.dll","framework":"Microsoft.NETCore.App","base":RUNTIME,"static":["appsettings.json"]},
 "DebugHost": {"dockerfile":"Tracker/Tracker.DebugHost/Dockerfile","output":"Tracker.DebugHost","assembly":"Tracker.DebugHost.dll","framework":"Microsoft.AspNetCore.App","base":ASPNET,"static":["appsettings.json","wwwroot/app.css","wwwroot/favicon.png"]},
 "RefereeDriver.Host": {"dockerfile":"Testing/Duck.Testing.RefereeDriver.Host/Dockerfile","output":"Duck.Testing.RefereeDriver.Host","assembly":"Duck.Testing.RefereeDriver.Host.dll","framework":"Microsoft.AspNetCore.App","base":ASPNET,"static":[]},
}
# tag/index root values and descriptors are sourced from the preserved 04B2 metadata bundle and current verified pin evidence.
LOCK = {
"dotnet-runtime":("mcr.microsoft.com/dotnet/runtime:10.0","sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3","application/vnd.docker.distribution.manifest.list.v2+json",[("linux","amd64","sha256:1bac183f0f5e1b7dd58cf1083fa79e6310d47afe3ca5c9130c910ebba7720929"),("linux","arm/v7","sha256:0e7e2b03b5f3c3d0546c7d6141f1b75f682b0bac02d11a508a438991ee322b2d"),("linux","arm64","sha256:9aaf1ab716a4e15a7c8cf773bcf7638ae1b5114bccee5611ce371e1a043d2033")],[]),
"dotnet-aspnet":("mcr.microsoft.com/dotnet/aspnet:10.0","sha256:8af87eba5e7cdafb1514d7388be287365da97c132509e84dfe252ffd552398ca","application/vnd.docker.distribution.manifest.list.v2+json",[("linux","amd64","sha256:f879b8a9cb3f6694b8b0c9fa530eb0c39d8920db09c05a7edbd6c4c6c104ae1b"),("linux","arm/v7","sha256:e8be2c890668fb4b1d56484b10694c54e060fe362363d916f9847f374158a546"),("linux","arm64","sha256:3a05e37c371f358d2b5cb9687d9992171b34b8c9146c283bef865bdbd2c53c55")],[]),
"game-controller":("robocupssl/ssl-game-controller:latest","sha256:f407603f592d46c5d1e17b1505e3869e1e05de645933a69eba93833da132c98b","application/vnd.oci.image.index.v1+json",[("linux","amd64","sha256:2c0a03394c37541b6d4df8ec5f97207c70b6ddbe553e04bc4c049ffc58b02ef4"),("linux","arm64","sha256:b3ff2b88c1dbcaf7143348e9c9f3edd90fa2850d360aedbbed3761bf8437f3c1")],[("unknown","unknown","sha256:c16ebd4fe4cf2421d3d2427ec3dee665f4410046c02e03e48a12ab19f6a49cbc"),("unknown","unknown","sha256:a69ec86fc739adcb95d7faba9783ff0b05e71d8cb1b23b9831abaa85a8a9c926")]),
"sumatra":("tigersmannheim/sumatra:latest","sha256:9ad3f65410f1c33b5b00400390dd3fb85c35ba6d76500fa68b4d51b4c3cd90c1","application/vnd.docker.distribution.manifest.list.v2+json",[("linux","amd64","sha256:0c05451f26aeb21bffde4c3d6858b6f441bd6bfaf8286f0ecd799241cb1fbc6c"),("linux","arm64","sha256:e07efb360effb09dc716f37943f46f0ae9eb3569f0c5f9bf4c6be88599c0b5d0")],[]),
"ssl-log-recorder":("robocupssl/ssl-log-recorder:latest","sha256:907f2cd8d81cc09a5bf53a9801c2ed3af4d8eca5c9ee401d0badc35c30c75046","application/vnd.oci.image.index.v1+json",[("linux","amd64","sha256:d7ee410736512340602baa88f03762bfc3c5b590a3f91097e5b7e0bb45b7207b"),("linux","arm64","sha256:713143edc82f5cb9e1d9f3cc06442bfc671efd766cc1ab2efa34c5c5f2a3c700")],[("unknown","unknown","sha256:af38e3e74464ee26fe77111e9513e65135d6be267560b887908bcae10ced7d11"),("unknown","unknown","sha256:79a5536cf6196098c8f3c18d79cc205c037eba154046f5978b4d5d4f0542f263")]),
"autoref":("roboticserlangen/autoref:2025.1.0","sha256:de4f06a9bcfad524b3bae2015f92bb3fc3a209295eb668a34d5a0b329616bf68","application/vnd.oci.image.index.v1+json",[("linux","amd64","sha256:04067106660f5ff31d1ebe4db9b19b1078a2124db3adabae79f6c9d23fa99317"),("linux","arm64","sha256:3453c128d3242e5a6eabfae53ed5c9a6b9c5a384a8aa9e69e2e4e5d932420373")],[("unknown","unknown","sha256:223a37d53f2eaeac74c2d4d044175e9a496854f2936042d5b98495f8e69f0100"),("unknown","unknown","sha256:216845b29c6318850983b182fa12b25f53fba383f7452e0833dc4631f7b6a2b0")]),
"framework-simulator":("ghcr.io/ibis-ssl/framework-simulatorcli:latest","sha256:f505fcb144ca5fcadcbfa828c814df0262e3112f6038fdbccf4da10bae580f79","application/vnd.oci.image.index.v1+json",[("linux","amd64","sha256:9573c7cc1551868010218394147a719a9aefb70469df1a807e85dce0f9aa5554")],[("unknown","unknown","sha256:949c77e64a8fd15b3e2de0d7a1e7221821ef0dcbdf36fb424c2458ecba927d3d")]),
"crane":("ghcr.io/ibis-ssl/crane:scenario-develop","sha256:ac3f6d0e59968add4392771bba91bd265910a4d853944452eb2a805e78a363e4","application/vnd.oci.image.index.v1+json",[("linux","amd64","sha256:40435ed83e7a6c4f79a029fe576f1e3c771b38f5606377b4450668ef5dd4392b")],[("unknown","unknown","sha256:6f72a8e7738c0cae2a9161fe9292e428c937dbf96bb70dc5836cbe361d9359eb")]),
"orion-cm4-sim":("ghcr.io/ibis-ssl/orion-cm4-sim:d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a","sha256:aef193194cce7c1c3729ac344065945b3d92c0a7ccdca0d5036cc472a8bfa61a","application/vnd.oci.image.index.v1+json",[("linux","amd64","sha256:e67b773e8b1391d755ec93d4dce30af074481fe02c1cdca21754aa1273c6223b")],[("unknown","unknown","sha256:f07d687d6ce8bd2d6cbc07bbe0acf32553fa6aef5a73f9221f357c8d3622b7ba")]),
"tigers-auto-referee":("tigersmannheim/auto-referee:latest","sha256:e3571a2c10218522483d25261426681dd75a734f66c0c85877fec61481a158a3","application/vnd.docker.distribution.manifest.list.v2+json",[("linux","amd64","sha256:96dd8417c1fcf4025ee0a20c8210954068440991989587b68ecdea7d27db6b3d"),("linux","arm64","sha256:44a04b13702f196b079780fdf5d1b4485c4ff4ec48b6eed37afbfea9a589ab11")],[]),
}
MATCH_IMAGE_PINS = {
 "framework-simulator": "9573c7cc1551868010218394147a719a9aefb70469df1a807e85dce0f9aa5554",
 "game-controller": "2c0a03394c37541b6d4df8ec5f97207c70b6ddbe553e04bc4c049ffc58b02ef4",
 "orion-cm4-sim": "e67b773e8b1391d755ec93d4dce30af074481fe02c1cdca21754aa1273c6223b",
 "crane": "40435ed83e7a6c4f79a029fe576f1e3c771b38f5606377b4450668ef5dd4392b",
 "sumatra": "0c05451f26aeb21bffde4c3d6858b6f441bd6bfaf8286f0ecd799241cb1fbc6c",
 "tigers-auto-referee": "96dd8417c1fcf4025ee0a20c8210954068440991989587b68ecdea7d27db6b3d",
 "ssl-log-recorder": "d7ee410736512340602baa88f03762bfc3c5b590a3f91097e5b7e0bb45b7207b",
}
MATCH_IMAGE_PIN_CONSUMERS = {
 "framework-simulator": "simulatorContainer",
 "game-controller": "gameControllerContainer",
 "orion-cm4-sim": "standardCm4",
 "crane": "craneContainer",
 "sumatra": "tigers",
 "tigers-auto-referee": "autoRef",
 "ssl-log-recorder": "recorder",
}
LAUNCHER_MATCH_IMAGES = {
 "simulator": ("framework-simulator", '"ghcr.io/ibis-ssl/framework-simulatorcli:latest"'),
 "cm4-sim": ("orion-cm4-sim", '$"ghcr.io/ibis-ssl/orion-cm4-sim:{Cm4Tag}"'),
 "game-controller": ("game-controller", '"robocupssl/ssl-game-controller:latest"'),
 "crane": ("crane", '"ghcr.io/ibis-ssl/crane:scenario-develop"'),
 "tigers-blue": ("sumatra", '"tigersmannheim/sumatra:latest"'),
 "autoref-tigers": ("tigers-auto-referee", '"tigersmannheim/auto-referee:latest"'),
 "ssl-log-recorder": ("ssl-log-recorder", '"robocupssl/ssl-log-recorder:latest"'),
}
APPHOST_PROGRAM_FRAGMENTS = [
    # 比較専用の参照と既定値はProgram.csに残る。
    "tigersmannheim/sumatra:{tigersImageTag}",
    "roboticserlangen/autoref:{erForceImageTag}",
    'builder.Configuration["Testing:Comparison:TigersImageTag"] ?? (testingMode == "match" ? "latest" : "2025")',
    'builder.Configuration["Testing:Comparison:ErForceImageTag"] ?? "2025.1.0"',
    # 通常構成の既定値は実際の登録処理へ渡される。
    'builder.Configuration["Testing:Simulator:ImageTag"] ?? "a52b6bd"',
]
APPHOST_REGISTRATION_CALL = (
    "BaseSimulationResourceRegistration.Add(builder,newBaseSimulationRegistrationOptions("
    "simulatorIbisPort,simulatorImageTag,simulatorGeometry,simulatorRealism,"
    "simulatorIbisTeamColor,craneImageTag,cm4SimulatorImageTag,"
)
APPHOST_REGISTRATION_OPTION_ORDER = (
    "stringSimulatorImageTag,stringSimulatorGeometry,stringSimulatorRealism,"
    "stringSimulatorIbisTeamColor,stringCraneImageTag,stringCm4SimulatorImageTag,"
)
APPHOST_REGISTRATION_FRAGMENTS = [
    "internal sealed record BaseSimulationRegistrationOptions(",
    "string SimulatorImageTag,",
    "string CraneImageTag,",
    "string Cm4SimulatorImageTag,",
    'ghcr.io/ibis-ssl/framework-simulatorcli:{options.SimulatorImageTag}',
]

def parse_dockerfile(text: str) -> dict[str, list[list[str]]]:
    """固定範囲のDockerfile命令を解析する。"""
    result = {}
    for number, raw in enumerate(text.splitlines(),1):
        line=raw.strip()
        if not line or line.startswith("#"): continue
        match=re.match(r"^(FROM|WORKDIR|COPY|ENTRYPOINT)\s+(.+)$",line,re.I)
        if not match: raise ContractError(f"Dockerfile {number}行目に未対応命令があります: {line}")
        name,value=match.group(1).upper(),match.group(2).strip()
        if name=="ENTRYPOINT":
            try: args=json.loads(value)
            except json.JSONDecodeError as e: raise ContractError(f"Dockerfile {number}行目のENTRYPOINTがJSON配列ではありません") from e
            if not isinstance(args,list) or not all(isinstance(x,str) for x in args): raise ContractError("ENTRYPOINTは文字列配列でなければなりません")
        else: args=value.split()
        result.setdefault(name,[]).append(args)
    return result

def _check_lock(root: pathlib.Path, errors: list[str]) -> None:
    """固定10参照のtag、digest、媒体種別、platform descriptorを照合する。"""
    path=root/"Testing/Duck.Testing.AppHost/linux-image-lock.json"
    if not path.is_file(): errors.append(f"固定参照表がありません: {path}"); return
    try: data=json.loads(path.read_text(encoding="utf-8"))
    except (OSError,json.JSONDecodeError) as e: errors.append(f"固定参照表を読めません: {e}"); return
    images=data.get("images") if data.get("schemaVersion")==1 else None
    if not isinstance(images,dict): errors.append("固定参照表schemaVersion/imagesが不正です"); return
    if set(images)!=set(LOCK): errors.append(f"固定参照表のimage key集合が不一致です: {sorted(images)}")
    commits={"framework-simulator":"a52b6bdecd97a277544dd6f275afbf4483781e12","orion-cm4-sim":"d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a"}
    for key,(ref,digest,media,platforms,others) in LOCK.items():
        item=images.get(key)
        if not isinstance(item,dict): errors.append(f"固定参照がありません: {key}"); continue
        for field,want in (("reference",ref),("digest",digest),("mediaType",media)):
            if item.get(field)!=want: errors.append(f"{key}.{field}が固定値と一致しません")
        for field,want in (("platforms",platforms),("otherDescriptors",others)):
            rows=item.get(field)
            got=sorted((r.get("os"),r.get("architecture"),r.get("digest")) for r in rows if isinstance(r,dict)) if isinstance(rows,list) else None
            if got!=sorted(want): errors.append(f"{key}.{field}が保存metadataと一致しません")
        if key in commits and item.get("sourceCommit")!=commits[key]: errors.append(f"{key}.sourceCommitが公開workflow記録と一致しません")

    for key, digest in MATCH_IMAGE_PINS.items():
        item = images.get(key)
        rows = item.get("platforms", []) if isinstance(item, dict) else []
        amd64 = next((row for row in rows if isinstance(row, dict) and row.get("os") == "linux" and row.get("architecture") == "amd64"), None)
        if not isinstance(amd64, dict) or amd64.get("digest") != "sha256:" + digest:
            errors.append(f"{key}.linux/amd64 digest does not match the match-mode image pin")

def _check_app(root: pathlib.Path, publish: pathlib.Path, name: str, app: dict, errors: list[str]) -> None:
    """Dockerfileと同じCI実行で生成した実発行ディレクトリを照合する。"""
    path=root/app["dockerfile"]
    if not path.is_file(): errors.append(f"Dockerfileがありません: {path}")
    else:
        try: instructions=parse_dockerfile(path.read_text(encoding="utf-8"))
        except (OSError,ContractError) as e: errors.append(f"Dockerfileを解析できません: {path}: {e}"); instructions={}
        expected={"FROM":[[app["base"]]],"WORKDIR":[["/app"]],"COPY":[[".","/app"]],"ENTRYPOINT":[["dotnet",app["assembly"]]]}
        for command,want in expected.items():
            if instructions.get(command)!=want: errors.append(f"{name}の{command}が実publish契約と一致しません")
        if set(instructions)-set(expected): errors.append(f"{name}に固定契約外のDockerfile命令があります")
    output=publish/app["output"]
    paths=[app["assembly"],app["assembly"].replace(".dll",".deps.json"),app["assembly"].replace(".dll",".runtimeconfig.json")]+app["static"]
    for relative in paths:
        if not (output/relative).is_file(): errors.append(f"{name}の実発行出力にDocker context用ファイルがありません: {relative}")
    runtime=output/app["assembly"].replace(".dll",".runtimeconfig.json")
    if runtime.is_file():
        try:
            options=json.loads(runtime.read_text(encoding="utf-8")).get("runtimeOptions",{})
            frameworks=options.get("frameworks",[])
            if not frameworks and "framework" in options: frameworks=[options["framework"]]
            if not any(x.get("name")==app["framework"] and x.get("version","").startswith("10.0.") for x in frameworks): errors.append(f"{name}のruntimeconfigが{app['framework']} 10.0.xを要求しません")
            if "includedFrameworks" in options: errors.append(f"{name}はframework-dependent publishでなければなりません")
        except (OSError,json.JSONDecodeError) as e: errors.append(f"{name}のruntimeconfigを解析できません: {e}")


def _without_csharp_comments(source: str) -> str:
    """C#の文字列リテラルを保ったままline/block commentを除く。"""
    output = []
    index = 0
    in_string = False
    verbatim = False
    while index < len(source):
        char = source[index]
        if in_string:
            output.append(char)
            if verbatim and char == '"' and index + 1 < len(source) and source[index + 1] == '"':
                output.append('"')
                index += 2
                continue
            if char == '"' and (verbatim or index == 0 or source[index - 1] != "\\"):
                in_string = False
            index += 1
            continue
        if char == '@' and index + 1 < len(source) and source[index + 1] == '"':
            output.extend((char, '"'))
            in_string = True
            verbatim = True
            index += 2
            continue
        if char == '"':
            output.append(char)
            in_string = True
            verbatim = False
            index += 1
            continue
        if source.startswith("//", index):
            newline = source.find("\n", index)
            if newline < 0:
                break
            output.append("\n")
            index = newline + 1
            continue
        if source.startswith("/*", index):
            end = source.find("*/", index + 2)
            if end < 0:
                break
            output.extend("\n" for char in source[index:end + 2] if char == "\n")
            index = end + 2
            continue
        output.append(char)
        index += 1
    return "".join(output)


def _selected_match_digest(argument: str) -> str | None:
    """WithImageSHA256 引数が採用する match 側 digest を返す。"""
    direct = re.fullmatch(r'\s*"([^"]*)"\s*', argument)
    if direct is not None:
        return direct.group(1)
    conditional = re.fullmatch(
        r'\s*options\s*\.\s*MatchMode\s*\?\s*"([^"]*)"\s*:\s*"([^"]*)"\s*',
        argument,
    )
    if conditional is not None:
        return conditional.group(1)
    return None

def _check_apphost_definitions(repo_root: pathlib.Path, errors: list[str]) -> None:
    """Program.csから実登録処理まで固定image既定値の接続を検査する。"""
    program_path = repo_root / "Testing/Duck.Testing.AppHost/Program.cs"
    registration_path = repo_root / "Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs"
    shared_images_path = repo_root / "scripts/start-duck-simulation.cs"
    try:
        program = program_path.read_text(encoding="utf-8")
    except OSError as e:
        errors.append(f"AppHost Program.csを読めません: {e}")
        return
    try:
        registration = registration_path.read_text(encoding="utf-8")
    except OSError as e:
        errors.append(f"共通登録処理を読めません: {e}")
        return

    try:
        shared_images = shared_images_path.read_text(encoding="utf-8-sig")
    except OSError as e:
        errors.append(f"共通固定image定義を読めません: {e}")
        return

    code_program = _without_csharp_comments(program)
    code_registration = _without_csharp_comments(registration)
    code_shared_images = _without_csharp_comments(shared_images)
    compact_program = re.sub(r"\s+", "", code_program)
    compact_registration = re.sub(r"\s+", "", code_registration)
    for fragment in APPHOST_PROGRAM_FRAGMENTS:
        if fragment not in code_program:
            errors.append(f"Program.csの固定AppHost参照がありません: {fragment}")
    fixed_defaults = {
        # Standard match selects scenario-develop directly; base and Windows
        # diagnosis use the shared fixed CraneTag.
        "CraneTag": "scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d",
        "Cm4Tag": "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a",
        "GameControllerReference": "robocupssl/ssl-game-controller:3.20.3",
    }
    class_match = re.search(r"\bclass\s+FixedMatchDocker\b[^\{]*\{", code_shared_images)
    if class_match is None:
        errors.append("リンクされたFixedMatchDockerクラスがありません")
        fixed_body = ""
    else:
        depth = 1
        end = class_match.end()
        while end < len(code_shared_images) and depth:
            depth += (code_shared_images[end] == "{") - (code_shared_images[end] == "}")
            end += 1
        fixed_body = code_shared_images[class_match.end():end - 1]
    for name, expected in fixed_defaults.items():
        declarations = re.findall(rf"\b(?:internal|private|public|protected)?\s*const\s+string\s+{name}\s*=\s*\"([^\"]*)\"\s*;", fixed_body)
        if declarations != [expected]:
            errors.append(f"FixedMatchDocker.{name} must have exactly one fixed value {expected!r}")

    expected_program = [
        'builder.Configuration["Testing:Crane:ImageTag"]??(testingMode=="match"?"scenario-develop":FixedMatchDocker.CraneTag)',
        'builder.Configuration["Testing:Cm4Sim:ImageTag"]??FixedMatchDocker.Cm4Tag;',
    ]
    for expression in expected_program:
        if expression not in compact_program:
            errors.append(f"Program.csの固定image参照式がありません: {expression}")
    expected_match_crane_tag = LOCK["crane"][0].rsplit(":", 1)[1]
    match_crane = re.search(
        r'builder\.Configuration\["Testing:Crane:ImageTag"\]\?\?\(testingMode=="match"\?"([^"]+)":[^)]*\)',
        compact_program)
    if match_crane is None or match_crane.group(1) != expected_match_crane_tag:
        errors.append(f"Program.csのmatch Crane image reference must match linux-image-lock.json: {expected_match_crane_tag}")
    required_registration_expressions = {
        'ghcr.io/ibis-ssl/crane:{options.CraneImageTag}': 1,
        'ghcr.io/ibis-ssl/orion-cm4-sim:{options.Cm4SimulatorImageTag}': 1,
        'options.MatchMode ? "robocupssl/ssl-game-controller:latest" : FixedMatchDocker.GameControllerReference': 3,
    }
    for expression, count in required_registration_expressions.items():
        actual_count = code_registration.count(expression)
        if actual_count != count:
            errors.append(f"共通登録処理のimage参照式の数が不一致です: {expression} expected={count} actual={actual_count}")
    if APPHOST_REGISTRATION_CALL not in compact_program:
        errors.append("Program.csから共通登録処理へのimage tag引数接続が一致しません")
    if APPHOST_REGISTRATION_OPTION_ORDER not in compact_registration:
        errors.append("共通登録処理のimage tag option順がProgram.csと一致しません")
    for fragment in APPHOST_REGISTRATION_FRAGMENTS:
        if fragment not in code_registration:
            errors.append(f"共通登録処理の固定image参照がありません: {fragment}")


    for service, (lock_key, reference_expression) in LAUNCHER_MATCH_IMAGES.items():
        lock_reference, lock_digest, _, platforms, _ = LOCK[lock_key]
        reference_root = lock_reference.rsplit(":", 1)[0]
        expected_pinned_reference = f"{reference_root}@{lock_digest}"
        amd64 = [row[2] for row in platforms if row[:2] == ("linux", "amd64")]
        body_match = re.search(r"\bStandardMatchImages\s*\{\s*get;\s*\}\s*=\s*\[(.*?)\];", code_shared_images, re.DOTALL)
        if body_match is None:
            errors.append("固定ランチャー画像カタログのStandardMatchImages宣言がありません")
            break
        entries = re.findall(
            rf'new\(\s*"{re.escape(service)}"\s*,\s*([^,\n]+?)\s*,\s*"([^"]+)"\s*,\s*"(sha256:[0-9a-f]{{64}})"\s*\)',
            body_match.group(1), re.DOTALL)
        if len(entries) != 1:
            errors.append(f"ランチャー固定画像 {service} の登録数が不一致です: expected=1 actual={len(entries)}")
            continue
        actual_reference, actual_pinned_reference, actual_platform_digest = (part.strip() for part in entries[0])
        if actual_reference != reference_expression or actual_pinned_reference != expected_pinned_reference:
            errors.append(f"ランチャー固定画像 {service} の参照がlinux-image-lock.jsonと対応しません")
        if len(amd64) != 1 or actual_platform_digest != amd64[0]:
            errors.append(f"ランチャー固定画像 {service} のlinux/amd64 digestがlinux-image-lock.jsonと一致しません")

    for lock_key, digest in MATCH_IMAGE_PINS.items():
        consumer = MATCH_IMAGE_PIN_CONSUMERS[lock_key]
        if lock_key in {"framework-simulator", "game-controller"}:
            calls = re.findall(
                rf'if\s*\(\s*options\s*\.\s*MatchMode\s*\)\s*\{{?\s*{consumer}\s*\.\s*WithImageSHA256\s*\((.*?)\)',
                code_registration, re.DOTALL)
        elif lock_key in {"crane", "orion-cm4-sim"}:
            calls = re.findall(
                rf'if\s*\(\s*options\s*\.\s*MatchMode\s*\)\s*\{{?\s*{consumer}\s*\.\s*WithImageSHA256\s*\((.*?)\)',
                code_registration, re.DOTALL)
        else:
            calls = re.findall(rf"\b{consumer}\s*\.\s*WithImageSHA256\s*\((.*?)\)", code_registration, re.DOTALL)
        actual_match_digest = _selected_match_digest(calls[0]) if len(calls) == 1 else None
        if actual_match_digest != digest:
            errors.append(f"{lock_key} match-mode image digest pin is not bound to {consumer}.WithImageSHA256 in BaseSimulationResourceRegistration.cs: {digest}")

def verify_contract(repo_root: pathlib.Path, publish_root: pathlib.Path) -> None:
    """固定供給表、AppHostの既定参照、3つの実発行物を検証する。"""
    errors=[]
    _check_lock(repo_root,errors)
    _check_apphost_definitions(repo_root, errors)
    for name,app in APPS.items(): _check_app(repo_root,publish_root,name,app,errors)
    if errors: raise ContractError("\n".join("- "+e for e in errors))

def _check_cm4_helper_publish_output(publish_root: pathlib.Path, native_helper: pathlib.Path, errors: list[str]) -> None:
    """AppHost公開物に既存Linuxビルドと同じ補助実行物があることを確認する。"""
    published_helper = publish_root / "Duck.Testing.AppHost" / "cm4-transport-control"
    if not native_helper.is_file():
        errors.append(f"CM4 transport helper build output is missing: {native_helper}")
        return
    if not published_helper.is_file():
        errors.append(f"CM4 transport helper is missing from the AppHost publish output: {published_helper}")
        return
    native_hash = hashlib.sha256(native_helper.read_bytes()).hexdigest()
    published_hash = hashlib.sha256(published_helper.read_bytes()).hexdigest()
    if native_hash != published_hash:
        errors.append("CM4 transport helper in AppHost publish output differs from the statically verified Linux build.")
    if os.name == "posix" and not os.access(published_helper, os.X_OK):
        errors.append("CM4 transport helper in AppHost publish output is not executable.")

def main() -> int:
    """CIが作ったpublish rootを検証し違反を終了コード1で報告する。"""
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo-root",type=pathlib.Path,required=True)
    parser.add_argument("--publish-root",type=pathlib.Path,required=True)
    parser.add_argument("--native-helper",type=pathlib.Path,required=True)
    args=parser.parse_args()
    try:
        verify_contract(args.repo_root,args.publish_root)
        errors=[]
        _check_cm4_helper_publish_output(args.publish_root,args.native_helper,errors)
        if errors: raise ContractError("\n".join("- "+error for error in errors))
    except ContractError as e: print(str(e),file=sys.stderr); return 1
    print("固定参照、AppHost宣言、3つの管理対象出力、CM4補助実行物の同一性を確認しました。")
    return 0
if __name__=="__main__": raise SystemExit(main())
