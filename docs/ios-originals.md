# iPhone: getting untouched originals

## Export an original photo or video

1. In **Photos**, select the items and tap **Share → Export Unmodified Originals**.
2. Choose a destination in **Files**, for example **On My iPhone**.
3. Open Yolla and tap **Choose original files**. Select the exported files.
4. Wait for **Verified**. Yolla compares the browser and disk SHA-256 digests before marking the file complete.

See [Apple’s export instructions](https://support.apple.com/en-us/111762). Unmodified originals can differ from the edited versions you see in Photos. Keep all exported companion files if you want to preserve them.

## What verification covers

The media picker may convert a photo or video before the web page receives it. The browser can verify only the file it was given. It cannot detect or reverse an earlier conversion. Yolla does not recompress it, convert HEIC or remove embedded metadata. The filesystem date is separate and may vary by device.

For large videos use the web page, which splits files into resumable requests. A Shortcut doing a single PUT may exceed a proxy's request limit. Send `X-File-SHA256` for verification and `X-Upload-Token` for the password. Avoid secrets in the URL.
