# OPTIONAL: runs the integration tests on Linux x64 with ODC's 1 GB memory cap. Local testing on
# Windows does not need this (see local-test/README.md).
#   docker build --platform linux/amd64 -t localocr-integration-tests .
#   docker run --rm --platform linux/amd64 --memory=1g --memory-swap=1g --cpus=1 localocr-integration-tests
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish tests/LocalDocumentOcr.IntegrationTests/LocalDocumentOcr.IntegrationTests.csproj \
    -c Release -r linux-x64 --self-contained false -o /app/publish

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "LocalDocumentOcr.IntegrationTests.dll", "-showLiveOutput"]
