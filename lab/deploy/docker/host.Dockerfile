# syntax=docker/dockerfile:1
# Minimal Native AOT chiseled image for server/Nalix.Harness.Host. Build context = lab/.
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble-aot AS build
WORKDIR /src

# Restore layer: props + project files only (cached until dependencies change).
COPY Directory.Build.props Directory.Build.targets Directory.Packages.props nuget.config ./
COPY contracts/Directory.Build.props contracts/
COPY contracts/Nalix.Harness.Contracts/Nalix.Harness.Contracts.csproj contracts/Nalix.Harness.Contracts/
COPY server/Nalix.Harness.Host/Nalix.Harness.Host.csproj server/Nalix.Harness.Host/
RUN dotnet restore server/Nalix.Harness.Host/Nalix.Harness.Host.csproj -r linux-x64

# Sources (changes here do not invalidate the restore layer).
COPY libs/ libs/
COPY contracts/ contracts/
COPY server/ server/

RUN dotnet publish server/Nalix.Harness.Host/Nalix.Harness.Host.csproj \
    -c Release \
    -r linux-x64 \
    --no-restore \
    -p:PublishAot=true \
    -p:IlcResilient=false \
    -p:StripSymbols=true \
    -p:InvariantGlobalization=true \
    -o /out \
 && rm -f /out/*.dbg /out/*.pdb /out/*.xml \
 && test -x /out/Nalix.Harness.Host \
 && test ! -f /out/Nalix.Harness.Host.dll \
 && mkdir -p /var/lib/nalix-harness/data /var/lib/nalix-harness/identity

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble-chiseled AS final
ARG VERSION=dev
ARG REVISION=unknown
LABEL org.opencontainers.image.title="Nalix.Harness.Host" \
      org.opencontainers.image.description="Native AOT performance and protocol benchmark server for Nalix" \
      org.opencontainers.image.source="https://github.com/ppn-systems/nalix" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${REVISION}" \
      org.opencontainers.image.licenses="Apache-2.0"
WORKDIR /app
COPY --from=build /out/Nalix.Harness.Host /app/Nalix.Harness.Host
# 1654 = APP_UID of the .NET chiseled images; named volumes inherit this ownership on first mount.
COPY --from=build --chown=1654:1654 /var/lib/nalix-harness /var/lib/nalix-harness
ENV NALIX_BASE_PATH=/var/lib/nalix-harness/data
EXPOSE 57206/tcp 57207/tcp
USER $APP_UID
ENTRYPOINT ["/app/Nalix.Harness.Host"]
