# Chapter 12: Deploying microservices

## Core Idea
Pick the most lightweight deployment pattern that meets a service's requirements, evaluating in this order: **Serverless deployment** (p. 416) → **Deploy a service as a container** (p. 393) → **Deploy a service as a VM** (p. 390) → **Language-specific packaging format** (p. 387). Run containers on an orchestrator (Kubernetes), and use a **Service mesh** (p. 380) with **Sidecar** proxies (p. 410) to **separate deployment from release**.

## Frameworks Introduced
- **Four capabilities of a production environment**: (1) **service management interface** (ideally a REST API used by the CLI and the deployment pipeline); (2) **runtime service management** (keep the desired number of instances running, restart crashed ones, reschedule after machine failure); (3) **monitoring** (Ch 11); (4) **request routing** from users to services.
- **Language-specific packaging format** (p. 387): deploy the JAR/WAR, NodeJS source directory, or Go binary onto machines with the runtime pre-installed; one or more instances per machine or even per process (several WARs in one Tomcat).
  - Benefits: fast deployment (few bytes to copy, quick start); efficient resource use.
  - Drawbacks: no encapsulation of the technology stack (ops must know each runtime version); no per-instance resource limits; no isolation between co-located instances; manual placement. Use rarely — mainly early in a migration, alongside the monolith (Ch 13).
- **Deploy a service as a VM** (p. 390): the pipeline bakes a VM image (AMI via Aminator or Packer) containing the runtime and the service; each instance is a VM in an Auto Scaling group behind an ELB. Elastic Beanstalk is the easy path.
  - Benefits: the image encapsulates the stack; full isolation with fixed CPU/memory; mature cloud features (load balancing, autoscaling, scheduling).
  - Drawbacks: inefficient for lightweight NodeJS/Go services (whole OS per instance, fixed VM sizes); slow builds and boots (minutes); you still patch the OS and runtime.
- **Deploy a service as a container** (p. 393): OS-level virtualization. A sandboxed process with its own IP and root filesystem; CPU and memory limits enforced. Build: Dockerfile → `docker build` → `docker tag` with a version → `docker push` to a private registry (layered filesystem, so only changed layers move). Run: `docker run -e ...` with externalized config. Docker Compose for dev/test (single machine only). Orchestrator for production.
  - Benefits: VM-like encapsulation, isolation and resource limits, but images build in seconds, transfer fast, and start fast (no OS boot).
  - Drawbacks: you patch images and runtimes and, unless hosted (GKE, ECS), operate the orchestrator and VMs.
