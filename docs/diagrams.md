# Diagrams

## The path from order to shipment

```mermaid
flowchart TB
    A["Orders API"] -->|"Order and outbox row in one transaction"| DB[("Orders database")]
    DB -->|"Committed rows"| W["Orders worker"]
    W -->|"Stable message ID"| B["RabbitMQ"]
    B --> C["Shipping consumer"]
    C -->|"Inbox marker and shipment in one transaction"| S[("Shipping database")]
```

The API and worker share the orders database. The shipping service owns its database and its inbox.

## Claim, publish, and commit

```mermaid
sequenceDiagram
    participant W as Dispatcher
    participant DB as PostgreSQL
    participant B as RabbitMQ
    W->>DB: Open transaction and claim rows with SKIP LOCKED
    DB-->>W: Pending rows locked by this transaction
    W->>B: Publish events
    B-->>W: Publisher confirmations
    W->>DB: Save outcomes and commit
    DB-->>W: Transaction committed
```

The database transaction stays open while the batch publishes. Another dispatcher can claim other eligible rows during that time. The broker confirmation and the outcome commit are separate operations.

## Broker accepted the message and the outcome commit was lost

```mermaid
sequenceDiagram
    participant W as First dispatcher
    participant DB as PostgreSQL
    participant B as RabbitMQ
    participant R as Recovery dispatcher
    W->>DB: Claim message M
    W->>B: Publish M
    B-->>W: Confirm M
    Note over W,DB: Dispatcher stops before saving the outcome
    DB->>DB: Roll back and release row lock
    R->>DB: Claim pending message M
    R->>B: Publish M with the same message ID
    B-->>R: Confirm M
    R->>DB: Save outcome and commit
```

The original delivery can already have reached the consumer when the dispatcher retries.

## Retry and replay

```mermaid
flowchart TB
    F["Pending in the fresh lane"] --> P["Dispatch attempt"]
    P -->|"Confirmed"| C["Complete in PostgreSQL"]
    P -->|"Transient failure with budget remaining"| R["Wait for retry due time"]
    R -->|"Retry lane claims due row"| P
    P -->|"Rejected or budget exhausted"| D["Dead letter"]
    D -->|"Operator replays with the same ID"| F
    P -->|"Broker outage"| B["Release claim and back off"]
    B -->|"Same lane claims again"| P
```

An unavailable broker can leave the attempt budget intact. With the default `DeleteMessage` completion mode, the outcome transaction deletes successful rows. `MarkProcessed` keeps a row for its retention period.

## Wake the dispatcher after commit

```mermaid
sequenceDiagram
    participant A as Producer
    participant DB as PostgreSQL
    participant W as Dispatcher
    A->>DB: Commit business data and outbox row
    DB-->>A: Transaction committed
    opt LISTEN/NOTIFY configured
        A->>DB: Send NOTIFY on the notifier connection
        DB-->>W: Wake the fresh lane
    end
    Note over W: Periodic polling also checks for committed rows
    W->>DB: Claim pending messages
```

The orders sample uses LISTEN/NOTIFY to wake the worker promptly. A dispatcher can still find the row on its next poll if the signal is missed. See [wake-up options](configuration.md#wake-up-retries-and-retention).

## Inbox deduplication

```mermaid
flowchart TB
    D["Broker delivers message"] --> T["Open inbox transaction"]
    T --> I{"Insert consumer ID and message ID"}
    I -->|"New marker"| H["Run handler on the inbox transaction"]
    H -->|"Success"| C["Commit marker and business changes"]
    H -->|"Failure"| R["Roll back marker and business changes"]
    I -->|"Existing marker"| S["Skip handler"]
    C --> A["Delivery can be acknowledged"]
    S --> A
    R --> X["Delivery can be retried"]
```

The broker adapter controls acknowledgement. Keep work inside the inbox transaction when it must commit atomically with the marker.

## Choose a framework integration path

```mermaid
flowchart TB
    O["Princz.Outbox dispatcher"] --> D["Direct broker publisher"]
    O --> P["Wolverine or MassTransit bus adapter"]
    D -->|"Matching receiver wire format"| B["Broker"]
    P -->|"Framework publishes through its bus"| B
    B --> C["Configured framework consumer"]
```

The direct route uses the receiver's wire format on a supported broker. The bus route uses an in-process bus instance as the publisher. See [integration recipes](integrations.md#masstransit-and-wolverine) for the applicable transports and setup.
