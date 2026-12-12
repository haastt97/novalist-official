# Cloud project storage

## Google Drive

Create a Google Cloud project with the Drive API enabled, configure its consent
screen, and register a **Desktop app** OAuth client. Use the same registration
for the Windows, macOS, and Linux builds so all three can reopen files created
by Novalist in the account. Novalist requests the `drive.file` scope.

For public sign-in, choose an **External** audience and publish the Google Auth
Platform app **In production**. Link the published fork [privacy notice](../../privacy-notice)
from the app's branding settings. Check the consent screen in a fork release
with an account outside the release team.

Set `NOVALIST_GOOGLE_DRIVE_CLIENT_ID` before starting the desktop app for local
testing. If the registration supplies a desktop client secret needed for token
exchange, set `NOVALIST_GOOGLE_DRIVE_CLIENT_SECRET` in that testing environment.
Novalist stores user refresh tokens in the operating system’s credential store.
Browser sign-in uses a loopback callback with PKCE and a random state. The
current browser sign-in flow supports Windows, macOS, and Linux.

Use `NovalistGoogleDriveClientId` at build time or the fork's
`NOVALIST_GOOGLE_DRIVE_CLIENT_ID` Actions variable to include the public client
ID in the distributed backend. Before offering the connection to users, verify
Google sign-in, folder creation, and reopening from a second desktop with a
real test account.

## Apple iCloud Drive

Register an iCloud Documents container named `iCloud.com.novalist.fork` in the
Apple Developer account and associate it with the fork App IDs. Use a Mac or
iPhone signed in to an Apple Account with iCloud Drive enabled.

For iOS, build with `-p:ApplicationId=com.novalist.fork` and
`-p:NovalistICloudDocuments=true` using a profile for the container. For macOS,
set the Developer ID identity and matching provisioning profile when packaging,
and use `app/build/entitlements.fork.icloud.mac.plist` as the macOS app’s
entitlements file. The unsigned macOS and iOS simulator previews cannot
access the container. Verify the visible Novalist folder in iCloud Drive and
reopen a project with a second signed Apple build before distributing this
integration.
