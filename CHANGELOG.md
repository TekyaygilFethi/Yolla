# Changelog

## 1.4.0

- Let one verified family email upload and download files through Cloudflare Access without the shared password. Keep trash, invitations and shared text unavailable to this role.

## 1.3.0

- Add confirmed single and multiple file moves to local trash under My files. Only a configured, verified Cloudflare Access owner can move files. The feature is disabled by default.

## 1.2.0

- Add an optional My files tab for password holders to browse, preview and download uploads from any device. Set `MY_FILES=true` with `UPLOAD_TOKEN` to enable it. Receive still reads from Outbox. Guest invitations remain upload-only.

## 1.1.0

- Verify browser uploads using SHA-256 and check content before skipping a duplicate.
- Add folder uploads, pause and resume, per-file status, available disk space and optional Outbox thumbnails.
- Connect devices with a local QR code, issue a one-hour upload-only invitation or share a short text note.
- Keep uploads separate from Outbox, reject linked paths and support a minimum free-space reserve.
- Give the named Cloudflare connector its own container and network. Support `YOLLA_PUBLIC_URL` for links.
- Upgrade note: older partial uploads lack a digest. The browser starts those files again. Completed files remain in place.

## 1.0.0

- First release: upload photos, videos and any file from a phone or browser to a folder on your PC.
- Chunked, resumable uploads (32 MB chunks); duplicates skipped, collisions never overwritten, original timestamps kept.
- Optional access token, optional date-based subfolders, per-batch subfolder.
- Web UI in English and Turkish, light/dark, installable as a PWA, drag & drop and paste on desktop.
- One-line installers for Windows, macOS and Linux; Docker image for amd64 and arm64.
- Docker Compose profiles for Cloudflare Tunnel (quick and named) and ngrok; works behind any reverse proxy, including under a sub-path.
- Receive tab: an Outbox folder on the computer, browsable from the phone; single download, streamed ZIP, *Save to Photos* on iOS.
- Light/dark theme toggle; redesigned interface.
- Container runs unprivileged on an Alpine base; optional `MAX_UPLOAD_MB` cap; failed-token throttling; end-to-end smoke test in CI.
