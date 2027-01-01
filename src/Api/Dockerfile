# Stage 1: Restore & Build
FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src

COPY .editorconfig Directory.Build.props Directory.Packages.props GlobalAtpControlTower.slnx ./
COPY src/Api/GlobalAtp.Api.csproj src/Api/
RUN dotnet restore src/Api/GlobalAtp.Api.csproj

COPY src/Api/ src/Api/
RUN dotnet publish src/Api/GlobalAtp.Api.csproj     -c Release     -o /app/publish     --no-restore

# Stage 2: Hardened Non-Root Runtime
FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8080
ENV ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080

COPY --from=build /app/publish .
USER $APP_UID

ENTRYPOINT ["dotnet", "GlobalAtp.Api.dll"]