- **Kubernetes (Docker orchestration)**: three functions — **resource management** (a cluster acts as one machine), **scheduling** (by resource requests, affinity/anti-affinity), **service management** (named, versioned services, desired-count healing, load balancing, rolling upgrades and rollbacks). Architecture: master (API server, etcd, scheduler, controller manager) and nodes (kubelet, kube-proxy, pods).
  - Developer-facing objects: **Pod** (one or more containers sharing IP and volumes; ephemeral; may include sidecars), **Deployment** (declarative pod spec + replica count, rolling upgrade and rollback; one Deployment per microservice), **Service** (stable IP + DNS name; infrastructure-provided service discovery; types ClusterIP (default, internal), NodePort (30000–32767, put your own ELB in front), LoadBalancer (auto-provisioned cloud LB, less control)), **ConfigMap**/**Secret** (externalized config as env vars or files).
  - Probes: **readinessProbe** decides whether to route traffic (book example: `/actuator/health` every 20 s after a 30 s delay; default 1 success → ready, 3 failures → not ready); **livenessProbe** decides whether to kill and restart (3 consecutive failures).
- **Zero-downtime deployment**: push a new image tag (e.g., `1.1.0.RELEASE`) → edit the Deployment YAML → `kubectl apply -f`. Kubernetes rolls pods and only terminates old pods once new ones pass readiness. `kubectl rollout undo deployment <name>` rolls back. Limitation: a bug that appears only under production traffic still hits a growing share of users as the rollout continues.
- **Separate deployment from release** (via service mesh, e.g., Istio): (1) deploy the new version with no end-user traffic; (2) test it in production; (3) release to a small number of users; (4) increase the share gradually; (5) roll back on problems, or delete the old version once confident. Automate it in the pipeline with monitoring.
- **Sidecar** (p. 410): cross-cutting concerns in a co-located process/container, such as Istio's Envoy proxy in every pod (Service → source Envoy → destination Envoy → Service).
- **Serverless deployment** (p. 416): upload a ZIP/JAR, AWS Lambda runs as many instances as needed and charges per request (time × memory). Triggers: HTTP via AWS API Gateway; AWS service events (S3, DynamoDB, Kinesis, SES); schedules/cron; direct web-service invocation (sync or async).
  - Benefits: AWS integration, no system administration, elasticity, usage-based pricing.
  - Drawbacks: **long-tail latency** (cold starts, worst for Java); **limited event/request programming model**, so it is not for long-running services such as a consumer of a third-party message broker.

## Key Concepts
- **Pets vs cattle**: hand-tended long-lived servers vs immutable, disposable machines that are recreated, not reconfigured.
- **Container image / registry / tag**: filesystem image of app + runtime; the image store (Docker Hub public, ECR/private); a version suffix such as `:1.0.0.RELEASE`.
- **Rollout**: each Deployment update is recorded, enabling `rollout undo`.
- **Istio**: control plane (Pilot configures routing from infrastructure state; Mixer handles telemetry and policies) + data plane (Envoy sidecars). Feature groups: traffic management, security (TLS), telemetry, policy enforcement.
- **VirtualService / DestinationRule**: Istio routing rules per hostname (match on headers, weighted destinations) / subsets of pods by label (`version: v1`) and traffic policies.
- **Istio conventions**: port names `<protocol>[-<suffix>]` (`http`, `http2`, `grpc`, `mongo`, `redis`), otherwise treated as plain TCP; an `app` label on pods; version in the Deployment name (`ftgo-consumer-service-v2`) and a `version` label.
- **Undifferentiated heavy lifting**: Amazon's term for system administration that adds no business value.

## Mental Models
- Ask "can this run as a function?" first, then a container, then a VM. Fall back to language packages only for a handful of services or during early migration.
- Think of a container image as the service's deployment API: ops runs `docker run`/`kubectl apply`, not a runbook of installs.
- Treat readiness as "send me traffic" and liveness as "kill me". Mixing them up causes restart storms or black-holed requests.
- Treat staging as a filter, not a guarantee. Deploy dark into production, test it there, then release by traffic percentage.

## Anti-patterns
- **`docker run` as a production strategy**: single machine, no handling of machine crashes.
- **Docker Compose in production**: limited to one host.
- **Deploying without resource requests/limits** on an orchestrator: the scheduler can't place pods well, and noisy neighbors appear.
- **Rolling upgrade as the only safety net**: bugs that show up only under production traffic reach an ever-larger share of users before rollback.
- **Self-hosted serverless frameworks** (OpenWhisk, Fission): the author is skeptical — you still manage infrastructure but accept serverless's constrained model.
- **Long-lived broker consumers on Lambda**: wrong programming model.

## Code Examples
Dockerfile for Restaurant Service (Listing 12.1; the PDF scrambled the line order and callouts, so this is reconstructed in logical order):
```dockerfile
FROM openjdk:8u171-jre-alpine
RUN apk --no-cache add curl
CMD java ${JAVA_OPTS} -jar ftgo-restaurant-service.jar
HEALTHCHECK --start-period=30s --interval=5s \
  CMD curl http://localhost:8080/actuator/health || exit 1
COPY build/libs/ftgo-restaurant-service.jar .
```
- **What it demonstrates**: a minimal JRE base image, the service JAR, a startup command parameterized by environment, and the Ch 11 Health check API wired into the container runtime (5 s interval after a 30 s start period). The ASP.NET Core equivalent: `FROM mcr.microsoft.com/dotnet/aspnet:<ver>`, `COPY` the publish output, `ENTRYPOINT ["dotnet","Svc.dll"]`, health at `/health` (or `dotnet publish /t:PublishContainer`).

## Reference Tables
**Deployment patterns compared**

| Pattern | Encapsulates stack | Isolation / limits | Deploy & start speed | Resource efficiency | Ops burden | Use when |
|---|---|---|---|---|---|---|
| Language-specific package | No | No | Fast | High | High (per-runtime knowledge, manual placement) | Few services / early migration |
| Service as VM | Yes | Full | Slow (minutes) | Low (OS per instance) | Patch OS + runtime | Small simple apps on mature IaaS; heavy JVM services |
| Service as container | Yes | Yes (cgroups) | Fast (seconds) | Good | Patch images; run orchestrator unless hosted | Default for most services |
| Serverless | Yes | Platform-managed | Instant deploy; cold-start latency | Pay per request | Minimal | Event/request-driven, latency-tolerant, stateless |

**Kubernetes Service types**

| Type | Reachable from | Notes |
|---|---|---|
| ClusterIP (default) | Inside cluster only | `http://ftgo-restaurant-service:8080` |
| NodePort | Any node IP at port 30000–32767 | Put your own ELB in front; full control |
| LoadBalancer | Internet via auto-created cloud LB | Less configuration control |

## Worked Example
**Releasing Consumer Service v2 with Istio**

1. *Baseline*: Kubernetes Service `ftgo-consumer-service` (port named `http`) and Deployment `ftgo-consumer-service-v1` (pods labeled `app: ftgo-consumer-service`, `version: v1`). Envoy sidecars injected with `istioctl kube-inject -f … | kubectl apply -f -` or by automatic injection.
2. *Pin traffic to v1*: a DestinationRule defines subsets `v1` (`version: v1`) and `v2` (`version: v2`); a VirtualService for host `ftgo-consumer-service` routes 100% to subset `v1`. Without this rule Istio would load-balance across both versions.
3. *Deploy dark*: create Deployment `ftgo-consumer-service-v2` with `version: v2` pods. No user traffic reaches it.
4. *Test in production*: add a VirtualService match rule — requests with header `testuser` → subset `v2`, everyone else → `v1`.
5. *Canary*: weighted route 95% → v1, 5% → v2; raise the weight step by step to 100% while watching metrics.
6. *Finish*: once v1 gets no traffic, keep it briefly as a fallback, then delete the v1 Deployment.

*Contrast: plain Kubernetes rolling update of Restaurant Service*: `docker build/tag/push …:1.1.0.RELEASE` → edit the image in the Deployment (2 replicas, env vars from `ftgo-db-secret`, readiness/liveness probes on `/actuator/health`) → `kubectl apply -f` → if pods fail to start the rollout stalls → `kubectl rollout undo deployment ftgo-restaurant-service`.

*Serverless variant*: Restaurant Service as Lambda functions `ftgo-create-restaurant` and `ftgo-find-restaurant` (one per endpoint; handlers extend `AbstractAutowiringHttpRequestHandler` → `AbstractHttpHandler`, which returns 500 on uncaught exceptions; the Spring context is created once per container). Packaged in one ZIP by a Gradle `buildZip` task, deployed by `serverless deploy` from `serverless.yml` (env-var config, `timeout: 35`, HTTP paths). It fits because the service has no long-lived Kafka connection.

## Saga Relevance (C#/.NET)
- Saga orchestrators, participants and outbox relays are **long-running message consumers**, which the book places outside Lambda's sweet spot. Run them as containers (Kubernetes Deployments). Serverless suits request-only services such as Restaurant Service.
- During rolling upgrades and canaries, **v1 and v2 run at the same time and in-flight sagas span both**. Keep command/reply/event schemas backward compatible, and persist saga state in a format both versions can read.
- Readiness should include the broker connection and pending migrations; liveness should not (a broker outage shouldn't trigger restart storms). In ASP.NET Core, map separate `/health/ready` and `/health/live` with tagged checks.
- Docker Compose (or .NET Aspire's AppHost) is the right tool for running the saga demo locally — DB, broker, services — and for the out-of-process component tests of Ch 10.

## Key Takeaways
1. Evaluate serverless → containers → VMs → language packages; choose the lightest that fits latency and programming-model needs.
2. Containers + Kubernetes are the default for most services: Deployments for healing and rollouts, Services for discovery, ConfigMaps/Secrets for config, probes for health.
3. Always set container resource requests/limits and wire readiness and liveness probes to the Health check API.
4. Version image tags. Roll forward with `kubectl apply`, back with `kubectl rollout undo`.
5. Use a service mesh to deploy dark, test in production with header routing, then shift traffic by weight.
6. Early in a migration it's fine to deploy new services the same way as the monolith; set up Kubernetes once you've gained experience.

## Connects To
- **Ch 3**: service discovery (Kubernetes Services as server-side discovery).
- **Ch 8**: the API gateway exposed through NodePort/LoadBalancer; AWS API Gateway in front of Lambda.
- **Ch 10**: Docker Compose for component and end-to-end tests.
- **Ch 11**: health check API (probes), externalized configuration (env vars, ConfigMaps), service mesh.
- **Ch 13**: deploy early extracted services like the monolith.
- **Continuous delivery, canary releases, blue/green deployment**.
