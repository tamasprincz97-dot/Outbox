# Outbox (Kafka, Confluent.Kafka)

## Overview
This directory groups the outbox side of the Confluent Kafka transport. It has no source files of its own. Its folder
layout mirrors the core package, where the dispatcher that calls the publisher is also under `Outbox/BackgroundService`.

## Subdirectories & Boundaries
- BackgroundService: [./BackgroundService/EGM.md](./BackgroundService/EGM.md) - The publisher that sends stored messages
  to Kafka and reports one outcome per delivery report, with its options, header names and pooled delivery waiters.
