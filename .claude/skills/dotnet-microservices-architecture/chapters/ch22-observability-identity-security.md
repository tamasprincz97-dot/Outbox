# Chapter 22: [Cloud Native] Monitoring and Health, Cloud-Native Identity, and Cloud-Native Security

*Source: Architecting Cloud Native .NET Applications for Azure, ch. 7–9. Depth: reference.*

## Core Idea
In a distributed system you can only operate what you can observe: ship structured, correlated logs to a central store (Elastic Stack or Azure Monitor), monitor metrics and health, alert before users notice; authenticate with a central identity provider (Azure AD / IdentityServer) using tokens; and secure the platform with least privilege, threat modeling, network isolation, RBAC, Key Vault, and encryption in transit and at rest.

## Frameworks Introduced
- **Observability patterns**: logging, monitoring, alerts.
- **Logging in cloud-native apps**: local files fail (ephemeral containers, many nodes, serverless has no disk, huge volume) → centralized log ingestion and indexing.
  - Structured logging (Serilog levels Verbose→Fatal; tune level at runtime). Err on the side of more logging.
  - **Correlation ID** generated at the start of an interaction and logged in every related message across services — find one message, find them all. (Today: W3C trace context / OpenTelemetry `traceId`.)
  - One log format across all services.
- **Elastic Stack (ELK)**: Logstash (ingest/transform; Serilog HTTP sink → Logstash), Elasticsearch (index/query/aggregate), Kibana (dashboards); on Kubernetes via `KUBE_LOGGING_DESTINATION=elasticsearch`; on Azure via managed Elastic or self-hosted.
- **Azure Monitor**: umbrella for Application Insights, Log Analytics (Kusto/KQL queries), Azure Monitor for Containers (AKS node/pod/container metrics and logs), workbooks/dashboards, alerts (metric/log, action groups). Health checks feed availability reporting.
- **Monitoring scenarios to catch**: a service flapping/restarting, time-of-day slowdowns, post-deploy DB load spikes. Alerts must be actionable to avoid fatigue.
- **Cloud-native identity**: security principal; authentication vs authorization; **Azure Active Directory** (now Entra ID) as managed IdP; **IdentityServer** (OpenID Connect/OAuth 2.0 for ASP.NET Core) for self-hosted scenarios — web apps, SPAs/JavaScript clients (Authorization Code + PKCE), APIs (JWT), service-to-service (client credentials), federation with external IdPs.
- **Cloud-native security**:
  - Threat modeling (what could go wrong, worth mitigating?), **Principle of Least Privilege**, penetration testing / red teams, monitoring for attack patterns, securing the build pipeline (supply-chain attacks, credential scanning, dependency scanning), secure coding, built-in platform security.
  - Network: Virtual Networks, Network Security Groups, private endpoints, VPN/ExpressRoute; Azure CNI for AKS.
  - **Azure RBAC**: security principals (user, group, service principal, managed identity) × roles (built-in/custom; Owner/Contributor/Reader) × scopes (management group → subscription → resource group → resource); deny assignments; check access.
  - **Secrets**: Azure Key Vault (with managed identities); Kubernetes secrets (base64, not encryption — prefer Key Vault CSI driver).
  - **Encryption in transit** (TLS everywhere, mTLS via mesh) and **at rest** (Azure Storage, SQL TDE, Cosmos DB — on by default; customer-managed keys optional).
  - Keep secure: Azure Security Center/Defender recommendations, patching.

## Key Concepts
- **Correlation ID / trace context**: identifier propagated across calls and messages.
- **KQL**: Kusto Query Language for Log Analytics.
- **Security principal / role / scope**: RBAC triad.
- **Managed identity**: Azure-issued identity for a resource; no stored credentials.
- **Least privilege**: grant minimal rights needed.

## Mental Models
- Treat **the correlation ID as the saga's thread** — the same ID should flow through HTTP headers, message `CorrelationId`, and log scopes so a whole distributed business transaction is searchable.
- Think **"know before your users do"**: monitoring + alerts are a product feature.
- Use **identity-based access (managed identity + RBAC) instead of connection-string secrets** wherever Azure supports it.

## Anti-patterns
- **Logging to local files in containers**.
- **Different log formats per service**.
- **No correlation across async messages** (losing the trail at the broker).
- **Single all-powerful DB account** for services.
- **Unreviewed build pipelines** and secrets in source control.
- **Treating Kubernetes secrets as encrypted**.

## Reference Tables

| Need | Azure / OSS choice |
|---|---|
| Central logs | Azure Monitor Logs (Log Analytics) or Elastic Stack |
| App telemetry/tracing | Application Insights (OpenTelemetry today) |
| Container insights | Azure Monitor for Containers |
| Dashboards | Azure dashboards/workbooks, Kibana, Grafana |
| Identity provider | Azure AD (Entra ID), IdentityServer/Duende |
| Secrets | Key Vault + managed identity |
| Network isolation | VNets, NSGs, private endpoints |

## Key Takeaways
1. Centralize structured logs with a correlation ID propagated across HTTP and messages.
2. Monitor metrics and health; alert on conditions before user impact.
3. Use a managed identity provider and token-based auth; validate tokens in each service.
4. Apply least privilege everywhere: DB accounts, RBAC roles, network rules.
5. Store secrets in Key Vault, use managed identities, encrypt in transit and at rest.
6. Secure the build pipeline as rigorously as production.

## Connects To
- **ch15**: health checks and authN/authZ in ASP.NET Core (containerized book).
- **ch21**: mesh-provided telemetry and mTLS.
- **ch23**: secure CI/CD.
