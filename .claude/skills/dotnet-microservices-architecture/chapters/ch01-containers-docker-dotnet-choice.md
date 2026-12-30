# Chapter 1: [Containerized] Containers, Docker, and Choosing .NET vs .NET Framework

*Source: .NET Microservices: Architecture for Containerized .NET Applications, ch. 1–2. Depth: reference.*

## Core Idea
A container packages one process plus its dependencies into an immutable image; for new microservices pick modern .NET (cross-platform, small, fast) on Linux containers and reserve .NET Framework / Windows containers for lift-and-shift of legacy apps.

## Frameworks Introduced
- **Container vs VM**: VMs virtualize hardware and carry a full guest OS; containers share the host kernel and isolate processes, so they start in seconds and pack densely.
  - When to use containers: microservices, CI/CD-built immutable artifacts, high-density hosting.
  - When a VM still fits: strong isolation needs, OS-level customization (Hyper-V isolation gives per-container VM if needed).
- **Docker taxonomy**: Dockerfile → `docker build` → image (layered, immutable) → tag → push to registry (Docker Hub, Azure Container Registry) → `docker run` creates a container (writable layer on top). Multi-container apps are described in `docker-compose.yml`; clusters are run by an orchestrator.
- **.NET choice decision table** (see Reference Tables).

## Key Concepts
- **Image**: read-only, layered package of app + dependencies; the unit you version and ship.
- **Container**: a running instance of an image; ephemeral and stateless by default.
- **Registry**: service storing images (Docker Hub, ACR, private registries).
- **Multi-arch image / manifest**: one tag resolving to the right Linux or Windows image for the host.
- **Multi-stage build**: SDK image builds, small runtime image (`aspnetcore`) runs; keeps production images minimal.
- **Official images**: `mcr.microsoft.com/dotnet/sdk`, `.../aspnetcore`, `.../runtime`, `.../runtime-deps` (for self-contained apps).
- **Host OS targeting**: Linux images (Debian/Alpine) are smaller and the default; Windows Nano Server for .NET on Windows; Windows Server Core only for .NET Framework.

## Mental Models
- Think of a container as **a process with packaged dependencies**, not a lightweight VM: when the ENTRYPOINT process exits, the container is gone.
- Use **"build once, run anywhere"**: the same image moves from dev to QA to prod; only configuration (environment variables) changes.
- Use **dev images for building, runtime images for running** — never ship the SDK to production.

## Anti-patterns
- **Shipping SDK images to production**: larger attack surface and slower pulls.
- **Choosing .NET Framework for green-field microservices**: no Linux, heavier images, slower start; only justified by hard dependencies (WCF server, Web Forms, WF, unsupported NuGet packages).
- **Storing business state in the container filesystem**: lost when the container is rescheduled (see ch02).

## Reference Tables

| Architecture / app type | Linux containers | Windows containers |
|---|---|---|
| Microservices on containers | .NET 7 | .NET 7 |
| Monolithic app | .NET 7 | .NET Framework or .NET 7 |
| Best-in-class performance and scalability | .NET 7 | .NET 7 |
| Windows Server legacy (brown-field) migration | — | .NET Framework |
| New container-based development (green-field) | .NET 7 | .NET 7 |
| ASP.NET Core | .NET 7 | .NET 7 (recommended) or .NET Framework |
| ASP.NET 4 (MVC 5, Web API 2, Web Forms) | — | .NET Framework |
| WCF, WF, other legacy | CoreWCF / WCF client only | .NET Framework |

| Image | Use |
|---|---|
| `mcr.microsoft.com/dotnet/sdk` | build/compile stage, dev inner loop |
| `mcr.microsoft.com/dotnet/aspnetcore` | run ASP.NET Core apps in production |
| `mcr.microsoft.com/dotnet/runtime` | run console/worker apps |
| `mcr.microsoft.com/dotnet/runtime-deps` | run self-contained / trimmed apps |

## Key Takeaways
1. Default to modern .NET on Linux containers for every new microservice.
2. Use .NET Framework containers only to lift-and-shift legacy Windows apps you cannot port yet.
3. Use multi-stage Dockerfiles: SDK to build, `aspnetcore` runtime to run.
4. Treat images as immutable, versioned artifacts promoted across environments.
5. Containers are disposable processes; persist state outside them.

## Connects To
- **ch02**: container design principles and state management.
- **ch04**: Docker development workflow, docker-compose, orchestrators.
- **ch17**: [Cloud Native] containers, AKS, ACR in production.
