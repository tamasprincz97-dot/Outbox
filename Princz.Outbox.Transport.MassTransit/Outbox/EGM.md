# Outbox (MassTransit)

## Overview
This directory groups the outbox side of the MassTransit transport. It has no source files of its own. Its folder layout
mirrors the core package, where the dispatcher that calls the publisher is also under `Outbox/BackgroundService`.

## Subdirectories & Boundaries
- BackgroundService: [./BackgroundService/EGM.md](./BackgroundService/EGM.md) - The publisher that deserializes a stored
  row and publishes it through the MassTransit bus, and the method that registers it.
