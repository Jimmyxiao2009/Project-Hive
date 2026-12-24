FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet restore Hive.slnx
RUN dotnet publish src/Hive.Server/Hive.Server.csproj -c Release -o /app/server --no-restore
RUN dotnet publish src/Hive.Node/Hive.Node.csproj -c Release -o /app/node --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS hub
WORKDIR /app
COPY --from=build /app/server ./
ENV ASPNETCORE_URLS=http://+:5080 HIVE_DATA_DIRECTORY=/data
EXPOSE 5080
VOLUME ["/data"]
ENTRYPOINT ["dotnet", "Hive.Server.dll"]

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0 AS node
WORKDIR /app
COPY --from=build /app/node ./
ENTRYPOINT ["dotnet", "hive-node.dll"]
