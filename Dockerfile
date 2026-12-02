FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY CodexAgentPlatform.Application/CodexAgentPlatform.Application.csproj CodexAgentPlatform.Application/
COPY CodexAgentPlatform.Infrastructure/CodexAgentPlatform.Infrastructure.csproj CodexAgentPlatform.Infrastructure/
COPY CodexAgentPlatform/CodexAgentPlatform.csproj CodexAgentPlatform/
RUN dotnet restore CodexAgentPlatform/CodexAgentPlatform.csproj
COPY CodexAgentPlatform.Application/ CodexAgentPlatform.Application/
COPY CodexAgentPlatform.Infrastructure/ CodexAgentPlatform.Infrastructure/
COPY CodexAgentPlatform/ CodexAgentPlatform/
RUN dotnet publish CodexAgentPlatform/CodexAgentPlatform.csproj -c Release --no-restore -o /publish \
    && test -s /publish/wwwroot/_framework/blazor.web.js

FROM node:24-bookworm-slim AS codex
ARG CODEX_VERSION=0.167.0
RUN npm install --global "@openai/codex@${CODEX_VERSION}" \
    && codex --version

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
USER root
RUN apt-get update \
    && apt-get install -y --no-install-recommends bubblewrap ca-certificates ffmpeg git python3 python3-venv \
    && rm -rf /var/lib/apt/lists/* \
    && install -d -o app -g app -m 0700 /data /workspaces
COPY --from=codex /usr/local/bin/node /usr/local/bin/node
COPY --from=codex /usr/local/lib/node_modules/npm /usr/local/lib/node_modules/npm
COPY --from=codex /usr/local/lib/node_modules/@openai/codex /usr/local/lib/node_modules/@openai/codex
RUN ln -s /usr/local/lib/node_modules/@openai/codex/bin/codex.js /usr/local/bin/codex \
    && ln -s /usr/local/lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm \
    && ln -s /usr/local/lib/node_modules/npm/bin/npx-cli.js /usr/local/bin/npx \
    && npm --version && ffmpeg -version && ffprobe -version
ARG PLAYWRIGHT_VERSION=1.65.2
RUN PLAYWRIGHT_BROWSERS_PATH=/usr/local/share/playwright npm exec --yes --package="playwright@${PLAYWRIGHT_VERSION}" \
      -- playwright install --with-deps --only-shell chromium \
    && shell_path="$(find /usr/local/share/playwright -type f -name chrome-headless-shell -print -quit)" \
    && test -x "$shell_path" \
    && ln -s "$shell_path" /usr/local/bin/chromium \
    && chromium --version \
    && rm -rf /var/lib/apt/lists/* /root/.npm
WORKDIR /app
COPY --from=build /publish/ ./
ENV Platform__Data=/data \
    Platform__Workspaces=/workspaces \
    Platform__CodexExecutable=/usr/local/bin/codex
EXPOSE 8443
ARG PLATFORM_VERSION=development
RUN printf '%s\n' "$PLATFORM_VERSION" > /app/platform-version
USER app
ENTRYPOINT ["dotnet", "CodexAgentPlatform.dll"]
