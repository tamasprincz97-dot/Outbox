# One image per sample app; compose.yml passes PROJECT (relative to samples/) and APP (the assembly name).
# Build context: the repository root, because the apps reference the library projects.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG PROJECT
WORKDIR /src
COPY . .
RUN dotnet publish "samples/${PROJECT}" -c Release -o /app -p:RunAnalyzers=false -p:GeneratePackageOnBuild=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG APP
ENV APP_DLL=${APP}.dll
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["sh", "-c", "exec dotnet \"$APP_DLL\""]
