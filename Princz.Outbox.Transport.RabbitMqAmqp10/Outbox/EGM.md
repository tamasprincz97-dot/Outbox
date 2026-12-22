# Outbox

## Overview
This directory groups the outbox code of the `Princz.Outbox.Transport.RabbitMqAmqp10` package. It contains no source files of
its own; all of the package's types are in the one subdirectory below.

## Subdirectories & Boundaries
- BackgroundService: [./BackgroundService/EGM.md](./BackgroundService/EGM.md) - The AMQP 1.0 publisher that the outbox
  dispatcher calls, with its options, its message building, its outcome mapping and its recovery of links and connections.
