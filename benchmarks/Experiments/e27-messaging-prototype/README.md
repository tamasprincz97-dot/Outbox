# E27: prototype of the messaging runtime

The hot path of [the messaging library](../../../docs/design/2026-12-30-messaging-library.md): handlers record, one batch commits. Throwaway code without
reconnect, logs or metrics; the results stand in section 9 of that document.

| File | Content |
|---|---|
| `Runtime.cs` | Recording context, routes, the worker with its failure rules |
| `Raw.cs` | Receiving and acknowledging over AMQP 0.9.1 without RabbitMQ.Client |
| `Program.cs` | The arms, among them the guide's loop and a MassTransit consumer |

**It drops and truncates tables and deletes queues. Use only containers made for it:**

```bash
docker run -d --name e27-rabbitmq -p 127.0.0.1:56720:5672 rabbitmq:4.4-alpine
docker run -d --name e27-postgres --cap-add NET_ADMIN -e POSTGRES_PASSWORD=probe -p 127.0.0.1:56732:5432 postgres:17-alpine
dotnet build -c Release -o /tmp/e27 benchmarks/Experiments/e27-messaging-prototype

dotnet /tmp/e27/e27-messaging-prototype.dll "$PWD" check 3000 512 1 x       # duplicates, two queues, two hosts
dotnet /tmp/e27/e27-messaging-prototype.dll "$PWD" poison 6000 512 1 x      # handlers that throw, statements that fail
dotnet /tmp/e27/e27-messaging-prototype.dll "$PWD" run 5000 512 3 floor,floord,floorr,mt,loop1,new1,raw1,loop16,new16,raw16
```

The arguments of `run` are messages, bytes, rounds and arms. For a database that is 1 ms further away: `apk add iproute2-tc` in the PostgreSQL
container, then `tc qdisc add dev eth0 root netem delay 1ms`.
