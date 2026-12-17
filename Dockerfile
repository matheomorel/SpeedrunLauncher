FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY ChronoIsen.Server/ChronoIsen.Server.csproj ChronoIsen.Server/
RUN dotnet restore ChronoIsen.Server/ChronoIsen.Server.csproj
COPY ChronoIsen.Server/ ChronoIsen.Server/
RUN dotnet publish ChronoIsen.Server/ChronoIsen.Server.csproj \
    -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://0.0.0.0:8787
ENV CHRONO_DATA_DIR=/data
EXPOSE 8787
VOLUME ["/data"]
ENTRYPOINT ["dotnet", "ChronoIsen.Server.dll"]
