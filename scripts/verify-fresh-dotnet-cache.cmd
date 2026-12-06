@echo off
setlocal EnableExtensions DisableDelayedExpansion

set "repoRoot=%~dp0.."
if not defined TEMP exit /b 2
for %%I in ("%TEMP%\.") do set "systemTempFull=%%~fI"
if not defined systemTempFull exit /b 2
if not exist "%systemTempFull%\" exit /b 2

set /a allocationAttempt=0
:allocateCacheRoot
set /a allocationAttempt+=1
set "ownerToken=duck-cache-%RANDOM%-%RANDOM%-%RANDOM%"
set "cacheRoot=%systemTempFull%\%ownerToken%"
if exist "%cacheRoot%" goto retryCacheRoot
mkdir "%cacheRoot%" >nul 2>&1
if errorlevel 1 goto retryCacheRoot
for %%I in ("%cacheRoot%") do set "cacheFull=%%~fI"
if /i not "%cacheFull%"=="%systemTempFull%\%ownerToken%" goto cleanup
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
if defined cacheRoot if exist "%cacheRoot%\" echo Retained trial cache directory for parent cleanup: "%cacheRoot%" (exit code %result%). 1>&2
:end
exit /b %result%
