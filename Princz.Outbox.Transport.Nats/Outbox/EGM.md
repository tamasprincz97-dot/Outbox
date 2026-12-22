# Outbox (NATS)

## Overview
This directory groups the outbox side of the NATS transport. It has no source files of its own. Its folder layout
mirrors the core package, where the dispatcher that calls the publisher is also under `Outbox/BackgroundService`.

## Subdirectories & Boundaries
- BackgroundService: [./BackgroundService/EGM.md](./BackgroundService/EGM.md) - The publisher that sends stored messages
  to a JetStream stream and reports one outcome per PubAck, with its options, header names and PubAck reader.
