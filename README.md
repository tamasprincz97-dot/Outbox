# Princz.Outbox

Transactional outbox/inbox pattern library for .NET. Provides reliable at-least-once message delivery for microservices using PostgreSQL, MassTransit (RabbitMQ), and Redis.

## Projects

- `Princz.Outbox` — the library
- `Princz.Outbox.Test` — integration tests (Testcontainers: PostgreSQL, Redis)
- `Princz.Outbox.Benchmark` — BenchmarkDotNet benchmarks
- `Princz.Outbox.SampleApplication` — sample host

## Build

```bash
dotnet build Princz.Outbox.sln
dotnet test Princz.Outbox.sln
```
