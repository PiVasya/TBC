FROM mcr.microsoft.com/dotnet/runtime-deps:10.0 AS container
WORKDIR /app
COPY --from=publish /publish/BotCode /app/bot
RUN mkdir -p /data && chown "$APP_UID" /data && chmod 700 /data
ENV DOTNET_BUNDLE_EXTRACT_BASE_DIR=/data/.net
USER $APP_UID
VOLUME ["/data"]
EXPOSE 8080
STOPSIGNAL SIGTERM
ENTRYPOINT ["/app/bot"]
