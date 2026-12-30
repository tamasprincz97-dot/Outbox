# Chapter 3: Secure links
*Understanding Distributed Systems, 2nd ed., pages 43–47*

## Core Idea
TLS runs on top of TCP and gives the channel encryption, authentication and integrity. It is cheap enough to use on every connection, including internal ones. Its two operational risks are expired certificates and the round trips of the handshake.

## Frameworks and Mechanisms

**Encryption: asymmetric to agree, symmetric to transfer.** When the connection opens, each side generates a key pair and they exchange public keys. The mathematical properties of the key pairs let both sides derive a shared secret without ever sending it over the wire. Asymmetric cryptography is slow and expensive, so it is used only to create the shared key. The bulk data then uses fast, cheap symmetric encryption. The shared key is renegotiated periodically, which limits how much data can be read if one key is broken. Modern CPUs have dedicated cryptographic instructions, so the CPU cost is negligible. Use TLS for all communication, even traffic that never crosses the public internet.

**Authentication: signatures plus a certificate chain.** The server signs its messages with its private key, and the client verifies the signature with the server's public key. To prove that the public key really belongs to the server, TLS uses a **certificate**. It holds the owner, the expiration date, the public key, and the signature of the issuing **certificate authority (CA)**. A CA has its own certificate, so the certificates form a chain that ends at a self-signed **root CA**. A device trusts a certificate if that certificate or one of its ancestors is in the client's **trusted store**. Operating system vendors ship trusted roots such as Let's Encrypt by default.

Verification procedure:
1. The server sends the full chain, from its own certificate up to the root.
2. The client scans the chain until it finds a certificate it trusts.
3. From that point it verifies each certificate in reverse order (expiry, and whether the signature was made by the issuing CA) down to the server's own certificate.
4. If it reaches the server's certificate without errors, the server is authenticated. The server can optionally verify a client certificate too.

**Integrity: HMAC.** Encryption alone does not stop tampering, such as swapped bits. TLS computes a message digest with a secure hash function (an HMAC). The receiver recomputes the digest and drops the message if it does not match. This also catches corruption that TCP's checksum misses, and that checksum is not 100% reliable.

**Handshake.** In the handshake the two sides:
1. Agree on a **cipher suite**: the key exchange algorithm, the signature algorithm for certificates, the symmetric encryption algorithm for application data, and the HMAC algorithm.
2. Run the key exchange to create the shared secret used for symmetric encryption.
3. Verify the server's certificate (and optionally the client's). Encrypted application data can follow.
Implementations reorder these steps to save round trips. Opening a connection is not free.

## Key Concepts
- **Shared secret**: derived on both sides from exchanged public keys. It never crosses the wire.
- **Certificate**: binds a public key to an owner and has an expiry. It is signed by a CA.
- **Root CA**: the self-signed end of a certificate chain.
- **Trusted store**: the client's set of trusted certificates, usually seeded by the OS vendor.
- **Cipher suite**: the set of algorithms for key exchange, signing, symmetric encryption and HMAC.
- **HMAC**: a keyed message digest that detects tampering and corruption.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| TCP checksum missed-error rate | 1 in 16 million to 10 billion | 47 |
| Expected undetected corruption with 1 KB packets | once per 16 GB to 10 TB transmitted | 47 |
| Handshake round trips, TLS 1.2 | 2 round trips | 47 |
| Handshake round trips, TLS 1.3 | just one with TLS 1.3 | 47 |

## Anti-patterns
- **Letting a certificate expire**: clients cannot verify the server, connections fail, and the whole application can go down. Automate monitoring and renew certificates before they expire.
- **Skipping TLS on internal links**: the CPU cost is negligible, so leaving it out saves nothing.
- **Relying on TCP's checksum for integrity**: it misses errors at a measurable rate. TLS's HMAC catches them.
- **Opening new TLS connections freely**: each one pays the handshake round trips. Reuse connections and keep servers close to clients.

## Key Takeaways
1. Encrypt everything with TLS. Cryptographic instructions make the cost negligible.
2. Automate certificate expiry monitoring and renewal. Expiry is the most common TLS mistake.
3. Expect undetected TCP corruption at volume. An end-to-end integrity check such as HMAC is what catches it.
4. Prefer TLS 1.3 (one round trip instead of two) and reuse connections.

## Connects To
- **Ch 2**: TLS sits on TCP and adds to its cold-start cost.
- **Ch 4**: DNS has moved to running over TLS to stop snooping.
- **Ch 5**: HTTP over TLS is HTTPS.
- **Ch 6**: TLS turns a reliable link into an authenticated reliable link.
