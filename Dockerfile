# OneDrive MCP server
# Release (the k8s nodes are amd64; works from an arm64 machine too):
#   docker buildx build --platform linux/amd64 -t rockylhotka/marimer-onedrive-mcp:<version> --push .
# Never push a `latest` tag (see docs/design.md, Deployment).

# Build on the build machine's own platform and cross-compile, because the .NET SDK crashes
# under QEMU emulation.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src

COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/OneDriveMcp/OneDriveMcp.csproj src/OneDriveMcp/
RUN dotnet restore src/OneDriveMcp/OneDriveMcp.csproj -a $TARGETARCH

COPY src/OneDriveMcp/ src/OneDriveMcp/
RUN dotnet publish src/OneDriveMcp/OneDriveMcp.csproj -c Release -a $TARGETARCH --no-restore \
    -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# `onedrive-mcp signin <account>` and friends, for `kubectl exec`.
RUN printf '#!/bin/sh\ncd /app && exec dotnet /app/OneDriveMcp.dll "$@"\n' > /usr/local/bin/onedrive-mcp \
    && chmod 755 /usr/local/bin/onedrive-mcp \
    && mkdir -p /data /staging && chown app:app /data /staging

COPY --from=build /app/publish .

ENV ASPNETCORE_HTTP_PORTS=8080 \
    OneDrive__DataPath=/data \
    Attachments__Directory=/staging
EXPOSE 8080
VOLUME /data

# The image's built-in non-root user (uid 1654).
USER app

ENTRYPOINT ["dotnet", "OneDriveMcp.dll"]
