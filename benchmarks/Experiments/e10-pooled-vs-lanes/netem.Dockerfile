# The tc sidecar for --db-delay-ms: run with --network container:<pg> --cap-add NET_ADMIN.
FROM alpine:3.20
RUN apk add --no-cache iproute2-tc
