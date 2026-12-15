# API & internals

Yolla is one ASP.NET Core minimal‑API file (`src/Yolla/Program.cs`) and one static page (`src/Yolla/wwwroot/index.html`). No database.

## Upload flow

1. The browser hashes the selected file in a worker using 1 MiB reads. It sends the lowercase SHA-256 hex digest in `X-File-SHA256` on both `GET /api/exists` and each `PUT /api/upload`. The server checks the original name and its numbered copies. Only a matching size and SHA-256 produce `exists: true`. Without a hash, the server never recommends skipping.
2. The client derives an upload ID from the filename, byte length, modification time, album and folder. The digest also forms part of the temporary filename, so different contents cannot resume each other. Uploads stream into a `.part` file in `CHUNK_MB` requests.
3. On completion the server rereads the temporary file and compares the hash before renaming it. A mismatch discards the temporary file and returns HTTP 422. On success, the client checks the server digest and byte count. Legacy owner uploads without a digest are accepted without verification.
4. Three files can upload concurrently. Pause finishes the current operation and waits before the next chunk. On a network error or offset conflict the client asks for the confirmed offset again. Abandoned parts expire after three days.

Because the id is derived from the file, resuming works after a page reload, a phone reboot, or a Yolla restart.

## Endpoints

When `UPLOAD_TOKEN` is set, all API routes except `/api/config` require authentication. Prefer the `X-Upload-Token` header. The query form is for legacy clients and may appear in proxy logs. The browser sets a SameSite=Strict cookie for GET requests including downloads. Creating invitations and writing shared text require the header and a configured password.

When `FAMILY_EMAIL` is configured with My files and Cloudflare owner verification, the matching signed identity receives `family: true` and `tokenRequired: false` from config. The server checks each request. Family sessions allow GET for config, stats, recent, exists and both file browsers (including downloads and ZIP), plus PUT for uploads. All other API operations are denied even with the shared password. No email addresses are returned.

Guests send `X-Yolla-Invite` instead of the owner token. Only the upload and existence endpoints accept this key, scoped to the invitation's directory. Guests must supply the digest on PUT. One invitation is active for one hour or until replaced, revoked or the server restarts. A request already accepted can finish. The owner can share a URL ending in `#invite=<key>`. The fragment stays in the browser and the key travels in the header. Treat the whole URL as a secret. Cloudflare Access still applies.

| Method | Path | Query | Returns |
|---|---|---|---|
| GET | `/api/config` | – | `{ name, version, chunkBytes, maxBytes, tokenRequired, groupByDate, publicUrl, outbox, outboxPath }` (public) |
| GET | `/api/stats` | `album?` | `{ count, bytes, freeBytes, reserve }`, space in bytes before subtracting the reserve |
| POST | `/api/invite` | – | `{ key, expires }`, replaces the previous link |
| DELETE | `/api/invite` | – | Revoke the active invitation, HTTP 204 |
| GET | `/api/text` | – | `{ text }`, last shared note in memory |
| PUT | `/api/text` | – | Raw UTF-8, 16 KiB maximum. Empty body clears the note. HTTP 204 |
| GET | `/api/recent` | `album?`, `n?` | latest uploads `[ { name, bytes, modified } ]` |
| GET | `/api/exists` | `name`, `size`, `mtime?`, `album?`, `folder?`, `id?` | `{ exists, partial, sha256? }` |
| PUT | `/api/upload` | `name`, `size?`, `offset?`, `id?`, `mtime?`, `album?`, `folder?` | `{ done, received, saved?, sha256? }` and raw request body |
| POST | `/api/files/trash` | `path` | One visible file under My files. Requires `X-Upload-Token` and verified Cloudflare owner assertion. 204 on move, 403 on owner mismatch, 404 for unavailable paths, 409 if the move fails. |
| GET | `/api/outbox` | `path?` | `{ path, items: [ { name, dir, bytes, modified } ] }` — the Outbox only |
| GET | `/api/outbox/file` | `path`, `dl?` | the file (range requests supported; `dl=true` forces a download) |
| GET | `/api/outbox/zip` | `p` (repeat) | streamed ZIP of the given files/folders |
| GET | `/healthz` | – | `ok` |

`size` omitted → the whole file is expected in this one request (handy for scripts). `mtime` is Unix milliseconds. `album` is a subfolder name (sanitised; no traversal). With `GROUP_BY_DATE=true` files go under `YYYY/YYYY-MM/` derived from `mtime`.

### Examples

```bash
# Supply UPLOAD_TOKEN through your environment. Linux example using sha256sum.
auth="X-Upload-Token: $UPLOAD_TOKEN"
hash="X-File-SHA256: $(sha256sum movie.mp4 | cut -d ' ' -f1)"
curl -f -H "$auth" -H "$hash" -T movie.mp4 "http://localhost:8080/api/upload?name=movie.mp4"

# Use the same digest for the complete file on every chunk.
q="name=movie.mp4&size=$(wc -c <movie.mp4 | tr -d ' ')&id=movie1"
curl -f -H "$auth" -H "$hash" "http://localhost:8080/api/exists?$q"
```

## File naming & safety

- Names are reduced to their last path segment and stripped of characters Windows rejects (`<>:"/\|?*` and control characters), because the target is usually a Windows bind mount.
- Existing files are never overwritten; collisions get ` (1)`, ` (2)`, …
- The optional `folder` value holds the relative directory without the filename, with up to 32 slash-separated components and 1024 characters. Invalid segments are rejected. Upload destinations cannot point into the Outbox or traverse symbolic links.
- `MY_FILES=true` with a configured `UPLOAD_TOKEN` enables `/api/files`, `/api/files/file` and `/api/files/zip` for password holders. The listing includes `canTrash` for the current identity. The client confirms a selection, then moves each file individually. A partial failure leaves completed moves in `.yolla-trash` and refreshes the listing. The download endpoints use the same parameters as the Outbox endpoints and read from the upload directory, including existing files and guest folders. Paths cannot enter the configured Outbox. Both views skip hidden entries, partial uploads and symbolic links. `SHARE_DIR=off` disables Outbox independently.
- The token is compared in constant time; failed attempts are slowed down and, after 20 in a minute, answered with `429`.
- Every response carries `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY` and `Referrer-Policy: no-referrer`; API responses are `Cache-Control: no-store`.
- `MAX_UPLOAD_MB` (optional) rejects files above a size you choose with `413`, both on the declared size and while streaming.

## Limits

- `MIN_FREE_MB` is a best-effort free-space reserve, not a quota. When enabled, missing disk information or insufficient space returns HTTP 507. Concurrent writes outside Yolla may still consume space.
- No request‑size limit in Kestrel (`MaxRequestBodySize = null`), no minimum data rate (slow mobile links are fine), 10 min keep‑alive.
- `CHUNK_MB` (default 32) is the chunk size; keep it under 100 with Cloudflare in front. `MAX_UPLOAD_MB` (default 0 = unlimited) caps single files.
