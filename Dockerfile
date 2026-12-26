FROM node:24-alpine AS web
WORKDIR /build
COPY package.json package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY web/ web/
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /build
COPY server/LiteMail.Server.csproj server/
RUN dotnet restore server
COPY server/ server/
COPY --from=web /build/web/dist/ web/dist/
RUN dotnet publish server -c Release --no-restore -o /out -p:DebugType=None

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY --from=build /out/ ./
RUN mkdir -p /data && chown "$APP_UID" /data
ENV LITEMAIL_DATA_DIR=/data ASPNETCORE_HTTP_PORTS=""
USER $APP_UID
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=8s --start-period=10s --retries=3 CMD ["dotnet","LiteMail.Server.dll","--healthcheck"]
ENTRYPOINT ["dotnet", "LiteMail.Server.dll"]
