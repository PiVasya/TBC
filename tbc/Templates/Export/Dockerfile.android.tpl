# The operator explicitly prepares/enables this optional, large SDK image.
FROM tbc-export-android-sdk:10 AS build
WORKDIR /src
COPY BotCode.csproj AndroidManifest.xml ./
COPY Storage/ ./Storage/
COPY Program.cs ExportSettings.cs AndroidRuntime.cs TokenValidation.cs ./
COPY Web/ ./Web/
# Every export has its own app ID and disposable signing identity. The key is
# created and removed in the SAME layer, never copied into the downloadable APK.
RUN keytool -genkeypair -keystore /tmp/export.p12 -storetype PKCS12 -storepass tbc-export-temporary -keypass tbc-export-temporary -alias bot -keyalg RSA -keysize 2048 -validity 3650 -dname 'CN=TBC exported bot' \
 && dotnet publish BotCode.csproj -c Release -p:AndroidSdkDirectory=/opt/android-sdk -p:JavaSdkDirectory=/opt/jdk \
    -p:AndroidKeyStore=true -p:AndroidSigningKeyStore=/tmp/export.p12 -p:AndroidSigningKeyAlias=bot \
    -p:AndroidSigningKeyPass=tbc-export-temporary -p:AndroidSigningStorePass=tbc-export-temporary -o /publish \
 && apk="$(find /publish -maxdepth 1 -name '*-Signed.apk' -print -quit)" \
 && test -n "$apk" && cp "$apk" /artifact && rm /tmp/export.p12
FROM scratch AS apk-artifact
COPY --from=build /artifact /artifact
