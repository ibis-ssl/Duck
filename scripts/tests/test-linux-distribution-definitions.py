#!/usr/bin/env python3
"""Linux配布定義検査器の固定命令と発行出力契約を検証する。"""
from __future__ import annotations
import importlib.util,json,pathlib,tempfile,unittest
p=pathlib.Path(__file__).with_name("verify-linux-distribution-definitions.py")
s=importlib.util.spec_from_file_location("distribution_definitions",p)
assert s and s.loader
m=importlib.util.module_from_spec(s); s.loader.exec_module(m)

class ParserTests(unittest.TestCase):
 def test_parses_digest_copy_and_entrypoint(self):
  parsed=m.parse_dockerfile('FROM image@sha256:'+'a'*64+'\nWORKDIR /app\nCOPY . /app\nENTRYPOINT ["dotnet","App.dll"]\n')
  self.assertEqual(parsed["COPY"],[[".","/app"]]); self.assertEqual(parsed["ENTRYPOINT"],[["dotnet","App.dll"]])
 def test_rejects_bad_entrypoint(self):
  with self.assertRaises(m.ContractError): m.parse_dockerfile("ENTRYPOINT dotnet App.dll\n")
 def test_rejects_unmodeled_instruction(self):
  with self.assertRaises(m.ContractError): m.parse_dockerfile("RUN echo bad\n")

