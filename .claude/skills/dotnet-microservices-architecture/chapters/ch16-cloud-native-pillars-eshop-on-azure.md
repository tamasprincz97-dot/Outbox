# Chapter 16: [Cloud Native] Cloud-Native Pillars, Twelve-Factor, Dapr, and eShopOnContainers Mapped to Azure

*Source: Architecting Cloud Native .NET Applications for Azure, ch. 1–2. Depth: reference.*

## Core Idea
Cloud-native systems rest on six pillars — the cloud, modern (Twelve-Factor) design, microservices, containers, backing services, and automation — and eShopOnContainers maps cleanly onto Azure: AKS for compute, API Management/Ocelot/Application Gateway for ingress, Azure SQL / Azure Cache for Redis / Cosmos DB (Mongo API) for data, Azure Service Bus topics for the event bus, Application Insights for health, App Configuration + Key Vault for configuration.

## Frameworks Introduced
- **Cloud-native pillars**: cloud (elastic, managed), modern design (12+3 factors), microservices, containers, backing services (managed DB, cache, broker attached by URL), automation (CI/CD, IaC).
- **Twelve-Factor App** (+3 from *Beyond the Twelve-Factor App*): 1 codebase per service; 2 isolated dependencies; 3 externalized configuration; 4 backing services as attachable resources; 5 strict build/release/run; 6 stateless processes; 7 port binding; 8 scale out via processes; 9 disposability (fast start, graceful stop); 10 dev/prod parity; 11 logs as event streams; 12 admin processes as one-offs; **13 API first; 14 telemetry; 15 authentication/authorization from the start**.
- **Azure Well-Architected Framework** pillars: cost optimization, operational excellence, performance efficiency, reliability, security.
- **Microservice challenges** (pointers to later chapters): communication (gateway? direct HTTP vs messaging), resiliency, distributed data (queries + transactions across services), secrets.
- **Dapr** (Distributed Application Runtime): sidecar runtime exposing building blocks (service invocation, state, pub/sub, bindings, actors, secrets, observability…) over HTTP/gRPC with pluggable components; SDKs for .NET and others; portable across environments. The book flags it as having "potential to have a profound impact" — see the *Dapr for .NET Developers* eBook. (Dapr pub/sub + outbox and Dapr Workflow have since matured — relevant alternatives to a hand-rolled event bus and saga.)
- **Candidate apps / modernization**: rehost, refactor, rearchitect/rebuild; cloud-native fits apps needing rapid change, scale, and resilience.
- **eShopOnContainers → Azure mapping**: see table.
- **Helm deployment**: charts in `/k8s/helm`, "deploy all" script; Helm 3 removed Tiller.
- **Serverless fit**: eShop's marketing campaign tracker is an Azure Function — small, non-customer-facing, single operation.
- **Centralized configuration**: Azure App Configuration (feature flags, labels, point-in-time) + Azure Key Vault (secrets, keys, certs); eShop reads settings from environment/Key Vault.

## Key Concepts
- **Backing service**: attached resource addressed by URL/config, swappable.
- **BFF**: one gateway per client type (web vs mobile).
- **Azure API Management**: gateway + Azure portal (admin) + developer portal; policies, keys, JWT validation, transformations.
- **Application Gateway Ingress Controller (AGIC)**: AKS pods behind Azure Application Gateway.
- **Helm chart**: versioned, templated Kubernetes manifests.

## Mental Models
- Think of **Twelve-Factor as the checklist that makes containers + orchestrators work**: stateless, disposable, config-driven processes.
- Use **managed backing services in production, containers in dev** — same code, different connection strings.
- Treat **Dapr as "infrastructure code you don't have to write"** — the same role eShop's custom EventBus plays, productized.

## Anti-patterns
- **Configuration baked into images** (violates factor 3).
- **Stateful service instances** (violates factor 6; breaks scale-out).
- **Hand-rolled infrastructure where a managed service exists** (brokers, caches, gateways).

## Reference Tables

| eShop need | Local/dev | Azure production |
|---|---|---|
| Orchestration | Docker Compose / local K8s | Azure Kubernetes Service (Helm) |
| API gateway | Ocelot (later Envoy) | Azure API Management, Application Gateway (AGIC) |
| Relational data | SQL Server container | Azure SQL Database (elastic pools) |
| Basket cache | Redis container | Azure Cache for Redis |
| Locations (Mongo) | MongoDB container | Cosmos DB API for MongoDB |
| Event bus | RabbitMQ | Azure Service Bus topics/subscriptions |
| Health/telemetry | HealthChecks.UI | Application Insights / Azure Monitor |
| Config/secrets | env vars, user secrets | App Configuration + Key Vault |
| Small jobs | — | Azure Functions |

## Key Takeaways
1. Design services to the 12+3 factors; they are prerequisites for orchestration and scaling.
2. Map each backing service to a managed Azure equivalent in production.
3. Use Service Bus topics as the production event bus for pub/sub integration events.
4. Deploy to AKS with Helm; automate everything.
5. Evaluate Dapr for pub/sub, state, and workflow plumbing instead of custom building blocks.

## Connects To
- **ch05**: eShop architecture from the containerized book.
- **ch17**: scaling containers and serverless.
- **ch18**: communication patterns and Azure messaging.
