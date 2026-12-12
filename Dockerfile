# Production image: SDK build stage -> publish -> minimal ASP.NET runtime.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY BrokerDesk.slnx ./
COPY src/ ./src/
COPY tests/ ./tests/
RUN dotnet restore src/BrokerDesk.Web/BrokerDesk.Web.csproj
RUN dotnet publish src/BrokerDesk.Web/BrokerDesk.Web.csproj -c Release -o /app/publish --no-restore /p:UseAppHost=false
RUN dotnet restore src/BrokerDesk.Provisioning/BrokerDesk.Provisioning.csproj
RUN dotnet publish src/BrokerDesk.Provisioning/BrokerDesk.Provisioning.csproj -c Release -o /app/provisioning --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
RUN mkdir -p /data/documents /data/dataprotection && chown -R 1000:1000 /data /app
COPY --from=build --chown=1000:1000 /app/publish ./
COPY --from=build --chown=1000:1000 /app/provisioning ./provisioning
USER 1000:1000
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_ENVIRONMENT=Production \
    DocumentStorage__RootPath=/data/documents \
    DataProtection__KeysPath=/data/dataprotection
ENTRYPOINT ["dotnet", "BrokerDesk.Web.dll"]
