ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0
FROM ${SDK_IMAGE} AS build
WORKDIR /build
COPY source/NorthStar.Core ./NorthStar.Core
COPY source/NorthStar.Relay ./NorthStar.Relay
RUN dotnet publish NorthStar.Relay/NorthStar.Relay.csproj -c Release -o /app --no-self-contained

FROM ${RUNTIME_IMAGE}
USER root
RUN apt-get update && apt-get install -y --no-install-recommends curl ca-certificates && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app ./
USER $APP_UID
WORKDIR /data
ENTRYPOINT ["dotnet", "/app/nscl-relay.dll"]
CMD ["--catalog", "/data/frpc-nodes.json", "--urls", "http://127.0.0.1:17630"]
