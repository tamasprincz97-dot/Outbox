# Chapter 23: [Cloud Native] DevOps — Source Control Strategy, CI/CD, Feature Flags, Infrastructure as Code, and Book Summary

*Source: Architecting Cloud Native .NET Applications for Azure, ch. 10–11. Depth: reference.*

## Core Idea
Cloud-native only pays off with automation: every microservice gets its own build pipeline producing a versioned artifact, releases apply environment configuration and deploy, feature flags decouple deploy from release, and all infrastructure is declared as code (ARM/Bicep, Terraform, Azure CLI, CNAB).

## Frameworks Introduced
- **Tooling**: Azure DevOps (Boards, Repos, Pipelines, Test Plans, Artifacts) and GitHub (Actions, Issues, Packages, Codespaces); both full-featured.
- **Source control strategy**:
  - *Repository per microservice*: clear ownership, independent versioning and pipelines; cost: cross-service changes span repos, shared code via packages, discoverability.
  - *Single repository (monorepo)*: atomic cross-cutting changes, shared tooling, single source of truth; cost: pipeline scoping, access control granularity, scale. eShopOnContainers is a monorepo.
  - *Standard directory structure* per service (src/, tests/, docs/, build/, deploy/) regardless of choice.
- **Task management**: work items/boards linked to commits and PRs.
- **CI/CD pipelines**: build stage (restore, build, test, publish artifact/image) → release stage (pick artifact, apply environment config, deploy to stage with approvals/gates). YAML pipelines (`azure-pipelines.yml`) versioned with code. **"Everybody gets a build pipeline"** — one per microservice, triggered by path filters in a monorepo.
- **Versioning releases**: unique, traceable build numbers; ability to roll back.
- **Feature flags**: deploy dark, enable per environment/user/percentage; Azure App Configuration feature management (`Microsoft.FeatureManagement`, `[FeatureGate]`, `IFeatureManager.IsEnabledAsync`); remove stale flags.
- **Infrastructure as Code**: Azure Resource Manager templates (declarative JSON; today Bicep), Terraform (multi-cloud, state file), Azure CLI scripts (imperative, idempotent-by-discipline), **Cloud Native Application Bundles (CNAB)** for packaging app + infra installers.
- **DevOps decisions**: pick repo strategy, pipeline per service, IaC tool; automate early.
- **Book summary (conclusions)**: six CNCF pillars; Kubernetes as default host, serverless for small services; gateways at the front, async between back-end services; gRPC for back-end sync calls; database per microservice; NoSQL for high-volume sub-second needs; NewSQL emerging; resilience is mandatory; service meshes move cross-cutting concerns to sidecars; observability via centralized logging/monitoring/alerts (Azure Monitor); IaC and CI/CD are requirements.

## Key Concepts
- **Artifact**: immutable build output (package or container image) promoted across environments.
- **Release gate / approval**: control between stages.
- **Feature flag**: runtime toggle separating deployment from release.
- **IaC**: versioned, repeatable infrastructure definitions.
- **Desired-state config**: declarative templates the platform converges to.

## Mental Models
- Think **"build once, promote everywhere"** — the same image moves dev → test → prod with only config changing (12-factor V and X).
- Use **feature flags to ship incomplete saga steps safely** (e.g., new compensation path behind a flag).
- Treat **infrastructure changes like code changes**: PR, review, pipeline.

## Anti-patterns
- **Shared pipeline for all services** — one failure blocks every deploy.
- **Manual portal changes in production** — drift from IaC.
- **Long-lived feature flags** — hidden complexity.
- **Rebuilding artifacts per environment**.

## Reference Tables

| Repo strategy | Pros | Cons |
|---|---|---|
| Repo per microservice | autonomy, clear ownership, independent CI | cross-repo changes, shared-code packaging |
| Monorepo | atomic changes, shared tooling, visibility | pipeline scoping, access control, size |

| IaC tool | Style | Notes |
|---|---|---|
| ARM templates / Bicep | declarative, Azure-native | Bicep is the modern authoring language |
| Terraform | declarative, multi-cloud | state management required |
| Azure CLI | imperative scripts | simple, easy to drift |
| CNAB | packaging standard | bundles app + infra installers |

## Key Takeaways
1. One build pipeline per microservice; YAML pipelines in source control.
2. Choose repo strategy deliberately; standardize directory layout either way.
3. Separate build (artifact) from release (config + deploy); promote the same artifact.
4. Use feature flags (Azure App Configuration) to decouple deploy from release.
5. Declare all infrastructure as code; no manual production changes.

## Connects To
- **ch16**: Twelve-Factor build/release/run.
- **ch17**: ACR, AKS, Helm deployment targets.
- **ch22**: securing the build pipeline.
