# syntax=docker/dockerfile:1
# One Dockerfile, two images:  docker build --target api .   |   docker build --target worker .

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first (cached layer as long as no project file changes).
COPY Directory.Build.props Directory.Packages.props ./
COPY src/NotificationPlatform.Domain/NotificationPlatform.Domain.csproj src/NotificationPlatform.Domain/
COPY src/NotificationPlatform.Application/NotificationPlatform.Application.csproj src/NotificationPlatform.Application/
COPY src/NotificationPlatform.Infrastructure/NotificationPlatform.Infrastructure.csproj src/NotificationPlatform.Infrastructure/
COPY src/NotificationPlatform.Api/NotificationPlatform.Api.csproj src/NotificationPlatform.Api/
COPY src/NotificationPlatform.Worker/NotificationPlatform.Worker.csproj src/NotificationPlatform.Worker/
RUN dotnet restore src/NotificationPlatform.Api/NotificationPlatform.Api.csproj \
 && dotnet restore src/NotificationPlatform.Worker/NotificationPlatform.Worker.csproj

COPY src/ src/
RUN dotnet publish src/NotificationPlatform.Api -c Release -o /out/api --no-restore \
 && dotnet publish src/NotificationPlatform.Worker -c Release -o /out/worker --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS api
WORKDIR /app
COPY --from=build /out/api .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "NotificationPlatform.Api.dll"]

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS worker
WORKDIR /app
COPY --from=build /out/worker .
USER $APP_UID
ENTRYPOINT ["dotnet", "NotificationPlatform.Worker.dll"]
