# Security

- The server listens on **127.0.0.1 only**. It is not meant to be reachable from a network.
- The server accepts any login token and has no authentication beyond what the game sends; that is fine for
  a single-player, loopback-only server and must stay that way (do not bind to other interfaces).
- Signing keys are created per player in `~/.config/CNR/` (or `$CNR_SIGNING_DIR`), readable only by the
  owner. Back them up: losing the key means the next build cannot install over the current one.
- The patcher refuses inputs it does not recognise exactly (router literals must match byte for byte) and
  verifies every output entry before signing.
- Report problems through the repository's issues. Do not attach game files or unredacted device logs.
