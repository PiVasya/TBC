# Standalone TBC exports

In the editor choose **Запуск на сайте** to retain the hosted workflow, or one of the export targets. The export request has no token field; the server does not deploy the exported bot. The existing SSE operation window shows build progress and a download link. Download within one hour (or release the server copy early). The export queue is temporary, has a single worker, six total slots, 45-minute build timeout, and a 1 GiB output limit. A restart is not a recovery mechanism. Docker build cache is managed separately by the operator.

## Linux (x86_64)

`.file` is an ELF executable, not an installer or a new file format.

```sh
chmod +x tbc-bot-ID.file
./tbc-bot-ID.file
```

Enter the Telegram token at the terminal (input hidden). The bot checks it using Telegram getMe and creates `.tbc-ID` alongside the executable. That directory must be writable and private (0700); `token.secret` is protected by Unix permissions (0600), not encrypted. SQLite and the journal are in that directory. Copy the dashboard URL printed at startup into a browser. The URL contains a per-run access capability; treat it as private. Native OS libraries are still required (glibc, ICU, OpenSSL, etc.); a .NET installation is not.

## Windows (x64)

Run `tbc-bot-ID.exe` in PowerShell or by double-clicking. Enter the token at the hidden prompt. State is stored under `%LOCALAPPDATA%\TBC\bots\ID`, the token is protected with DPAPI CurrentUser, and the dashboard opens in the browser. The EXE is self-contained, not Authenticode-signed. Windows must be supported by .NET 10.

## RPM (x86_64)

On Fedora (or a compatible RPM distribution with the required packages):

```sh
sudo dnf install ./tbc-bot-ID.rpm
tbc-bot-ID
```

Run the bot as an ordinary user, not root. The package installs the executable in `/usr/bin`; it does not install or enable a systemd service. Data lives under `$XDG_DATA_HOME/tbc/bots/ID` (default `~/.local/share/tbc/bots/ID`). This is an unsigned local RPM; verify its source before installing. Uninstalling the RPM does not remove local user data.

## Docker (linux/amd64)

```sh
docker load -i tbc-bot-ID.tar
docker run -it --name bot-ID -p 127.0.0.1:8080:8080 -v bot-ID-data:/data tbc-export-ID:1
```

Replace `ID` with the ID from the download filename. Enter the token, and copy the printed local dashboard URL. The image contains no Telegram token. It uses a non-root user and persists runtime data under `/data/runtime`. Use `docker stop bot-ID` and `docker start -ai bot-ID` to stop/start the same container. Do not remove its data volume if you want to keep history. For a different host port, replace the port in the printed URL accordingly. Never publish the local dashboard to the public Internet.

## Token rotation and unattended startup

For desktop/RPM, stop the bot, launch the same executable with `--configure`, enter the new token and launch normally. The replacement must have the same bot ID. For unattended first configuration, `TBC_TOKEN_FILE` points to a file containing the token, not to the token itself. Secure that file separately. For Docker, mount the secret read-only and use `-e TBC_TOKEN_FILE=/run/secrets/bot-token` with the appropriate file permissions for the image user. `--configure` is also supported by the container entrypoint; use the existing volume and stop the old container first. Never pass the token as a command argument or embed it into the image. Root/administrators or programs running as the same user may still access credentials.

Each export has a distinct identity. Re-run the same export to keep its data. A newly exported file is a new installation, not an automatic update or data migration. Stop any previous deployment of the same Telegram bot before running a new one, as multiple long-polling clients conflict.

## Optional Android (ARM64)

This target is disabled by default. From the repository root, an administrator must prepare the SDK image (requires internet access and several GB of storage):

```sh
docker build -t tbc-export-android-sdk:10 packaging/android-sdk
export TBC_EXPORT_ANDROID_ENABLED=true
docker compose up -d --build
```

For permanent Compose configuration set `TBC_EXPORT_ANDROID_ENABLED=true` in the deployment environment. Export the APK, transfer it to an Android 8+ ARM64 device and allow installation from the trusted source. Enter the token and start the bot. It uses private SQLite and an Android Keystore-backed encrypted token, a foreground service and a persistent notification. Native UI provides message/user totals by period, start/stop, DB integrity and a backup via Android's file picker. It is not the full desktop web dashboard. Android may still stop the app, restrict networking, or prevent background starts. It is not a replacement for a server if continuous availability is required. Each APK is signed for sideload with an export-specific key and package ID; automatic app updates and Play Store distribution are not provided. Uninstalling the app normally removes private data; back up first.

## Tests

```sh
dotnet run --project tests/BotExportSmoke
# Real Docker builds for Linux, EXE, RPM and Docker image:
dotnet run --project tests/BotExportSmoke -- --docker
# After creating the Android SDK image:
dotnet run --project tests/BotExportSmoke -- --android
```

The first command verifies generated recipes and builds/runs the portable runtime test with the existing SQLite migrations. The optional switches build actual packages and check their file signatures. These tests are not a substitute for starting the outputs on the target OS with a real bot token. Keep the central TBC installation restricted to trusted users: its existing lack of authentication also applies to export downloads.
