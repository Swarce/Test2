# Security

- The server listens on **127.0.0.1 only**. It is not meant to be reachable from a network.
- The server accepts any login token and has no authentication beyond what the game sends; that is fine for
  a single-player, loopback-only server and must stay that way (do not bind to other interfaces).
- The only outbound traffic is the live, read-only official workshop on the phone: every request goes through
  `Cnr.Official`'s `SendGate` (HTTPS) or `KbeGate` (the guest's game session; nothing but the stock keep-alive after
  login). It can be switched off (status page or the `cnr_no_live_workshop` marker file), and nothing is sent after
  1 February 2027. Its throwaway guest (the guest's login) is stored in `cnr-data/workshop-live/guest.json` in the app's
  internal storage (the token is kept in memory only); do not share that folder. See [docs/design/workshop-live.md](docs/design/workshop-live.md).
- Signing keys are created per player in `~/.config/CNR/` (or `$CNR_SIGNING_DIR`), readable only by the
  owner. Back them up: losing the key means the next build cannot install over the current one.
- The patcher refuses inputs it does not recognise exactly (router literals must match byte for byte) and
  verifies every output entry before signing.
- Report problems through the repository's issues. Do not attach game files or unredacted device logs.
