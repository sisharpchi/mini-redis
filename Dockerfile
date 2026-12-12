FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/MiniRedis.Protocol/MiniRedis.Protocol.csproj src/MiniRedis.Protocol/
COPY src/MiniRedis.Server/MiniRedis.Server.csproj src/MiniRedis.Server/
COPY src/MiniRedis.Cli/MiniRedis.Cli.csproj src/MiniRedis.Cli/
RUN dotnet restore src/MiniRedis.Server && dotnet restore src/MiniRedis.Cli
COPY src/ src/
RUN dotnet publish src/MiniRedis.Server -c Release --no-restore -o /out/server
RUN dotnet publish src/MiniRedis.Cli -c Release --no-restore -o /out/cli

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /out/server .
COPY --from=build /out/cli /health
RUN mkdir /data && chown "$APP_UID" /data
USER $APP_UID
VOLUME ["/data"]
EXPOSE 6379
HEALTHCHECK --interval=30s --timeout=12s --retries=3 CMD ["dotnet", "/health/MiniRedis.Cli.dll", "PING"]
ENTRYPOINT ["dotnet", "MiniRedis.Server.dll"]
CMD ["--bind", "0.0.0.0", "--data-dir", "/data"]
