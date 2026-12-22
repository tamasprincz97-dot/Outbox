# Outbox (Wolverine)

## Overview
This directory groups the outbox side of the Wolverine transport. It has no source files of its own. Its folder layout
mirrors the core package, where the dispatcher that calls the publisher is also under `Outbox/BackgroundService`.

## Subdirectories & Boundaries
- BackgroundService: [./BackgroundService/EGM.md](./BackgroundService/EGM.md) - The publisher that sends stored JSON
  through Wolverine RabbitMQ endpoints, the startup check that guards it, its options and its registration method.
