# Security

## Reporting a problem

If you think you've found a security issue, please don't open a public issue. Use GitHub's private
vulnerability reporting on this repository ("Security" tab → "Report a vulnerability"). You'll get a
reply within a few days, and a fix or a clear answer as fast as I can manage.

Only the latest release is supported.

## What Yolla does to stay safe

- **Uploads are write-only by default.** With `MY_FILES=true` and a configured password, all password holders can browse and download visible files under the upload root, including existing files and guest uploads. Use a dedicated folder. Guests cannot browse or download. The separate Outbox is controlled by `SHARE_DIR`. Set it to `off` and leave `MY_FILES=false` to disable both download sources.
- **Family access.** Optional `FAMILY_EMAIL` identifies one additional user by signed Cloudflare Access assertion. The role allows uploads and file reads, including all shared uploads and Outbox, with no shared password. It cannot manage invitations, read or write shared text or move files to trash, even with a saved password. Do not share the owner password or expose the local origin.
- **Owner-only trash.** Moving a file requires the Yolla password header and a signed Cloudflare Access assertion for the configured team, application and owner email. The server checks RS256 signatures and token lifetime. It caches public signing keys for 15 minutes. Keep the origin private. Local filesystem users can still change files directly. Trash stays on disk until manually removed.
- **Integrity.** Browser uploads use a SHA-256 digest of the selected file. The server verifies the temporary file before moving it. A digest checks for unintended changes. It cannot authenticate a malicious sender or guarantee what the OS passed to the browser.
- **Guest links.** A random key authorizes uploads and duplicate checks only in its own guest folder. One invite lasts an hour at most. A replacement, revocation or restart blocks new requests with the old key. Protect the URL like a password. Cloudflare Access rules still apply.
- **Shared text.** Devices with the owner token can read or replace one 16 KiB note held in memory. Clear it explicitly or restart the application.
- **Token.** Optional shared secret, compared in constant time. Failed attempts are slowed down and,
  after 20 in a minute, answered with `429`. The token can be sent as a header (what the page does) or
  as `?token=` for scripts, or as the `SameSite=Strict` cookie the page sets for GET requests including downloads. Creating invites and writing text require the header. Query strings can end up in proxy logs.
- **File names** are reduced to their last path segment and stripped of characters Windows rejects.
  Subfolder names get the same treatment and are resolved inside `UPLOAD_DIR` only. Existing files
  are never overwritten.
- **Container** runs as an unprivileged user (uid 1000 by default) and only sees the `/data` mount.
- **Headers:** `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`,
  `Cache-Control: no-store` on the API. No third-party scripts, fonts or analytics; the page makes no
  requests outside its own origin.
- **Optional cap:** `MAX_UPLOAD_MB` rejects single files above a size you choose.

## What it does not do

- It does not do TLS itself. Put it behind a tunnel or a reverse proxy for HTTPS (the README shows how).
- TLS through a proxy does not provide application-level end-to-end encryption. Use a trusted proxy and a separate tunnel token. Keep credentials out of public URLs, repository files and QR codes.
- It does not stop someone who has the token from filling your disk. If you share the URL beyond your
  own devices, set `MAX_UPLOAD_MB` and `MIN_FREE_MB` and restrict access at the proxy. The disk reserve is best effort.
- Running without a token on the public internet is unsupported and a bad idea.
