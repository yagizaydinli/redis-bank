# --- 1. aşama: derleme ---
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Önce yalnızca proje dosyasını kopyalayıp paketleri indiriyoruz. Kod değişse bile bu katman
# önbellekte kalır ve sonraki derlemeler çok daha hızlı olur.
COPY src/RedisBank.Web/RedisBank.Web.csproj src/RedisBank.Web/
RUN dotnet restore src/RedisBank.Web/RedisBank.Web.csproj

COPY src/ src/
RUN dotnet publish src/RedisBank.Web/RedisBank.Web.csproj -c Release -o /app --no-restore

# --- 2. aşama: çalışma zamanı (yalnızca runtime, SDK yok → küçük imaj) ---
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app

# SQLite dosyası için yazılabilir klasör. .NET imajları root olmayan "app" kullanıcısıyla çalışır.
USER root
RUN mkdir -p /data && chown $APP_UID /data
USER $APP_UID

COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "RedisBank.Web.dll"]
