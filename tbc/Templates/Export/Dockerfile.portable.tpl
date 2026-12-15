FROM mcr.microsoft.com/dotnet/sdk:10.0 AS publish
WORKDIR /src
COPY BotCode.csproj .
COPY Storage/ ./Storage/
RUN dotnet restore BotCode.csproj -r __RID__
COPY Program.cs ExportSettings.cs PortableRuntime.cs TokenValidation.cs ./
COPY Web/ ./Web/
COPY wwwroot/ ./wwwroot/
RUN dotnet publish BotCode.csproj -c Release -r __RID__ --self-contained true \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:PublishTrimmed=false -p:DebugType=None -p:EnableCompressionInSingleFile=true -o /publish \
 && test -s /publish/__BINARY__
