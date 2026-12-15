FROM mcr.microsoft.com/dotnet/sdk:10.0
RUN apt-get update && apt-get install -y --no-install-recommends unzip curl ca-certificates \
 && rm -rf /var/lib/apt/lists/*
RUN dotnet workload install android
WORKDIR /sdk-init
RUN printf '%s\n' '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0-android</TargetFramework><OutputType>Exe</OutputType><SupportedOSPlatformVersion>26</SupportedOSPlatformVersion></PropertyGroup></Project>' > AndroidSdk.csproj \
 && dotnet build AndroidSdk.csproj -t:InstallAndroidDependencies -f net10.0-android -p:AndroidSdkDirectory=/opt/android-sdk -p:JavaSdkDirectory=/opt/jdk -p:AcceptAndroidSDKLicenses=True
ENV ANDROID_SDK_ROOT=/opt/android-sdk
ENV JAVA_HOME=/opt/jdk
ENV PATH=/opt/jdk/bin:$PATH
WORKDIR /src
