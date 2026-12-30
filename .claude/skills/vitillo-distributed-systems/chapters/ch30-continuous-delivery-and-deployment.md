# Chapter 30: Continuous delivery and deployment
*Understanding Distributed Systems, 2nd ed., pages 307–313*

## Core Idea
Manual releases batch many changes, fail more often and are hard to bisect; automate the whole release, including rollback, with a CD pipeline that moves an artifact through review, build, pre-production and staged production rollout, gated by health signals and bake time, and keep every change backward compatible so it can always be rolled back.

## Frameworks and Mechanisms
**Why CD.** Manual release processes run rarely, so changes over days or weeks get batched, the release is more likely to fail, the breaking change is harder to find, and the releasing developer has to babysit dashboards. Releasing changes is one of the main sources of failures, so CD needs heavy investment in safeguards, monitoring and automation. On regression the artifact is rolled back to the previous version or forward to a hotfix. A good pipeline balances rollout safety against time to production.

**Four stages: review, build, pre-production rollout, production rollout.**

**1. Review.**
- On PR submission: compile, static analysis, tests, all within a few minutes. Only small tests (single process or node) here; larger tests later.
- A team member approves; the reviewer checks the change is correct and safe to release automatically. Checklist:
  - unit, integration and end-to-end tests as needed?
  - metrics, logs and traces?
  - could it break production through a backward-incompatible change or by hitting a service limit?
  - can it be rolled back safely?
- Static assets, end-to-end tests and configuration files are version-controlled and reviewed like code (not necessarily in the same repository). One service can have several CD pipelines, one per repository, in parallel.
- Configuration changes must go through a CD pipeline: globally applied, unreviewed, untested config changes are one of the most common causes of production failures.
- **Infrastructure as Code (IaC)**: declare VMs, data stores, load balancers in code (e.g., Terraform) so provisioning is automated and infrastructure changes are ordinary software changes.

**2. Build.** After merge to the main branch, build and package a deployable release artifact.

**3. Pre-production.** Deploy to a synthetic environment: catches hard failures (null pointer at startup from a missing config setting) and runs end-to-end tests, faster than a production release. Can be a ladder from a per-artifact environment for smoke tests to a persistent production-like one receiving a small fraction of mirrored production requests (AWS uses multiple). Use the same health signals, metrics, alerts and tests as production so pre-production is not a second-class citizen.

**4. Production.**
- Release first to a small number of instances (canary testing) to surface problems before widespread damage.
- Then incrementally to the rest of the fleet; instances being deployed serve no traffic, so keep enough spare capacity for the rest to pick up the slack.
- Multi-region: start with a low-traffic region, then sequential stages; speed up as confidence builds (e.g., one region, then a larger region, then N regions at once).

**Rollbacks.**
- After each step, assess health; if unhealthy, stop and roll back. Signals: end-to-end test results, latency and error metrics, alerts.
- Also watch upstream and downstream services for indirect impact.
- **Bake time**: wait between steps because some issues appear only later (a degradation visible only at peak). Reduce it as steps succeed; gate it on the number of requests seen for specific endpoints so the API surface is exercised.
- On degradation: roll back automatically, or alert the on-call engineer, who decides to retry the failed stage (maybe something else was going to production) or roll back entirely. Pipelines can be restricted to business hours.
- **Roll forward** with a hotfix when rollback is impossible due to a backward-incompatible change; rolling forward is much riskier than rolling back, so make every change backward compatible.
- Most common cause of backward incompatibility: changing the serialization format used for persistence or IPC.

**Prepare / activate / cleanup.** Break a backward-incompatible change into backward-compatible, individually rollback-safe steps. Messaging schema change between producer and consumer:
1. **Prepare**: the consumer supports both the old and new format.
2. **Activate**: the producer writes the new format.
3. **Cleanup**: the consumer drops the old format, released only once there is confidence the activate change will not be rolled back.
- Validate rollback safety with an automated **upgrade-downgrade test** in pre-production.

## Key Concepts
- **CD pipeline**: automated release process from merged change to production, including rollbacks.
- **Release artifact**: the deployable component containing the change.
- **Canary testing**: releasing first to a small number of production instances.
- **Bake time**: waiting period between rollout steps before declaring success.
- **Roll forward**: releasing a hotfix artifact instead of reverting.
- **Infrastructure as Code**: infrastructure dependencies declared and changed as code.
- **Upgrade-downgrade test**: automated check that a change can be rolled back.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Pipeline stages | four stages | 308 |
| Max time for PR checks | few minutes | 309 |

## Anti-patterns
- **Manual, batched releases**: higher failure likelihood, hard to pinpoint the breaking change, wasted engineering time.
- **Config changes outside the pipeline**: among the most common causes of production failures.
- **Pre-production with weaker health coverage than production**: it becomes a second-class citizen.
- **Monitoring only the service being deployed**: misses indirect impact on upstream and downstream services.
- **No bake time**: misses issues that appear only at peak or after a while.
- **Backward-incompatible changes in one step**: force a risky roll forward; serialization format changes are the usual culprit.

## Key Takeaways
1. Automate the full release, including rollback; treat code, config, tests and infrastructure as reviewed artifacts.
2. Keep PR checks to small tests that finish in a few minutes.
3. Roll out canary first, then incrementally, low-traffic region first, with spare capacity.
4. Gate each step on health signals of the service and its neighbors, with bake time tied to traffic seen.
5. Make every change backward compatible; split schema changes into prepare, activate, cleanup, and test upgrade-downgrade.

## Connects To
- **Ch 24**: configuration changes as a leading failure cause.
- **Ch 29**: test scope and size decide where in the pipeline a test runs.
- **Ch 31**: metrics, alerts and SLOs used as rollout health signals.
- **Ch 33**: feature flags let a build ship disabled and be enabled gradually.
