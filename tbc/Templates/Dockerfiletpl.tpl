# Этап сборки
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY BotCode.csproj .
COPY Storage/ ./Storage/
RUN dotnet restore BotCode.csproj
COPY Program.cs .
RUN dotnet publish BotCode.csproj -c Release -o /app

# Финальный образ на базе ASP.NET Core Runtime
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
RUN mkdir -p /data
COPY --from=build /app .
STOPSIGNAL SIGTERM
ENTRYPOINT ["dotnet", "BotCode.dll"]
