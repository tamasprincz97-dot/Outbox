# Chapter 4: [Containerized] Resiliency, Health, Orchestrators, and the Docker Development Workflow

*Source: .NET Microservices: Architecture for Containerized .NET Applications, end of ch. 3 and ch. 4. Depth: reference.*

## Core Idea
A microservice must survive restarts on any node (compute resilience) without losing or corrupting state (data resilience), report health so the orchestrator can self-heal, write logs to stdout, and be built through a repeatable Dockerfile → image → docker-compose → orchestrator workflow.

## Frameworks Introduced
- **Two kinds of resilience**: *compute* (the process can be killed and restarted anywhere) and *state/data* (no loss, stays consistent). Upgrades need health signals to decide roll-forward vs roll-back.
- **Health vs diagnostics**: health = current state for automated action (liveness, readiness); diagnostics = logs/traces for humans.
  - *Liveness*: can the service accept and answer requests?
  - *Readiness*: are its dependencies (DB, broker) ready?
- **Logs as event streams** (12-factor XI): write to stdout; let the platform collect and route (Azure Monitor, Splunk, EventFlow). Agree on one log format across teams; correlate across services.
- **Orchestrators** take over scheduling, scaling, service discovery, health-based restart: Kubernetes / AKS, Azure Container Apps (serverless containers), Service Fabric (legacy). Deploy to Kubernetes with Helm charts.
- **Docker app development workflow (6 steps)**:
  1. Code the service (VS / VS Code + Docker Desktop).
  2. Write a Dockerfile from an official .NET base image.
  3. Build custom images (`docker build`, or VS F5).
  4. Compose multi-container apps in `docker-compose.yml` (+ `docker-compose.override.yml` for environment-specific settings).
  5. Build and run (`docker-compose up`).
  6. Test against the local Docker host; then push to registry and deploy.
- **Multi-stage Dockerfile**: `base` (aspnet runtime) → `build` (sdk; restore, build) → `publish` → `final` (copy published output onto base). Copy `.csproj` files and restore first to exploit layer caching; in big solutions restore once at solution level.

## Key Concepts
- **ENTRYPOINT**: the process whose lifetime is the container's lifetime.
- **docker-compose.override.yml**: per-environment overrides (connection strings, ports, env vars) merged with the base file.
- **Multi-arch tag**: `mcr.microsoft.com/dotnet/aspnet:7.0` resolves per host OS; explicit tags like `7.0-bullseye-slim`, `7.0-nanoserver-ltsc2022`.
- **Helm chart**: templated Kubernetes manifests for repeatable deployments.
- **Service discovery in orchestrators**: DNS names for services; container name resolves inside the compose network.

## Mental Models
- Think of the orchestrator as **the platform that owns failure recovery**; your service's job is to be restartable and to tell the truth about its health.
- Use **"don't upgrade an unhealthy cluster"**: health signals gate rollouts.
- Treat **the database container as dev/test only**; production databases live outside containers (HA managed services).

## Anti-patterns
- **Services that route/store their own logs**: couples app to log infrastructure.
- **`dotnet restore/build` at container start**: slow, non-deterministic startup; precompile at build time.
- **Building infrastructure plumbing yourself**: use an orchestrator; teams should focus on business problems.
- **Running production databases in containers** for convenience.

## Code Examples
```dockerfile
FROM mcr.microsoft.com/dotnet/aspnet:7.0 AS base
WORKDIR /app
EXPOSE 80

FROM mcr.microsoft.com/dotnet/sdk:7.0 AS build
WORKDIR /src
COPY . .
RUN dotnet restore src/Services/Catalog/Catalog.API/Catalog.API.csproj
WORKDIR /src/src/Services/Catalog/Catalog.API
RUN dotnet publish Catalog.API.csproj -c Release -o /app

FROM base AS final
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet", "Catalog.API.dll"]
```
- **What it demonstrates**: SDK only in the build stage; the final image carries only runtime + published output.

## Reference Tables

| Orchestrator (book era) | Notes |
|---|---|
| Kubernetes | de facto standard; scheduling, scaling, discovery, self-healing |
| Azure Kubernetes Service (AKS) | managed Kubernetes control plane |
| Azure Container Apps | serverless containers (KEDA/Dapr-based) |
| Service Fabric | older Microsoft orchestrator, mostly Windows/stateful |

| .NET image variant | Scenario |
|---|---|
| sdk | development and build |
| aspnet | ASP.NET Core production |
| runtime | .NET console/worker production |
| runtime-deps | self-contained apps |

## Key Takeaways
1. Design for restart anywhere: stateless compute, durable external state.
2. Expose liveness and readiness health checks (ch15 shows implementation).
3. Log to stdout in a shared structured format; let the platform aggregate.
4. Use multi-stage Dockerfiles and compose override files per environment.
5. Let Kubernetes/AKS handle discovery, scaling, and self-healing; deploy with Helm.

## Connects To
- **ch05**: docker-compose for eShopOnContainers, DB and Redis containers.
- **ch14**: retries, circuit breakers (Polly) for partial failure.
- **ch15**: ASP.NET Core health checks implementation.
- **ch17, ch22**: [Cloud Native] AKS scaling and monitoring.
