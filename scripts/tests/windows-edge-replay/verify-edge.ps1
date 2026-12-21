#Requires -Version 7.2
param([Parameter(Mandatory)][string]$Source,[Parameter(Mandatory)][string]$Output)
$ErrorActionPreference='Stop'
$head='0b98b745163d534a4ba54828ca3f01917f01da7e'
$src=(Resolve-Path -LiteralPath $Source).Path
function Need($yes,$why){if(!$yes){throw $why}}
$gitExe=(Get-Command git -CommandType Application | Select-Object -First 1).Source
function Git($a){$result=& $gitExe -C $src @a; Need ($LASTEXITCODE -eq 0) "git failed: $a";$result}
Need ((Git @('rev-parse','HEAD')) -ceq $head) 'Wrong source HEAD'
Need (!(Git @('status','--porcelain=v1','--untracked-files=no','--ignore-submodules=none'))) 'Tracked checkout or submodules modified'
$a='Tracker/Tracker.Tests/Fixtures/DebugHostCapture/portable-v1.mcap'
$b='scripts/tests/fixtures/debughost-replay-b.mcap.gz.b64'
$s='scripts/tests/verify-debughost-replay-browser.sh'
foreach($f in @($a,$b,$s)){
    Need ((Git @('hash-object','--no-filters',(Join-Path $src $f))) -ceq (Git @('rev-parse',"$($head):$f"))) "Inputs differ from fixed Git blob: $f"
}
# Keep the fixed public script's 18 operations; compare complete sample headings in the Windows checks.
# Validate and parse the same buffer; an unchanged label/count is not sufficient.
$caseBytes=[IO.File]::ReadAllBytes((Join-Path $PSScriptRoot 'cases.json'))
$caseDigest=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($caseBytes))
Need ([string]::Equals($caseDigest,'95935CA52B163F805F03CC343105D7F9CC41B3EACF78210C08E79349337A9029',[StringComparison]::Ordinal)) 'Browser case bytes differ from the pinned Windows checks'
$checks=[Text.Encoding]::UTF8.GetString($caseBytes) | ConvertFrom-Json
Need ($checks.sourceGitBlob -ceq (Git @('rev-parse',"$($head):$s"))) 'Browser cases source mismatch'
Need (@($checks.cases | Where-Object op -CEQ click).Count -eq 8 -and @($checks.cases | Where-Object op -CEQ wait).Count -eq 10) 'Unexpected browser cases'
$edge=Join-Path ([Environment]::GetEnvironmentVariable('ProgramFiles(x86)')) 'Microsoft\Edge\Application\msedge.exe'
Need (!!$env:EDGEWEBDRIVER) 'Missing hosted EDGEWEBDRIVER'
$driver=Join-Path $env:EDGEWEBDRIVER 'msedgedriver.exe'
$edgeVersion=(Get-Item -LiteralPath $edge).VersionInfo.ProductVersion
$v=& $driver --version
Need ($LASTEXITCODE -eq 0) 'EdgeDriver --version failed'
Need ($v -match '\b(\d+\.\d+\.\d+\.\d+)\b') 'Could not parse EdgeDriver version'
$driverVersion=$Matches[1]
Need ($driverVersion -ceq $edgeVersion) "Edge version $edgeVersion differs from Driver $driverVersion"
$dotnet=(Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
Need (!!$env:RUNNER_TEMP) 'This kit is for an isolated hosted runner'
$root=[IO.Path]::GetFullPath($Output)
$prefix=[IO.Path]::GetFullPath($env:RUNNER_TEMP).TrimEnd('\')+'\'
Need ($root.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase) -and !(Test-Path -LiteralPath $root)) 'Output must be a new child of RUNNER_TEMP'
$cap=Join-Path $root 'captures'
$publish=Join-Path $root 'publish'
$profile=Join-Path $root 'edge-profile'
$null=New-Item -ItemType Directory -Path $cap
$receipt=[ordered]@{head=$head;casesSha256=$caseDigest;edge=$edgeVersion;driver=$driverVersion;result='failed';assertions=@();listeners=@();cleanup=@();inputsUnchanged=$false;edgeJobEmpty=$false}
$errors=[Collections.Generic.List[string]]::new()
function Ledger {
    Need (!((Get-Item -LiteralPath $cap -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Capture root is a reparse point'
    $names=[Collections.Generic.List[string]]::new()
    foreach($i in Get-ChildItem -LiteralPath $cap -Recurse -Force){
        Need (!($i.Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Capture folder contains a reparse point'
        if(!$i.PSIsContainer){$names.Add("$([IO.Path]::GetRelativePath($cap,$i.FullName))|$($i.Length)|$($i.LastWriteTimeUtc.Ticks)|$((Get-FileHash -LiteralPath $i.FullName).Hash)")}
    }
    $names.Sort([StringComparer]::Ordinal)
    [string]::Join([char]10,$names.ToArray())
}
function Launch($exe,[string[]]$argsList,$cwd,$name) {
    $argsLine=($argsList | ForEach-Object {
        Need ($_ -notmatch '["\r\n]' -and !$_.EndsWith('\')) 'Invalid argument'
        '"'+$_+'"'
    }) -join ' '
    Start-Process -FilePath $exe -ArgumentList $argsLine -WorkingDirectory $cwd -WindowStyle Hidden -RedirectStandardOutput (Join-Path $root "$name.out") -RedirectStandardError (Join-Path $root "$name.err") -PassThru
}
function FindPort($p,$name,$pattern){
    $end=[DateTime]::UtcNow.AddSeconds(30)
    do{
        Need (!$p.HasExited) "$name exited before listening"
        $raw=Get-Content -LiteralPath (Join-Path $root "$name.out") -Raw -ErrorAction SilentlyContinue
        if($raw -match $pattern){$port=[int]$Matches[1];Need ($port -ge 1 -and $port -le 65535) 'Bad listener port';return $port}
        Start-Sleep -Milliseconds 100
    }while([DateTime]::UtcNow -lt $end)
    throw "$name listener not found"
}
function GuardListener($p,[int]$port,$name){
    Need ($p -and !$p.HasExited) "$name process is not running"
    # The number in stdout is not proof of ownership. Match the actual IPv4
    # loopback endpoint that the harness uses before issuing requests.
    $rows=@(Get-NetTCPConnection -State Listen -LocalAddress '127.0.0.1' -LocalPort $port -ErrorAction Stop)
    Need ($rows.Count -eq 1 -and $rows[0].OwningProcess -eq $p.Id -and !$p.HasExited) "$name does not own the loopback listener on $port"
    @{name=$name;pid=$p.Id;address='127.0.0.1';port=$port}
}
function Request($method,$path,$body=$null){
    $null=GuardListener $dp $driverPort 'EdgeDriver'
    if($method -cne 'DELETE'){$null=GuardListener $hp $hostPort 'DebugHost'}
    $req=@{Method=$method;Uri="http://127.0.0.1:$driverPort/$path";NoProxy=$true;TimeoutSec=10}
    if($null -ne $body){$req.ContentType='application/json';$req.Body=ConvertTo-Json -InputObject $body -Depth 12 -Compress}
    (Invoke-RestMethod @req).value
}
function StopOwned($p,[int]$port,$name){
    if(!$p){return}
    if(!$p.HasExited){$p.Kill($true)}
    Need ($p.WaitForExit(10000)) "$name failed to exit"
    if($port){
        $c=[Net.Sockets.TcpClient]::new()
        try{
            $connected=$false
            try{$c.Connect('127.0.0.1',$port);$connected=$true}
            catch [Net.Sockets.SocketException]{if($_.Exception.SocketErrorCode -ne [Net.Sockets.SocketError]::ConnectionRefused){throw}}
            Need (!$connected) "$name listener remains open"
        }finally{$c.Dispose()}
    }
    @{name=$name;pid=$p.Id;exitVerified=$true;port=$port;portClosed=($port -ne 0)}
}
# Edge is launched after the isolated driver's assignment below. Ordinary
# children inherit this unnamed job; the job does not allow breakaway.
Add-Type -Path (Join-Path $PSScriptRoot 'OwnedEdgeJob.cs')
$hp=$null;$dp=$null;$hostPort=0;$driverPort=0;$sid=$null;$before=$null;$job=$null;$assigned=$false
try{
    $bytes=[IO.File]::ReadAllBytes((Join-Path $src $a))
    Need ($bytes.Length -gt 8) 'A fixture too short'
    [IO.File]::WriteAllBytes((Join-Path $cap 'valid.mcap'),$bytes)
    [IO.File]::WriteAllBytes((Join-Path $cap 'truncated.mcap'),[byte[]]$bytes[0..($bytes.Length-9)])
    $ms=[IO.MemoryStream]::new([Convert]::FromBase64String((Get-Content -LiteralPath (Join-Path $src $b) -Raw)))
    $gzip=[IO.Compression.GZipStream]::new($ms,[IO.Compression.CompressionMode]::Decompress)
    $target=[IO.File]::Create((Join-Path $cap 'other.mcap'))
    try{$gzip.CopyTo($target)}finally{$target.Dispose();$gzip.Dispose();$ms.Dispose()}
    $name=@('other.mcap','truncated.mcap','valid.mcap')
    for($i=0;$i -lt $name.Count;$i++){
        [IO.File]::SetLastWriteTimeUtc((Join-Path $cap $name[$i]),[DateTime]::UnixEpoch.AddYears(30).AddMinutes($i))
    }
    $before=Ledger
    $receipt.before=$before
    Push-Location -LiteralPath $src
    try{
        $receipt.sdk=& $dotnet --version
        & $dotnet publish Tracker/Tracker.DebugHost/Tracker.DebugHost.csproj -c Release --no-self-contained -m:1 -p:UseSharedCompilation=false -o $publish 2>&1 | Tee-Object (Join-Path $root 'publish.log')
        Need ($LASTEXITCODE -eq 0) 'Windows Release publish failed'
    }finally{Pop-Location}
    $dll=Join-Path $publish 'Tracker.DebugHost.dll'
    $receipt.dll=(Get-FileHash -LiteralPath $dll).Hash
    $old1=$env:ASPNETCORE_ENVIRONMENT;$old2=$env:DOTNET_ENVIRONMENT
    try{
        $env:ASPNETCORE_ENVIRONMENT='Production';$env:DOTNET_ENVIRONMENT='Production'
        $hp=Launch $dotnet @($dll,'--urls=http://127.0.0.1:0','--Testing:ContainerMode=false','--Testing:DebugHost:ReplayOnly=true','--Testing:IdentityControl:Enabled=false','--Logging:LogLevel:Microsoft.Hosting.Lifetime=Information',"--Tracker:Diagnostics:DirectoryPath=$root\diag","--VisionReceiver:PacketCapture:DirectoryPath=$cap") $publish debughost
    }finally{$env:ASPNETCORE_ENVIRONMENT=$old1;$env:DOTNET_ENVIRONMENT=$old2}
    $hostPort=FindPort $hp debughost 'Now listening on:\s+http://127\.0\.0\.1:(\d+)'
    $dp=Launch $driver @('--port=0') $root edgedriver
    $driverPort=FindPort $dp edgedriver 'started successfully on port (\d+)'
    $receipt.listeners += GuardListener $hp $hostPort 'DebugHost'
    $receipt.listeners += GuardListener $dp $driverPort 'EdgeDriver'
    $job=[Duck.WindowsReplay.OwnedEdgeJob]::new()
    $job.Assign($dp)
    $assigned=$true
    Need ((Request GET status).ready -eq $true) 'EdgeDriver did not become ready'
    $session=Request POST session @{capabilities=@{alwaysMatch=@{browserName='MicrosoftEdge';'ms:edgeOptions'=@{binary=$edge;args=@("--user-data-dir=$profile",'--headless','--window-size=1280,900','--disable-background-networking','--no-proxy-server')}}}}
    $sid=$session.sessionId
    Need ($sid -cmatch '^[A-Za-z0-9_-]+$') 'Invalid session ID'
    $running=@(Get-CimInstance Win32_Process -Filter "Name = 'msedge.exe'" | Where-Object {$_.CommandLine -and $_.CommandLine.Contains($profile,[StringComparison]::OrdinalIgnoreCase)})
    Need ($running.Count -gt 0) 'No Edge process using the isolated profile was found'
    foreach($row in $running){
        $browser=[Diagnostics.Process]::GetProcessById([int]$row.ProcessId)
        try{Need ($job.Contains($browser)) 'Edge for the isolated profile is outside its owned job'}
        finally{$browser.Dispose()}
    }
    $receipt.edgeProfilePids=@($running | ForEach-Object ProcessId)
    $receipt.edgeJobActiveWithSession=$job.ActiveProcesses()
    Need ($receipt.edgeJobActiveWithSession -ge 2) 'Owned job did not account for Driver and Edge'
    $receipt.browserReportedVersion=$session.capabilities.browserVersion
    Need ($receipt.browserReportedVersion -ceq $edgeVersion) 'Real Edge version mismatch'
    $null=Request POST "session/$sid/url" @{url="http://127.0.0.1:$hostPort/diagnostics"}
    foreach($step in $checks.cases){
        if($step.op -ceq 'click'){
            $e=(Request POST "session/$sid/element" @{using='xpath';value=$step.xpath}).'element-6066-11e4-a52e-4f735466cecf'
            Need ($e -cmatch '^[A-Za-z0-9_.-]+$') 'Invalid element ID'
            $null=Request POST "session/$sid/element/$e/click" @{}
        }else{
            Need ($step.op -ceq 'wait') 'Unknown browser case operation'
            $end=[DateTime]::UtcNow.AddSeconds(15)
            do{
                $ok=Request POST "session/$sid/execute/sync" @{script=$step.js;args=@()}
                if($ok -is [bool] -and $ok){break}
                Start-Sleep -Milliseconds 100
            }while([DateTime]::UtcNow -lt $end)
            Need ($ok -is [bool] -and $ok) "Browser assertion failed: $($step.label)"
            $receipt.assertions += $step.label
        }
    }
}catch{$errors.Add($_.ToString())}
finally{
    if($sid -cmatch '^[A-Za-z0-9_-]+$'){try{$null=Request DELETE "session/$sid"}catch{$errors.Add("Edge session close: $_")}}
    if($job){
        try{
            if($assigned){
                $receipt.edgeJobActiveBeforeCleanup=$job.ActiveProcesses()
                if($receipt.edgeJobActiveBeforeCleanup -gt 0){$job.Terminate()}
                $until=[DateTime]::UtcNow.AddSeconds(10)
                do{
                    $receipt.edgeJobActiveAfterCleanup=$job.ActiveProcesses()
                    if($receipt.edgeJobActiveAfterCleanup -eq 0){break}
                    Start-Sleep -Milliseconds 100
                }while([DateTime]::UtcNow -lt $until)
                $receipt.edgeJobEmpty=($receipt.edgeJobActiveAfterCleanup -eq 0)
                Need $receipt.edgeJobEmpty 'A process remains in the owned Edge job'
            }
        }catch{$errors.Add("Edge job cleanup: $_")}
        finally{$job.Dispose()}
    }
    foreach($item in @(@{p=$dp;port=$driverPort;name='EdgeDriver'},@{p=$hp;port=$hostPort;name='DebugHost'})){
        try{$row=StopOwned $item.p $item.port $item.name;if($row){$receipt.cleanup += $row}}
        catch{$errors.Add("Stopping $($item.name): $_")}
    }
    try{
        $running=@(Get-CimInstance Win32_Process -Filter "Name = 'msedge.exe'" | Where-Object {$_.CommandLine -and $_.CommandLine.Contains($profile,[StringComparison]::OrdinalIgnoreCase)})
        Need (!$running) 'An Edge process using the dedicated profile remains'
    }catch{$errors.Add($_.ToString())}
    try{
        if($null -ne $before){
            $receipt.after=Ledger;$receipt.inputsUnchanged=[string]::Equals($before,$receipt.after,[StringComparison]::Ordinal)
            Need $receipt.inputsUnchanged 'Capture files changed'
        }
    }catch{$errors.Add($_.ToString())}
    $receipt.errors=@($errors.ToArray())
    if(!$errors.Count -and $receipt.assertions.Count -eq 10 -and $receipt.cleanup.Count -eq 2 -and $receipt.listeners.Count -eq 2 -and $receipt.edgeJobEmpty -and $receipt.inputsUnchanged){$receipt.result='passed'}
    $receipt | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $root 'receipt.json') -Encoding utf8
}
Need ($receipt.result -ceq 'passed') "Windows Edge replay failed. See $root\receipt.json"
