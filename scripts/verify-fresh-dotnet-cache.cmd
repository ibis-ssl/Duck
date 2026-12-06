@echo off
setlocal EnableExtensions DisableDelayedExpansion

set "repoRoot=%~dp0.."
if not defined TEMP exit /b 2
if not exist "%TEMP%\" exit /b 2
for %%I in ("%TEMP%\.") do set "tempFull=%%~fI"

set /a allocationAttempt=0
:allocateCacheRoot
set /a allocationAttempt+=1
set "ownerToken=duck-cache-%RANDOM%-%RANDOM%-%RANDOM%"
set "cacheRoot=%TEMP%\%ownerToken%"
if exist "%cacheRoot%" goto retryCacheRoot
mkdir "%cacheRoot%" >nul 2>&1
if errorlevel 1 goto retryCacheRoot
for %%I in ("%cacheRoot%") do set "cacheFull=%%~fI"
if /i not "%cacheFull%"=="%tempFull%\%ownerToken%" goto cleanup
goto cacheRootAllocated

:retryCacheRoot
if %allocationAttempt% GEQ 20 exit /b 3
goto allocateCacheRoot

:cacheRootAllocated
>"%cacheRoot%\.duck-cache-owner" echo %ownerToken%
if errorlevel 1 goto cleanup
set "DOTNET_CLI_HOME=%cacheRoot%\dotnet-cli"
set "NUGET_PACKAGES=%cacheRoot%\nuget-packages"
set "NUGET_HTTP_CACHE_PATH=%cacheRoot%\nuget-http-cache"
set "NUGET_PLUGINS_CACHE_PATH=%cacheRoot%\nuget-plugins-cache"
set "NUGET_SCRATCH=%cacheRoot%\nuget-scratch"
set "TEMP=%cacheRoot%\temp"
set "TMP=%cacheRoot%\temp"
set "TMPDIR=%cacheRoot%\temp"
set "DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1"
set "DOTNET_GENERATE_ASPNET_CERTIFICATE=0"
set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
set "MSBUILDDISABLENODEREUSE=1"
mkdir "%DOTNET_CLI_HOME%" >nul 2>&1 || goto cleanup
mkdir "%NUGET_PACKAGES%" >nul 2>&1 || goto cleanup
mkdir "%NUGET_HTTP_CACHE_PATH%" >nul 2>&1 || goto cleanup
mkdir "%NUGET_PLUGINS_CACHE_PATH%" >nul 2>&1 || goto cleanup
mkdir "%NUGET_SCRATCH%" >nul 2>&1 || goto cleanup
mkdir "%TEMP%" >nul 2>&1 || goto cleanup

pushd "%repoRoot%" || goto cleanup
if defined DUCK_ACQUIRE_FROM_CLEAN_CACHE (
  dotnet run --file scripts/start-duck-simulation.cs --no-cache --disable-build-servers -- --windows-match-diagnostic --auto-prepare-missing --fresh-cache-verification --acquire-from-clean-cache
) else (
  dotnet run --file scripts/start-duck-simulation.cs --no-cache --disable-build-servers -- --windows-match-diagnostic --auto-prepare-missing --fresh-cache-verification --clear-docker-cache
)
set "result=%errorlevel%"
popd
goto cleanupWithResult

:cleanup
set "result=1"
:cleanupWithResult
if not defined cacheRoot goto end
for %%I in ("%cacheRoot%") do set "cleanupFull=%%~fI"
if /i not "%cleanupFull%"=="%tempFull%\%ownerToken%" goto ownershipLost
call :verifyPathNoReparse "%cleanupFull%" || goto ownershipLost
call :verifyPathNoReparse "%tempFull%" || goto ownershipLost
if not exist "%cleanupFull%\.duck-cache-owner" goto ownershipLost
if exist "%cleanupFull%\.duck-cache-owner\NUL" goto ownershipLost
for %%I in ("%cleanupFull%\.duck-cache-owner") do set "markerAttrs=%%~aI"
echo(%markerAttrs%| findstr /i "l" >nul && goto ownershipLost
set /p "observedOwner="<"%cacheRoot%\.duck-cache-owner"
if not "%observedOwner%"=="%ownerToken%" goto ownershipLost
set "reparseScanOutput=%cleanupFull%\.duck-reparse-scan.txt"
set "reparseScanError=%cleanupFull%\.duck-reparse-scan-error.txt"
dir /a:l /s /b "%cleanupFull%" >"%reparseScanOutput%" 2>"%reparseScanError%"
if errorlevel 1 goto scanFailed
for %%I in ("%reparseScanError%") do if %%~zI GTR 0 goto scanFailed
for %%I in ("%reparseScanOutput%") do if %%~zI GTR 0 goto ownershipLost
rmdir /s /q "%cleanupFull%"
goto end
:ownershipLost
echo Left temporary cache directory because path boundary or ownership marker could not be verified: "%cacheRoot%" 1>&2
goto end
:scanFailed
echo Left temporary cache directory because the reparse-point scan did not complete cleanly: "%cacheRoot%" 1>&2
goto end
:verifyPathNoReparse
set "verifyPath=%~1"
:verifyPathPart
for %%I in ("%verifyPath%") do set "verifyFull=%%~fI"
for %%I in ("%verifyFull%") do set "verifyAttrs=%%~aI"
echo(%verifyAttrs%| findstr /i "l" >nul && exit /b 1
for %%I in ("%verifyFull%") do set "verifyParent=%%~dpI"
for %%I in ("%verifyParent%.") do set "verifyParentFull=%%~fI"
if /i "%verifyParentFull%"=="%verifyFull%" exit /b 0
set "verifyPath=%verifyParentFull%"
goto verifyPathPart
:end
exit /b %result%
