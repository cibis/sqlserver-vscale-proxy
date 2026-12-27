# ---- build ----
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# Restore as a separate layer so it is cached until a project file changes
COPY NetProxy.Core/NetProxy.Core.csproj NetProxy.Core/
COPY NetProxy.API/NetProxy.API.csproj NetProxy.API/
RUN dotnet restore NetProxy.API/NetProxy.API.csproj

COPY NetProxy.Core/ NetProxy.Core/
COPY NetProxy.API/ NetProxy.API/
RUN dotnet publish NetProxy.API/NetProxy.API.csproj -c Release -o /out --no-restore

# ---- runtime (the API is ASP.NET Core, so it needs the aspnet image) ----
FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /out .

ENV ASPNETCORE_URLS=http://+:8080
# SQL traffic port (configurable per request through localPort)
EXPOSE 8080 4433

# Run as the non-root user provided by the base image
USER $APP_UID
ENTRYPOINT ["./NetProxy.API"]
