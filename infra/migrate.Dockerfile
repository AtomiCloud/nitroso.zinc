# The heavy work (restore, compile, EF bundle) runs natively on the build machine for each target;
# the final stage is still the target architecture's SDK image, so the image keeps the same contents.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:8.0-alpine3.18 AS bundle
# hadolint ignore=DL3018
RUN apk add --no-cache tzdata icu-libs ca-certificates && update-ca-certificates
ARG TARGETARCH
RUN addgroup -g 1000 dotnet  && adduser -G dotnet -u 1000 dotnet -D
USER dotnet
WORKDIR /app
COPY --chown=dotnet ["App/App.csproj", "App/packages.lock.json", "App/"]
COPY --chown=dotnet ["Domain/Domain.csproj", "Domain/packages.lock.json", "Domain/"]
RUN dotnet restore -a $TARGETARCH "App/App.csproj"
COPY --chown=dotnet . .
WORKDIR /app
# pinned to the EF Core major the app is built on: the unpinned latest
# dotnet-ef targets a newer runtime and fails to install on the 8.0 SDK
RUN dotnet tool install --global dotnet-ef --version 8.0.2
ENV PATH="$PATH:/home/dotnet/.dotnet/tools"
ENV LANDSCAPE=lapras
RUN case "$TARGETARCH" in \
      amd64) RID=linux-musl-x64 ;; \
      arm64) RID=linux-musl-arm64 ;; \
      *) echo "Unsupported target architecture: $TARGETARCH" >&2; exit 1 ;; \
    esac && dotnet-ef migrations bundle --project ./App --target-runtime "$RID"

FROM mcr.microsoft.com/dotnet/sdk:8.0-alpine3.18 AS builder
# hadolint ignore=DL3018
RUN apk add --no-cache tzdata icu-libs ca-certificates && update-ca-certificates
RUN addgroup -g 1000 dotnet  && adduser -G dotnet -u 1000 dotnet -D
USER dotnet
WORKDIR /app
# dotnet-ef has a per-architecture launcher, so it is installed here for the target (a few seconds,
# not the compile); everything built above is copied from the native stage.
RUN dotnet tool install --global dotnet-ef --version 8.0.2
COPY --from=bundle --chown=dotnet /app /app
COPY --from=bundle --chown=dotnet /home/dotnet/.nuget /home/dotnet/.nuget
COPY --from=bundle --chown=dotnet /home/dotnet/.local /home/dotnet/.local
ENV PATH="$PATH:/home/dotnet/.dotnet/tools"
ENV LANDSCAPE=lapras
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=0
CMD [ "./efbundle" ]
