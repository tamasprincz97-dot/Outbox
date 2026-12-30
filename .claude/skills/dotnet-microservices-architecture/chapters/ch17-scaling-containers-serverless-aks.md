# Chapter 17: [Cloud Native] Scaling — Containers, Orchestrators, Serverless, AKS, KEDA

*Source: Architecting Cloud Native .NET Applications for Azure, ch. 3. Depth: reference.*

## Core Idea
Scale cloud-native systems out, not up: package services as immutable containers, let Kubernetes (AKS) place and replicate them declaratively, push short event-triggered background work to Azure Functions, and bridge the two with KEDA for event-driven autoscaling.

## Frameworks Introduced
- **Monolith limits**: single-machine hosting, scale-the-whole-thing, environment drift, high coupling, single stack, risky full redeploys.
- **Container benefits**: reproducible environments, isolation, text-defined (Dockerfile) and versioned, immutable, independently deployable/scalable parts.
- **Kubernetes on AKS**: managed control plane; cluster → nodes → pods; two scaling dimensions (pod replicas, node count). Prefer **declarative manifests** (`kubectl apply -f`, `kubectl diff`) over imperative commands; deployments support rolling updates and rollback.
- **When containers/orchestrators fit**: high uptime and scale, many services, frequent deploys. **Avoid** when the app is small, rarely changes, or the team can't absorb Kubernetes complexity — consider App Service / VMs / functions.
- **Local Kubernetes**: Docker Desktop's K8s or Minikube; Visual Studio "Add Docker Support"/"Container Orchestrator Support"; VS Code Docker extension.
- **Serverless (Azure Functions)**:
  - Microservice = many operations responding to requests; function = one short operation responding to a trigger (HTTP, queue, timer, blob, Service Bus).
  - Good for: background/async tasks off the user's path (send email from a queue message, image optimization), infrequent workloads, spiky load.
  - Watch: **cold start** (premium plan pre-warmed instances mitigate), execution time limits (5 min default on consumption, 30 min+ premium), complexity of yet another model. **Durable Functions** enable long-running orchestrations (relevant to sagas: function-chaining, fan-out/fan-in, human interaction with timers).
- **Functions in containers / on Kubernetes**: `func init --docker`; custom images; **KEDA** (Kubernetes Event-Driven Autoscaling, CNCF) feeds event-source metrics (queue length, etc.) to the Horizontal Pod Autoscaler, including scale to zero.
- **Azure deployment targets**: AKS (full orchestration), Azure Container Registry (ACR; push from CI, not manually; ACR Tasks build in cloud), App Service for Containers (simple single-container web apps), Azure Container Instances (single containers, quick jobs, no orchestration), Bridge to Kubernetes (debug locally against a cluster).
- **Scaling approaches**: scale up (bigger instances; simple, limited) vs scale out (more instances; cloud-native default) — AKS: Horizontal Pod Autoscaler, cluster autoscaler, virtual nodes (burst to ACI).

## Key Concepts
- **Pod**: smallest deployable unit; one or more co-scheduled containers.
- **Node**: VM running pods.
- **Desired state**: declarative manifest the cluster continually reconciles to.
- **Cold start**: latency provisioning a new function instance.
- **KEDA**: event-driven autoscaler for Kubernetes workloads.
- **HPA**: Horizontal Pod Autoscaler (CPU/memory/custom metrics).

## Mental Models
- Think **"cattle, not pets"**: any instance can be killed and replaced; design for it.
- Use **functions for the edges of a workflow** (notifications, transformations), **services for the core domain**.
- Use **queue length as the scaling signal** for message consumers (KEDA), not CPU.

## Anti-patterns
- **Manual `docker push` to production registries** — build pipelines should push.
- **Imperative kubectl in production** — no audit trail, no repeatability.
- **Long-running or memory-heavy work in consumption-plan functions**.
- **Adopting Kubernetes for one small app**.

## Reference Tables

| Option | Use when | Trade-off |
|---|---|---|
| AKS | many services, high scale/uptime | operational complexity |
| App Service for Containers | single web container | limited orchestration |
| Azure Container Instances | short jobs, burst, no orchestration | no service discovery/scaling logic |
| Azure Functions | event-triggered short tasks | cold start, time limits |
| Functions on K8s + KEDA | unify tooling, event-driven scale | lose built-in Functions scaling |

## Key Takeaways
1. Scale out with containers + Kubernetes; describe desired state declaratively.
2. Push images from CI to ACR; deploy with Helm/manifests.
3. Offload short background tasks to Azure Functions; use Durable Functions for long workflows.
4. Use KEDA to scale message-driven consumers on queue depth.
5. Don't adopt orchestrators when the app's size doesn't justify them.

## Connects To
- **ch04**: Docker workflow and orchestrators (containerized book).
- **ch16**: eShop on AKS with Helm.
- **ch23**: CI/CD and infrastructure as code.
