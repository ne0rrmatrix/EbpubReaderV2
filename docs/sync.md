# Cross-device sync

Signing in on the Settings page keeps each book's reading position in sync across devices. Sign-in is by email and password, with optional two-factor authentication through an authenticator app (TOTP). This page explains how sync works and how to point the app at your own Firebase project.

## What is synced

Only reading positions. For each book you read, one node is stored in the Firebase Realtime Database at `users/{uid}/positions/{contentHash}`, holding:

- `resourceHref`: the chapter (the spine item's href, exactly as the book's package lists it),
- `charOffset`: a character offset into that chapter,
- `page` and `pageCount`: the page and page count at the time (shown as "Page N of M"),
- `updatedAt`: when it was saved, in milliseconds since 1970 (UTC).

Books, covers, notes and settings never leave the device.

A book is identified by its **content hash**, a SHA-256 over the EPUB's file contents. Two devices therefore sync a book only if they imported byte-identical copies of it. The local book id can't be used: it is a random GUID minted on each device at import.

## How it works

- **No Firebase SDK.** Firebase Authentication (Identity Toolkit) and the Realtime Database are called directly over REST with `HttpClient`, with the user's ID token as the database's `?auth=` parameter. Windows has no first-party Firebase SDK, and REST keeps sign-in and sync identical on every platform. The Realtime Database rather than Firestore because its REST API can stream changes over plain HTTPS (server-sent events), which Firestore's can't.
- **Signing in.** `FirebaseAuthService` (`Services/Sync`) handles sign-up, sign-in, email verification, TOTP enrollment and challenges, and refresh-token renewal. The refresh token is kept in MAUI `SecureStorage`. If secure storage can't be read or written, for example after a backup restore, the app treats you as signed out instead of failing.
- **Pushing.** `PositionSyncService` pushes the position as you read, as a `PUT` of the whole node. Pushes are debounced (about 4 seconds), since the reader reports a position on almost every page turn, and flushed when you leave the reader.
- **Pulling when a book opens.** Before a book opens, `ReaderViewModel` pulls the synced position (with a short timeout, so being offline doesn't hold the book up):
  - If this device has never read the book, or the two positions already match, it uses the synced one.
  - Otherwise it asks whether to jump to it, saying whether the synced position is newer or older than this device's.
- **Live while a book is open.** While the reader is on screen, `ReaderViewModel.WatchRemotePosition` keeps a stream open to the book's position (`PositionSyncService.WatchPosition`). When another device saves a newer position, it offers to jump there straight away, with the same prompt as below. This device's own pushes come back through the stream too, and are ignored because they're not newer than what it last saved. The stream reconnects by itself: the database ends it when the hourly ID token expires, and a dropped connection is retried after 2 seconds, doubling to at most a minute while it keeps failing. It stops when the reader closes or you sign out.
- **Only the user's moves are synced.** Where the reader arrives because the app sent it there (the book's start position, or a position taken from another device) is saved on this device but not pushed: the reader marks those reports (`setByApp`) until the user next touches it. Pushed, stamped now, the other device saw it as newer and offered it back, and the two handed the position back and forth.
- **Coming back to the app.** When the app returns to the foreground with a book open (`ReaderPage` watches the window's Activated and Resumed events), `CheckForNewerRemotePositionAsync` looks for a position synced since the one this device last saved or was asked about, and offers to jump there. Only one prompt is shown at a time, and its answer covers every position synced while it waits (the other device may still be in use, saving a position at every page turn): accepted, the reader goes to the newest; declined, none of them is offered again.
- **Positions survive layout changes.** They resume by character offset, so the reader lands on the same text whatever the other device's screen size, font or column settings were; see [Architecture](architecture.md#reading-positions).
- **Access is per user.** The Realtime Database rules (`database.rules.json`) allow each user to read and write only their own `users/{uid}`, and require a position to have exactly the five fields above, with those types.

## Setting up your own Firebase project

The repository points at the maintainer's Firebase project (`displaybook-sync`), but its Web API key isn't in the repository. To run sync against your own project:

1. Create a project in the [Firebase console](https://console.firebase.google.com/) (or `firebase projects:create`).
2. In **Project settings → General**, add a **Web app**. It is only a credential source for the REST APIs; nothing is deployed. Copy its **Web API key**.
3. Under **Build → Authentication**, select **Get started**, then on the **Sign-in method** tab enable **Email/Password**.
4. Under **Build → Realtime Database**, select **Create Database**, choose **United States (us-central1)** and **Start in locked mode**. On the free plan the project's one default database can only be created here, not from the CLI. Other locations get a URL ending in `firebasedatabase.app` instead; put yours in `FirebaseOptions.DatabaseUrl`.
5. Optional, for two-factor authentication: under **Authentication → Sign-in method → Advanced → Multi-factor authentication**, enable **Authenticator apps (TOTP)**. This may prompt a free upgrade to Identity Platform; TOTP itself has no cost (only SMS-based MFA, which the app doesn't use, is billed).
6. Deploy the security rules and the Email/Password provider settings from this repository with the [Firebase CLI](https://firebase.google.com/docs/cli):

   ```powershell
   firebase login
   firebase use --add
   firebase deploy --only database,auth
   ```

   `firebase login` signs in to the Google account that owns the project; `firebase use --add` picks your project and gives it a local alias, so later commands target it instead of the maintainer's.

7. Set your database URL in `src/DisplayBook.App/Services/Sync/FirebaseOptions.cs`:

   ```csharp
   public const string DatabaseUrl = "https://your-project-id-default-rtdb.firebaseio.com";
   ```

8. Give the app your Web API key, base64-encoded: `MY_APP_SECRET` on Windows, `FirebaseWebApiKeyEncoded` in `Secrets.local.props` elsewhere. See [Configuration and secrets](configuration.md#firebase-web-api-key), which also covers restricting the key.

The Firebase CLI project files are at the repository root: `firebase.json`, `.firebaserc` and `database.rules.json`.

The free (Spark) plan covers a few users many times over: the Realtime Database allows 1 GB stored, 10 GB downloaded a month and 100 connections at once, and a position is about 150 bytes.
