FROM mcr.microsoft.com/dotnet/aspnet:8.0-alpine3.18 AS base
WORKDIR /app
# hadolint ignore=DL3018
RUN apk add --no-cache tzdata icu-libs ca-certificates && update-ca-certificates

# The e-mail templates are plain HTML: render them once on the build machine, never under emulation.
FROM --platform=$BUILDPLATFORM oven/bun:1.2.13 AS emails
WORKDIR /src
COPY ["App/Templates/Email/package.json", "App/Templates/Email/package.json"]
COPY ["App/Templates/Email/bun.lock", "App/Templates/Email/bun.lock"]
WORKDIR "/src/App/Templates/Email"
RUN bun install --frozen-lockfile
WORKDIR /src
COPY . .
WORKDIR "/src/App/Templates/Email"
RUN bun run email export -p --outDir templates

# One native build for both architectures: `dotnet publish` output is portable (no RID), so it is
# compiled once on the build machine and copied into each target's final stage. Restore has its own
# layer, keyed only by the project and lock files.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:8.0-alpine3.18 AS build
WORKDIR /src
COPY ["App/App.csproj", "App/packages.lock.json", "App/"]
COPY ["Domain/Domain.csproj", "Domain/packages.lock.json", "Domain/"]
RUN dotnet restore "App/App.csproj"
COPY . .
COPY --from=emails "/src/App/Templates/Email/templates" "/src/App/Templates/Email/templates"
WORKDIR "/src/App"
RUN dotnet publish "App.csproj" -c Release --no-restore -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=0
ENTRYPOINT ["dotnet", "App.dll"]
