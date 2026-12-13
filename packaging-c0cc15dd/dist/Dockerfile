FROM mcr.microsoft.com/dotnet/sdk@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
WORKDIR /src
COPY src/ ./
RUN dotnet publish Tracker/Tracker.RuntimeHost/Tracker.RuntimeHost.csproj --configuration Release --output /out --no-self-contained -m:1 /nr:false

FROM mcr.microsoft.com/dotnet/runtime@sha256:0cf09aaccf6a9f68900aed4c73fb28fe25bb59ec85de4dea08ba02240a8635f3
WORKDIR /app
COPY --from=build /out/ /app/
COPY src/LICENSE /app/licenses/Duck.LICENSE
COPY src/SslProto/src/external/ssl-game-controller/LICENSE /app/licenses/ssl-game-controller.LICENSE
COPY src/SslProto/src/external/ssl-simulation-protocol/LICENSE /app/licenses/ssl-simulation-protocol.LICENSE
COPY dist/*.LICENSE /app/licenses/
COPY --from=build /root/.nuget/packages/fizzy.mcapsharp/0.2.0/THIRD-PARTY-NOTICES.md /app/licenses/
COPY --from=build /root/.nuget/packages/fizzy.mcapsharp/0.2.0/MCAP-LICENSE.txt /app/licenses/
COPY --from=build /root/.nuget/packages/microsoft.extensions.hosting/10.0.7/THIRD-PARTY-NOTICES.TXT /app/licenses/Microsoft.Runtime.NOTICES.txt
COPY dist/SOURCE /app/licenses/SOURCE
COPY --chmod=0444 source.tar.gz /usr/share/duck/source.tar.gz
LABEL org.opencontainers.image.source="https://github.com/ibis-ssl/Duck" \
      org.opencontainers.image.revision="c0cc15dd6070a7b4a67e3c3d9c255472da9a7bc7"
ENTRYPOINT ["dotnet", "Tracker.RuntimeHost.dll"]
