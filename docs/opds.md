# OPDS / Calibre Library Browsing

DisplayBook can connect to remote [OPDS](https://opds-spec.org/) catalogs, with first-class support for the **Calibre Content server**. DisplayBook acts as a **discovery client only**: it looks for Calibre servers on the local network, browses their catalogs, and downloads books into your local library. It never advertises itself as a server.

## How it works

| Capability | Mechanism |
| --- | --- |
| Server discovery | mDNS/Bonjour scan for the `_calibre._tcp` service type (Calibre publishes "Books in calibre" with a TXT record of `path=/opds`) |
| Manual servers | Any OPDS feed URL entered by hand — always works, even when mDNS is unavailable (e.g. Android networks that block mDNS) |
| Catalog browsing | Parses Atom OPDS 1.x feeds (what Calibre serves) and RDF/XML catalogs: entries, covers, pagination, search. OPDS 2.0's JSON format isn't supported |
| Sign-in | A user name and password (HTTP Basic or Digest, whichever the server asks for) or an API key (a bearer token), saved per server and sent with feeds, covers and downloads |
| Downloads | HTTP GET with resume support (HTTP range requests), up to 3 concurrent items, batch enqueue, cancel/retry, progress shown in a popup |
| Persistence | Server profiles in `Opds/servers.json`, feed cache in the app data directory |

## Setting up a Calibre server

DisplayBook connects to the standard Calibre Content server. To start it:

1. In Calibre, click **Connect/share** → **Start Content server**. The button then shows **Stop Content server** plus the address, for example `[192.168.1.5, port 8080]`.
2. The OPDS root is served at `http://<ip>:<port>/opds` by default (Calibre advertises `path=/opds` in the mDNS TXT record). The default port is **8080**.
3. Make sure the server host's firewall allows Calibre (port 8080) and that both devices are on the same network.
   - Keep Calibre's **Maximum number of books in OPDS feeds** (Preferences → Sharing over the net → Advanced, `max_opds_items`, 30 by default) modest. DisplayBook loads a feed's next page as you scroll, so small pages load quickly; a value in the thousands makes every section one large download (tens of megabytes for a big library).
4. Optional: enable authentication via Calibre **Preferences → Sharing over the net → Require username and password to access the content server**, and add a user there. When set, give DisplayBook the same user name and password (see [Signing in](#signing-in)). Over plain HTTP Calibre asks for Digest authentication, which doesn't send the password itself; over HTTPS it asks for Basic.

> **Tip:** Verify the endpoint in a browser first — open `http://<ip>:<port>/opds` on any device; a valid OPDS feed is what DisplayBook will load.

## Using OPDS in DisplayBook

1. Select **Browse OPDS** in the library's top bar.
2. **Discovered servers** appear automatically from the mDNS scan; tap one to connect.
3. To connect to a server that mDNS can't see, choose **Add server** and enter:
   - **Name** — a label for your records
   - **URL** — the OPDS root feed, e.g. `http://192.168.1.5:8080/opds`
   - **User name / password** — optional, only if the server requires authentication. Entered for a server that's already saved (one found on the network, say), they're added to it.
4. Browse catalogs: feeds render as a grid of books with covers, titles and authors. When a catalog's start page only lists sections (Calibre's By Newest, By Title, By Authors, …), the first section opens straight away and the others are in the **Browse** dropdown at the top. Navigation links within a section (an author, a tag) open beneath it, and the back arrow returns up a level. A feed the server splits into pages loads its next page as you scroll near the end. Search is offered when the server provides a search link.
5. Open a book's details to see its cover, metadata, and all available formats (EPUB, PDF, MOBI, …). Each format link can be downloaded. To grab several books at once, tap the select icon in the catalog's top bar, tick the books you want (or **Select all**), then tap **Download**.
6. To add, change or remove a saved server's sign-in, tap **Edit** beside it on the servers page. The same page renames the server and changes its address. Servers with a sign-in saved say so on their row.
7. A download popup opens over the current page immediately. A large selection takes a moment to queue, so it shows a "Preparing N downloads" indicator first — **Cancel all** works during that phase too. Starting another download while one is still preparing adds it to the same count. It then shows overall progress plus a row per book that can be canceled individually (or retried if it fails). Dismissing the popup leaves the downloads running. Finished books are imported into the local library.

## Signing in

A server that needs a sign-in answers DisplayBook's request with `401 Unauthorized`. With no sign-in saved, or a wrong one, the catalog says so and points to **Edit** on the servers page.

The saved credentials are used for every request to the server's origin (scheme, host and port): its feeds, covers and book downloads. They're never sent to any other server.

- **User name and password.** DisplayBook answers the server's challenge, HTTP Basic ([RFC 7617](https://www.rfc-editor.org/rfc/rfc7617)) or Digest ([RFC 7616](https://www.rfc-editor.org/rfc/rfc7616): MD5 or SHA-256, either with `-sess`, `qop=auth`), preferring Digest when the server offers both. This is done in the app (`OpdsAuthenticationHandler` and `HttpAuthentication`), not left to the platform's HTTP stack, so it works the same on every platform. The first request to a server is sent without credentials; after its 401 the challenge is kept for that server and answered up front on later requests (a Digest nonce reused with a rising count), until the server issues a new one. A request is answered at most once, so a wrong password costs one extra request, not a loop.
- **API key.** For a server that takes a token instead (no user name saved), the key is sent with every request as `Authorization: Bearer <key>`.

Covers on a server with a sign-in are loaded through the catalog's HTTP client (`OpdsCoverImages`), since MAUI's own image loader can't sign in; covers from other servers still use MAUI's loader and its cache.

## Sample configuration

Server profiles are stored in the app data directory at `Opds/servers.json` (camelCase JSON, `null` values omitted). Example of a manually added Calibre server with a sign-in (a server that takes an API key has `"apiKey"` instead of `"username"` and `"password"`):

```json
[
  {
    "id": "a1b2c3d4e5f60718293a4b5c6d7e8f90",
    "name": "Home Calibre",
    "url": "http://192.168.1.5:8080/opds",
    "type": "manual",
    "lastSeen": "2026-01-15T10:30:00.0000000",
    "isEnabled": true,
    "username": "reader",
    "password": "secret",
    "metadata": {}
  }
]
```

A discovered server has `"type": "discovered"` and carries mDNS details in `metadata` (service name, host, port, path) so the profile can be refreshed when the network address changes.

### Example OPDS feed (what DisplayBook parses)

```xml
<?xml version="1.0" encoding="utf-8"?>
<feed xmlns="http://www.w3.org/2005/Atom">
  <id>urn:uuid:catalog-root</id>
  <title>My Calibre Library</title>
  <updated>2026-01-15T10:00:00Z</updated>
  <totalResults>2</totalResults>
  <entry>
    <id>urn:uuid:book-1</id>
    <title>The Hobbit</title>
    <author><name>J.R.R. Tolkien</name></author>
    <updated>2026-01-10T09:00:00Z</updated>
    <summary>An unexpected party.</summary>
    <category term="Fantasy" label="Genre" scheme="http://purl.org/ontology/bibo/Genre" />
    <link rel="self" type="application/atom+xml;profile=opds-catalog"
          href="http://192.168.1.5:8080/opds/detail/1" />
    <link rel="http://opds-spec.org/acquisition" type="application/epub+zip"
          href="http://192.168.1.5:8080/opds/download/1" />
    <link rel="http://opds-spec.org/thumbnail" type="image/jpeg"
          href="http://192.168.1.5:8080/opds/cover/1" />
  </entry>
  <entry>
    <id>urn:uuid:book-2</id>
    <title>Dune</title>
    <author><name>Frank Herbert</name></author>
    <updated>2026-01-11T08:30:00Z</updated>
    <link rel="self" type="application/atom+xml;profile=opds-catalog"
          href="http://192.168.1.5:8080/opds/detail/2" />
    <link rel="http://opds-spec.org/acquisition" type="application/epub+zip"
          href="http://192.168.1.5:8080/opds/download/2" />
  </entry>
</feed>
```

DisplayBook understands the standard link roles: `self` (entry details), `http://opds-spec.org/acquisition` (downloadable formats), `http://opds-spec.org/thumbnail` and `image` (covers), `next` (the next page of a feed, loaded as you scroll near the end), and `search` (OpenSearch templates and description documents). Navigation entries open as folders, and a start page of sections becomes the **Browse** dropdown. Unknown MIME types fall back to a name derived from the file extension.

## Security notes

- Credentials are stored **in plain text** in `Opds/servers.json` inside the app data directory. Only store them for servers you trust, and prefer HTTPS for anything reachable outside your LAN.
- Over plain HTTP, Basic authentication sends the password readably encoded with every request, and an API key travels in the clear. Digest (Calibre's choice over HTTP) sends only a hash; HTTPS protects all three.
- Calibre on a home network is usually served over plain HTTP on port 8080; this is the expected default for LAN use. For internet exposure, Calibre's docs recommend enabling authentication **and** HTTPS (or a reverse proxy with TLS).
- Discovered servers are re-resolved on each scan; a discovered profile is refreshed when Calibre's host or port changes.

## Limitations

- mDNS discovery works only on the same local network/subnet (and some networks block multicast entirely) — manual URL entry always works as a fallback.
- DisplayBook parses OPDS Atom feeds; the HTML "book list" pages of the Calibre server interface are not rendered in-app.
- Downloads require the server to serve the requested format link; formats Calibre hides (e.g. DRM-protected books) are not downloadable.