class PublishContractTests(unittest.TestCase):
 def setUp(self):
  self.tmp=tempfile.TemporaryDirectory(); self.root=pathlib.Path(self.tmp.name); self.pub=self.root/"publish"; self.pub.mkdir()
  apphost=self.root/"Testing/Duck.Testing.AppHost"; apphost.mkdir(parents=True)
  apphost.joinpath("Program.cs").write_text("\n".join(m.APPHOST_PROGRAM_FRAGMENTS+[
   m.APPHOST_REGISTRATION_CALL,
   'builder.Configuration["Testing:Crane:ImageTag"] ?? (testingMode == "match" ? "scenario-develop" : FixedMatchDocker.CraneTag)',
   'var cm4SimulatorImageTag = builder.Configuration["Testing:Cm4Sim:ImageTag"] ?? windowsImages?.Cm4 ?? FixedMatchDocker.Cm4Tag;',
  ]),encoding="utf-8")
  shared=self.root/"scripts"; shared.mkdir()
  shared.joinpath("start-duck-simulation.cs").write_text('internal static class FixedMatchDocker { internal const string CraneTag = "scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d"; internal const string Cm4Tag = "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a"; internal const string GameControllerReference = "robocupssl/ssl-game-controller:3.20.3"; }',encoding="utf-8")
  launcher_images=[
   ("simulator",'"ghcr.io/ibis-ssl/framework-simulatorcli:latest"',"framework-simulator"),
   ("cm4-sim",'$"ghcr.io/ibis-ssl/orion-cm4-sim:{Cm4Tag}"',"orion-cm4-sim"),
   ("game-controller",'"robocupssl/ssl-game-controller:latest"',"game-controller"),
   ("crane",'"ghcr.io/ibis-ssl/crane:scenario-develop"',"crane"),
   ("tigers-blue",'"tigersmannheim/sumatra:latest"',"sumatra"),
   ("autoref-tigers",'"tigersmannheim/auto-referee:latest"',"tigers-auto-referee"),
   ("ssl-log-recorder",'"robocupssl/ssl-log-recorder:latest"',"ssl-log-recorder"),
  ]
  image_fragments=[]
  for service,reference,key in launcher_images:
   root_ref,digest,_,platforms,_=m.LOCK[key]
   amd64=next(row[2] for row in platforms if row[:2]==("linux","amd64"))
   image_fragments.append(f'new("{service}",{reference},"{root_ref.split(":")[0]}@{digest}","{amd64}")')
  shared.joinpath("start-duck-simulation.cs").write_text(
   'internal static class FixedMatchDocker { internal const string CraneTag = "scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d"; internal const string Cm4Tag = "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a"; internal const string GameControllerReference = "robocupssl/ssl-game-controller:3.20.3"; internal static object[] StandardMatchImages { get; } = [ '+', '.join(image_fragments)+' ]; }',encoding="utf-8")
  match_pin_fragments=[]
  for key,digest in m.MATCH_IMAGE_PINS.items():
   consumer=m.MATCH_IMAGE_PIN_CONSUMERS[key]
   argument=f'options.MatchMode ? "{digest}" : "34d74deee2140e9fc2b8549f156422ccc2213969e33463ed23444543c6b120d7"' if key=="tigers-auto-referee" else f'"{digest}"'
   call=f'{consumer}.WithImageSHA256({argument})'
   gate="PreparedDockerMatch" if key=="orion-cm4-sim" else "MatchMode"
   match_pin_fragments.append(f'if(options.{gate}){call}' if key in {"framework-simulator","game-controller","crane","orion-cm4-sim"} else call)
  apphost.joinpath("BaseSimulationResourceRegistration.cs").write_text("\n".join(["internal sealed record BaseSimulationRegistrationOptions(",m.APPHOST_REGISTRATION_OPTION_ORDER,*m.APPHOST_REGISTRATION_FRAGMENTS,'options.MatchMode ? "robocupssl/ssl-game-controller:latest" : FixedMatchDocker.GameControllerReference',
   'ghcr.io/ibis-ssl/crane:{options.CraneImageTag}',
   'ghcr.io/ibis-ssl/orion-cm4-sim:{options.Cm4SimulatorImageTag}',
   'options.MatchMode ? "robocupssl/ssl-game-controller:latest" : FixedMatchDocker.GameControllerReference',
   'options.MatchMode ? "robocupssl/ssl-game-controller:latest" : FixedMatchDocker.GameControllerReference',
   *match_pin_fragments]),encoding="utf-8")
  images={}
  commits={"framework-simulator":"a52b6bdecd97a277544dd6f275afbf4483781e12","orion-cm4-sim":"d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a"}
  for key,(ref,digest,media,plats,others) in m.LOCK.items():
   images[key]={"reference":ref,"digest":digest,"mediaType":media,"platforms":[{"os":o,"architecture":a,"digest":d} for o,a,d in plats],"otherDescriptors":[{"os":o,"architecture":a,"digest":d} for o,a,d in others]}
   if key in commits: images[key]["sourceCommit"]=commits[key]
  apphost.joinpath("linux-image-lock.json").write_text(json.dumps({"schemaVersion":1,"images":images}),encoding="utf-8")
  for app in m.APPS.values():
   df=self.root/app["dockerfile"]; df.parent.mkdir(parents=True,exist_ok=True)
   df.write_text(f'FROM {app["base"]}\nWORKDIR /app\nCOPY . /app\nENTRYPOINT ["dotnet","{app["assembly"]}"]\n',encoding="utf-8")
   out=self.pub/app["output"]; out.mkdir()
   for rel in [app["assembly"],app["assembly"].replace(".dll",".deps.json"),app["assembly"].replace(".dll",".runtimeconfig.json")]+app["static"]:
    f=out/rel; f.parent.mkdir(parents=True,exist_ok=True)
    if rel.endswith("runtimeconfig.json"): f.write_text(json.dumps({"runtimeOptions":{"framework":{"name":app["framework"],"version":"10.0.0"}}}),encoding="utf-8")
    else: f.write_bytes(b"fixture")
 def tearDown(self): self.tmp.cleanup()
 def _cm4_helper_paths(self):
  source=self.root/"native/cm4-transport-control"; source.parent.mkdir(parents=True,exist_ok=True); source.write_bytes(b"static-cm4-helper")
  output=self.pub/"Duck.Testing.AppHost/cm4-transport-control"; output.parent.mkdir(parents=True,exist_ok=True); output.write_bytes(source.read_bytes()); output.chmod(0o755)
  return source,output
 def test_accepts_the_same_cm4_helper_in_apphost_publish_output(self):
  source,_=self._cm4_helper_paths(); errors=[]
  m._check_cm4_helper_publish_output(self.pub,source,errors)
  self.assertEqual(errors,[])
 def test_rejects_a_missing_cm4_helper_publish_output(self):
  source,_=self._cm4_helper_paths(); (self.pub/"Duck.Testing.AppHost/cm4-transport-control").unlink(); errors=[]
  m._check_cm4_helper_publish_output(self.pub,source,errors)
  self.assertTrue(any("missing from the AppHost publish output" in error for error in errors))
 def test_rejects_different_cm4_helper_publish_bytes(self):
  source,output=self._cm4_helper_paths(); output.write_bytes(b"different-helper"); errors=[]
  m._check_cm4_helper_publish_output(self.pub,source,errors)
  self.assertTrue(any("differs from the statically verified Linux build" in error for error in errors))
 def test_real_apphost_defaults_match_the_fixed_catalog(self):
  errors=[]
  m._check_apphost_definitions(p.parents[2],errors)
  self.assertEqual(errors,[])
 def test_rejects_program_default_tag_mutation(self):
  actual=self.root/"Testing/Duck.Testing.AppHost/Program.cs"
  source=actual.read_text(encoding="utf-8")
  actual.write_text(source.replace('Testing:Simulator:ImageTag"] ?? "a52b6bd"','Testing:Simulator:ImageTag"] ?? "latest"'),encoding="utf-8")
  errors=[]
  m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("Testing:Simulator:ImageTag" in error for error in errors))
 def test_rejects_nonfixed_cm4_fallback_with_valid_windows_image(self):
  actual=self.root/"Testing/Duck.Testing.AppHost/Program.cs"
  source=actual.read_text(encoding="utf-8")
  actual.write_text(source.replace('windowsImages?.Cm4 ?? FixedMatchDocker.Cm4Tag;', 'windowsImages?.Cm4 ?? "latest";'),encoding="utf-8")
  errors=[]
  m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("Testing:Cm4Sim:ImageTag" in error for error in errors), errors)
 def test_rejects_registration_image_mutation(self):
  actual=self.root/"Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs"
  source=actual.read_text(encoding="utf-8")
  actual.write_text(source.replace('ghcr.io/ibis-ssl/framework-simulatorcli:{options.SimulatorImageTag}','ghcr.io/ibis-ssl/framework-simulatorcli:latest'),encoding="utf-8")
  errors=[]
  m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any('framework-simulatorcli:{options.SimulatorImageTag}' in error for error in errors))
 def test_rejects_crane_tag_mutation_used_by_base_and_windows_diagnostic(self):
  actual=self.root/"scripts/start-duck-simulation.cs"
  source=actual.read_text(encoding="utf-8")
  actual.write_text(source.replace('CraneTag = "scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d"','CraneTag = "latest"'),encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("FixedMatchDocker.CraneTag" in error for error in errors), errors)
 def test_rejects_wrong_selected_match_crane_tag_despite_valid_base_default(self):
  actual=self.root/"Testing/Duck.Testing.AppHost/Program.cs"
  source=actual.read_text(encoding="utf-8")
  actual.write_text(source.replace('testingMode == "match" ? "scenario-develop" : FixedMatchDocker.CraneTag',
                                   'testingMode == "match" ? FixedMatchDocker.CraneTag : FixedMatchDocker.CraneTag'),encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("match Crane image reference" in error for error in errors), errors)
 def test_rejects_selected_match_crane_reference_equal_to_unselected_base_tag(self):
  actual=self.root/"scripts/start-duck-simulation.cs"
  source=actual.read_text(encoding="utf-8")
  source=source.replace('new("crane","ghcr.io/ibis-ssl/crane:scenario-develop"',
                        'new("crane","ghcr.io/ibis-ssl/crane:scenario-4063cd31cd5b11b1cc919003907f5f4c527b252d"',1)
  actual.write_text(source,encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("ランチャー固定画像 crane" in error for error in errors), errors)
 def test_rejects_wrong_selected_match_cm4_reference_with_valid_fixed_tag(self):
  actual=self.root/"scripts/start-duck-simulation.cs"
  source=actual.read_text(encoding="utf-8")
  actual.write_text(source.replace('new("cm4-sim",$"ghcr.io/ibis-ssl/orion-cm4-sim:{Cm4Tag}"',
                                   'new("cm4-sim","ghcr.io/ibis-ssl/orion-cm4-sim:latest"',1),encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("ランチャー固定画像 cm4-sim" in error for error in errors), errors)
 def test_rejects_shared_cm4_tag_mutation(self):
  actual=self.root/"scripts/start-duck-simulation.cs"
  source=actual.read_text(encoding="utf-8")
  actual.write_text(source.replace('Cm4Tag = "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a"','Cm4Tag = "latest"'),encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("FixedMatchDocker.Cm4Tag" in error for error in errors))
 def test_rejects_fixed_tag_with_trailing_space(self):
  actual=self.root/"scripts/start-duck-simulation.cs"
  source=actual.read_text(encoding="utf-8")
  actual.write_text(source.replace('Cm4Tag = "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a"','Cm4Tag = "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a "'),encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("FixedMatchDocker.Cm4Tag" in error for error in errors))
 def test_ignores_valid_constants_in_comments_before_linked_class(self):
  actual=self.root/"scripts/start-duck-simulation.cs"
  source=actual.read_text(encoding="utf-8")
  source='// internal const string Cm4Tag = "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a";\n' + source.replace('internal const string Cm4Tag = "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a";', 'internal const string Cm4Tag = "wrong";')
  actual.write_text(source,encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("FixedMatchDocker.Cm4Tag" in error for error in errors))
 def test_ignores_game_controller_registration_expressions_in_comments(self):
  actual=self.root/"Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs"
  source=actual.read_text(encoding="utf-8")
  correct='options.MatchMode ? "robocupssl/ssl-game-controller:latest" : FixedMatchDocker.GameControllerReference'
  # Keep the intended expression as a comment beside one bad registration.
  source=source.replace(correct, '"robocupssl/ssl-game-controller:latest" // ' + correct, 1)
  actual.write_text(source,encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("image参照式の数が不一致" in error for error in errors))
 def test_rejects_decoy_fixed_constants_outside_linked_class(self):
  actual=self.root/"scripts/start-duck-simulation.cs"
  source=actual.read_text(encoding="utf-8")
  source=source.replace('internal const string Cm4Tag = "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a";', 'internal const string Cm4Tag = "wrong";')
  source += '\nclass Decoy { internal const string Cm4Tag = "d7a2e07c47cf09c6d359e391f1cf2828f4fe7f5a"; }'
  actual.write_text(source,encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("FixedMatchDocker.Cm4Tag" in error for error in errors))
 def test_rejects_one_wrong_game_controller_registration(self):
  actual=self.root/"Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs"
  source=actual.read_text(encoding="utf-8")
  source=source.replace('options.MatchMode ? "robocupssl/ssl-game-controller:latest" : FixedMatchDocker.GameControllerReference', '"robocupssl/ssl-game-controller:latest"', 1)
  actual.write_text(source,encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("image参照式の数が不一致" in error for error in errors))
 def test_rejects_shared_game_controller_reference_mutation(self):
  actual=self.root/"scripts/start-duck-simulation.cs"
  source=actual.read_text(encoding="utf-8")
  actual.write_text(source.replace('GameControllerReference = "robocupssl/ssl-game-controller:3.20.3"','GameControllerReference = "robocupssl/ssl-game-controller:latest"'),encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("FixedMatchDocker.GameControllerReference" in error for error in errors))
 def test_rejects_misbound_registration_tag(self):
  actual=self.root/"Testing/Duck.Testing.AppHost/Program.cs"
  source=actual.read_text(encoding="utf-8")
  actual.write_text(source.replace("simulatorIbisTeamColor,craneImageTag,cm4SimulatorImageTag,","simulatorIbisTeamColor,cm4SimulatorImageTag,craneImageTag,"),encoding="utf-8")
  errors=[]
  m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("image tag引数接続" in error for error in errors))
 def test_rejects_disconnected_registration_consumer(self):
  actual=self.root/"Testing/Duck.Testing.AppHost/Program.cs"
  source=actual.read_text(encoding="utf-8")
  actual.write_text(source.replace("BaseSimulationResourceRegistration.Add(","BaseSimulationResourceRegistration.Detached("),encoding="utf-8")
  errors=[]
  m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("image tag引数接続" in error for error in errors))
 def test_accepts_fixed_definition_and_real_publish_contract(self): m.verify_contract(self.root,self.pub)
 def test_missing_reference_lock_is_reported(self):
  (self.root/"Testing/Duck.Testing.AppHost/linux-image-lock.json").unlink()
  with self.assertRaisesRegex(m.ContractError,"固定参照表がありません"): m.verify_contract(self.root,self.pub)
 def test_missing_dockerfile_is_reported(self):
  (self.root/m.APPS["RuntimeHost"]["dockerfile"]).unlink()
  with self.assertRaisesRegex(m.ContractError,"Dockerfileがありません"): m.verify_contract(self.root,self.pub)
 def test_floating_base_is_rejected(self):
  p=self.root/m.APPS["RuntimeHost"]["dockerfile"]; p.write_text(p.read_text().replace(m.RUNTIME,"mcr.microsoft.com/dotnet/runtime:10.0"),encoding="utf-8")
  with self.assertRaisesRegex(m.ContractError,"FROM"): m.verify_contract(self.root,self.pub)
 def test_referee_driver_requires_aspnet_base(self):
  p=self.root/m.APPS["RefereeDriver.Host"]["dockerfile"]; p.write_text(p.read_text().replace(m.ASPNET,m.RUNTIME),encoding="utf-8")
  with self.assertRaisesRegex(m.ContractError,"FROM"): m.verify_contract(self.root,self.pub)
 def test_copy_must_use_the_actual_publish_context(self):
  p=self.root/m.APPS["DebugHost"]["dockerfile"]; p.write_text(p.read_text().replace("COPY . /app","COPY ./bin /app"),encoding="utf-8")
  with self.assertRaisesRegex(m.ContractError,"COPY"): m.verify_contract(self.root,self.pub)
 def test_apphost_reference_and_lock_tag_must_match(self):
  p=self.root/"Testing/Duck.Testing.AppHost/linux-image-lock.json"; data=json.loads(p.read_text()); data["images"]["sumatra"]["reference"]="tigersmannheim/sumatra:2025"; p.write_text(json.dumps(data),encoding="utf-8")
  with self.assertRaisesRegex(m.ContractError,"sumatra.reference"): m.verify_contract(self.root,self.pub)
 def test_match_image_platform_digest_must_match_runtime_pin(self):
  p=self.root/"Testing/Duck.Testing.AppHost/linux-image-lock.json"; data=json.loads(p.read_text())
  data["images"]["crane"]["platforms"][0]["digest"]="sha256:"+"0"*64; p.write_text(json.dumps(data),encoding="utf-8")
  with self.assertRaisesRegex(m.ContractError,"crane.linux/amd64 digest"): m.verify_contract(self.root,self.pub)
 def test_match_image_pin_must_be_present_in_apphost_registration(self):
  p=self.root/"Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs"; source=p.read_text(encoding="utf-8")
  p.write_text(source.replace(m.MATCH_IMAGE_PINS["crane"],"0"*64),encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("crane match-mode image digest pin" in error for error in errors))
 def test_rejects_reversed_standard_match_simulator_digest_branch(self):
  p=self.root/"Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs"; source=p.read_text(encoding="utf-8")
  digest=m.MATCH_IMAGE_PINS["framework-simulator"]
  source=source.replace(f'if(options.MatchMode)simulatorContainer.WithImageSHA256("{digest}")',
                        f'if(!options.MatchMode)simulatorContainer.WithImageSHA256("{digest}")',1)
  p.write_text(source,encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("framework-simulator match-mode image digest pin" in error for error in errors), errors)
 def test_rejects_reversed_standard_match_game_controller_digest_branch(self):
  p=self.root/"Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs"; source=p.read_text(encoding="utf-8")
  digest=m.MATCH_IMAGE_PINS["game-controller"]
  source=source.replace(f'if(options.MatchMode)gameControllerContainer.WithImageSHA256("{digest}")',
                        f'if(!options.MatchMode)gameControllerContainer.WithImageSHA256("{digest}")',1)
  p.write_text(source,encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("game-controller match-mode image digest pin" in error for error in errors), errors)
 def test_rejects_wrong_crane_registration_digest_with_correct_comment_decoy(self):
  p=self.root/"Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs"; source=p.read_text(encoding="utf-8")
  digest=m.MATCH_IMAGE_PINS["crane"]
  source=source.replace(f'.WithImageSHA256("{digest}")',f'.WithImageSHA256("wrong") /* .WithImageSHA256("{digest}") */',1)
  p.write_text(source,encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("crane" in error and "digest pin" in error for error in errors))
 def test_rejects_wrong_cm4_dcp_digest_with_correct_comment_decoy(self):
  p=self.root/"Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs"; source=p.read_text(encoding="utf-8")
  digest=m.MATCH_IMAGE_PINS["orion-cm4-sim"]
  source=source.replace(f'if(options.PreparedDockerMatch)standardCm4.WithImageSHA256("{digest}")',f'if(options.PreparedDockerMatch)standardCm4.WithImageSHA256("wrong") /* if(options.PreparedDockerMatch)standardCm4.WithImageSHA256("{digest}") */',1)
  p.write_text(source,encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertEqual(1,len(errors),errors)
  self.assertTrue(any("orion-cm4-sim" in error and "digest pin" in error for error in errors))
 def test_rejects_wrong_match_crane_digest_even_when_unselected_digest_is_correct(self):
  p=self.root/"Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs"; source=p.read_text(encoding="utf-8")
  digest=m.MATCH_IMAGE_PINS["crane"]
  bad_digest="0"*64
  source=source.replace(f'craneContainer.WithImageSHA256("{digest}")',
                        f'craneContainer.WithImageSHA256(options.MatchMode ? "{bad_digest}" : "{digest}")',1)
  p.write_text(source,encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("crane match-mode image digest pin" in error for error in errors), errors)
 def test_rejects_wrong_match_cm4_digest_even_when_unselected_digest_is_correct(self):
  p=self.root/"Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs"; source=p.read_text(encoding="utf-8")
  digest=m.MATCH_IMAGE_PINS["orion-cm4-sim"]
  bad_digest="0"*64
  source=source.replace(f'if(options.PreparedDockerMatch)standardCm4.WithImageSHA256("{digest}")',
                        f'if(options.PreparedDockerMatch)standardCm4.WithImageSHA256(options.MatchMode ? "{bad_digest}" : "{digest}")',1)
  p.write_text(source,encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertEqual(1,len(errors),errors)
  self.assertTrue(any("orion-cm4-sim match-mode image digest pin" in error for error in errors), errors)
 def test_rejects_trailing_space_in_selected_match_crane_digest(self):
  p=self.root/"Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs"; source=p.read_text(encoding="utf-8")
  digest=m.MATCH_IMAGE_PINS["crane"]
  source=source.replace(f'craneContainer.WithImageSHA256("{digest}")',
                        f'craneContainer.WithImageSHA256(options.MatchMode ? "{digest} " : "{digest}")',1)
  p.write_text(source,encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("crane match-mode image digest pin" in error for error in errors), errors)
 def test_rejects_trailing_space_in_selected_match_cm4_digest(self):
  p=self.root/"Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs"; source=p.read_text(encoding="utf-8")
  digest=m.MATCH_IMAGE_PINS["orion-cm4-sim"]
  source=source.replace(f'if(options.PreparedDockerMatch)standardCm4.WithImageSHA256("{digest}")',
                        f'if(options.PreparedDockerMatch)standardCm4.WithImageSHA256(options.MatchMode ? "{digest} " : "{digest}")',1)
  p.write_text(source,encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertEqual(1,len(errors),errors)
  self.assertTrue(any("orion-cm4-sim match-mode image digest pin" in error for error in errors), errors)
 def test_match_digest_selection_ignores_unselected_crane_and_cm4_values(self):
  p=self.root/"Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs"; source=p.read_text(encoding="utf-8")
  crane=m.MATCH_IMAGE_PINS["crane"]
  cm4=m.MATCH_IMAGE_PINS["orion-cm4-sim"]
  bad_digest="0"*64
  source=source.replace(f'craneContainer.WithImageSHA256("{crane}")',
                        f'craneContainer.WithImageSHA256(options.MatchMode ? "{crane}" : "{bad_digest}")',1)
  source=source.replace(f'standardCm4.WithImageSHA256("{cm4}")',
                        f'standardCm4.WithImageSHA256(options.MatchMode ? "{cm4}" : "{bad_digest}")',1)
  p.write_text(source,encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertEqual([],errors)
 def test_match_digest_selection_allows_syntax_whitespace(self):
  p=self.root/"Testing/Duck.Testing.AppHost/BaseSimulationResourceRegistration.cs"; source=p.read_text(encoding="utf-8")
  crane=m.MATCH_IMAGE_PINS["crane"]
  cm4=m.MATCH_IMAGE_PINS["orion-cm4-sim"]
  bad_digest="0"*64
  source=source.replace(f'if(options.MatchMode)craneContainer.WithImageSHA256("{crane}")',
                        f'if ( options . MatchMode ) craneContainer . WithImageSHA256 ( options . MatchMode ? "{crane}" : "{bad_digest}" )',1)
  source=source.replace(f'if(options.PreparedDockerMatch)standardCm4.WithImageSHA256("{cm4}")',
                        f'if ( options . PreparedDockerMatch ) standardCm4 . WithImageSHA256 ( options . MatchMode ? "{cm4}" : "{bad_digest}" )',1)
  p.write_text(source,encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertEqual([],errors)
 def test_rejects_wrong_launcher_crane_platform_digest_with_comment_decoy(self):
  p=self.root/"scripts/start-duck-simulation.cs"; source=p.read_text(encoding="utf-8")
  digest=m.LOCK["crane"][3][0][2]
  bad_digest="sha256:"+"0"*64
  source=source.replace(f'"{digest}")',f'"{bad_digest}") /* "{digest}" */',1)
  p.write_text(source,encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("crane" in error and "linux/amd64 digest" in error for error in errors))
 def test_rejects_launcher_crane_reference_that_no_longer_matches_the_lock(self):
  p=self.root/"scripts/start-duck-simulation.cs"; source=p.read_text(encoding="utf-8")
  p.write_text(source.replace('new("crane","ghcr.io/ibis-ssl/crane:scenario-develop"', 'new("crane","ghcr.io/ibis-ssl/crane:latest"',1),encoding="utf-8")
  errors=[]; m._check_apphost_definitions(self.root,errors)
  self.assertTrue(any("crane" in error and "linux-image-lock.json" in error for error in errors))
 def test_entrypoint_must_match_published_assembly(self):
  p=self.root/m.APPS["DebugHost"]["dockerfile"]; p.write_text(p.read_text().replace("Tracker.DebugHost.dll","Wrong.dll"),encoding="utf-8")
  with self.assertRaisesRegex(m.ContractError,"ENTRYPOINT"): m.verify_contract(self.root,self.pub)
 def test_publish_static_asset_is_required(self):
  (self.pub/m.APPS["DebugHost"]["output"]/"wwwroot/app.css").unlink()
  with self.assertRaisesRegex(m.ContractError,"実発行出力にDocker context用ファイル"): m.verify_contract(self.root,self.pub)
 def test_runtimeconfig_framework_matches_base(self):
  p=self.pub/m.APPS["RefereeDriver.Host"]["output"]/"Duck.Testing.RefereeDriver.Host.runtimeconfig.json"
  p.write_text(json.dumps({"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}),encoding="utf-8")
  with self.assertRaisesRegex(m.ContractError,"runtimeconfigがMicrosoft.AspNetCore.App"): m.verify_contract(self.root,self.pub)
 def test_digest_is_fixed(self):
  p=self.root/"Testing/Duck.Testing.AppHost/linux-image-lock.json"; data=json.loads(p.read_text()); data["images"]["sumatra"]["digest"]="sha256:"+"0"*64; p.write_text(json.dumps(data),encoding="utf-8")
  with self.assertRaisesRegex(m.ContractError,"sumatra.digest"): m.verify_contract(self.root,self.pub)
 def test_unknown_attestation_is_not_a_platform(self):
  p=self.root/"Testing/Duck.Testing.AppHost/linux-image-lock.json"; data=json.loads(p.read_text()); data["images"]["game-controller"]["otherDescriptors"]=[]; p.write_text(json.dumps(data),encoding="utf-8")
  with self.assertRaisesRegex(m.ContractError,"otherDescriptors"): m.verify_contract(self.root,self.pub)
if __name__=="__main__": unittest.main(verbosity=2)
