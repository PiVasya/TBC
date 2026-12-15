FROM scratch AS binary-artifact
COPY --from=publish /publish/__BINARY__ /artifact
