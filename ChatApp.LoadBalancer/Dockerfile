# Build từ thư mục gốc của repo: docker build -f ChatApp.LoadBalancer/Dockerfile .
FROM node:22-bookworm-slim AS web
WORKDIR /app
COPY chat-app-web/package*.json ./
RUN npm ci
COPY chat-app-web/ .
ARG VITE_GOOGLE_CLIENT_ID
ENV VITE_GOOGLE_CLIENT_ID=$VITE_GOOGLE_CLIENT_ID
ARG VITE_GIPHY_API_KEY
ENV VITE_GIPHY_API_KEY=$VITE_GIPHY_API_KEY
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ChatApp.LoadBalancer/ChatApp.LoadBalancer.csproj ./
RUN dotnet restore
COPY ChatApp.LoadBalancer/ .
RUN dotnet publish -c Release --no-restore -o /out

# Alpine: image nhỏ để chuyển sang VM, và có sẵn wget cho healthcheck.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine
WORKDIR /app
COPY --from=build /out .
COPY --from=web /app/dist ./wwwroot
# Cổng do LoadBalancer:Listen quyết định; xóa giá trị mặc định 8080 của image gốc.
ENV ASPNETCORE_HTTP_PORTS= \
    LoadBalancer__StaticRoot=/app/wwwroot
USER $APP_UID
ENTRYPOINT ["dotnet", "ChatApp.LoadBalancer.dll"]
