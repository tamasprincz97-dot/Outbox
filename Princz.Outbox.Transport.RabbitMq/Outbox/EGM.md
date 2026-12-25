# Outbox

## Overview
This directory groups the outbox code of the `Princz.Outbox.Transport.RabbitMq` package. It contains no source files of its
own; all of the package's types are in the one subdirectory below.

## Subdirectories & Boundaries
- BackgroundService: [./BackgroundService/EGM.md](./BackgroundService/EGM.md) - The AMQP 0.9.1 publisher that the outbox
  dispatcher calls, with its options, its per-message confirm tracking, its support for MassTransit and Wolverine formats,
  and its registration that connects on the first publish.
