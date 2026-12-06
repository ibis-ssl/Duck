@echo off
setlocal EnableExtensions DisableDelayedExpansion

set "repoRoot=%~dp0.."
if not defined TEMP exit /b 2
if not exist "%TEMP%\" exit /b 2

set /a allocationAttempt=0
:allocateCacheRoot
set /a allocationAttempt+=1
set "ownerToken=duck-cache-%RANDOM%-%RANDOM%-%RANDOM%"
set "cacheRoot=%TEMP%\%ownerToken%"
if exist "%cacheRoot%" goto retryCacheRoot
mkdir "%cacheRoot%" >nul 2>&1
if errorlevel 1 goto retryCacheRoot
goto cacheRootAllocated

:retryCacheRoot
if %allocationAttempt% GEQ 20 exit /b 3
goto allocateCacheRoot

:cacheRootAllocated
>"%cacheRoot%\.duck-cache-owner" echo %ownerToken%
if errorlevel 1 (
  rmdir /s /q "%cacheRoot%"
  exit /b 1
)
set "DOTNET_CLI_HOME=%cacheRoot%\dotnet-cli"
set "NUGET_PACKAGES=%cacheRoot%\nuget-packages"
set "NUGET_HTTP_CACHE_PATH=%cacheRoot%\nuget-http-cache"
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
mkdir "%TEMP%" >nul 2>&1 || goto cleanup

pushd "%repoRoot%" || goto cleanup
dotnet run --file scripts/start-duck-simulation.cs --no-cache --disable-build-servers -- --windows-match-diagnostic --auto-prepare-missing --fresh-cache-verification --clear-docker-cache
set "result=%errorlevel%"
popd
goto cleanupWithResult

:cleanup
set "result=1"
:cleanupWithResult
if not exist "%cacheRoot%\.duck-cache-owner" goto end
set /p "observedOwner="<"%cacheRoot%\.duck-cache-owner"
if not "%observedOwner%"=="%ownerToken%" goto end
rmdir /s /q "%cacheRoot%"
:end
exit /b %result%
