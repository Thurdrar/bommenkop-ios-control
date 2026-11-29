# Bommenkop Control for iPhone

Private SwiftUI iOS app. This is a native Xcode application, not a web app or Home Screen bookmark. Minimum iOS 16; iPhone and iPad layouts use native controls and Dynamic Type. The dark amethyst/cyan crystal theme matches Bommenkop Publisher.

Implemented: server resource readings, explicit power actions, live WebSocket console, confirmed console commands, published pack manifest and file details, paginated/searchable Modrinth catalogue for Minecraft 1.21.1 + NeoForge, and a persistent first-party WKWebView hosting session for files, backups and full hosting controls. It operates over HTTPS directly from the phone and does not require the owner's Windows laptop to stay on.

Native status/console/power need the owner's hosting **Client API key**, entered privately in Settings. The app tests a read-only resources request before saving the key in the device-only unlocked Keychain. No production credentials are included. If Koopjeserver does not expose Client API keys on the account, the native Panel tab remains usable after signing in directly to the hosting website. The app does not read website cookies, share the Windows browser profile, or send hosting credentials to STRATO/Modrinth.

The Updates tab runs scans, preparation, reviewed deployment and recovery through the private STRATO cloud forge. A native Linux worker reuses Publisher compatibility, JAR requirement, dependency, replacement and rollback code; it works while the owner PC is off. New public projects remain discoverable in the library; automatic deployment is limited to verifiable installed-mod updates and their required dependencies. Custom server-only JARs and resource packs use the hosting Files view. Published mod records follow the existing V2 release contract.

## Build on a Mac

Version 2.0.0 adds the cloud forge, a new opaque crystal B icon, resumable background update jobs, and private USB provisioning into the iPhone Keychain. The first-party hosting login retains the reCAPTCHA child-frame fix. Permanent credentials are never compiled into the IPA. A one-time Documents/Bommenkop-connection.json is validated against both pinned services, moved into Keychain and removed during setup.

Install Xcode and XcodeGen (`brew install xcodegen`), then run `bash Build/build-macos.sh`. It runs the core tests, generates the Xcode project and builds a native arm64 device archive plus `Build/artifacts/Bommenkop-Control-2.0.0-unsigned.ipa`. The private GitHub workflow also runs the native navigation UI test. It grants only read access to repository content and uploads only the compiled IPA, checksum and installation notice to its app artifact. UI test evidence is a separate private artifact.

## Signing and installation

An unsigned IPA is not installable by tapping Trust. Use a legitimate Apple signing workflow for the device: personal Apple-account development signing through Xcode/an established sideloading tool, or a Developer Program certificate and a provisioning profile that includes the device. Signing credentials are entered only into Apple's or the chosen signing tool's own interface. No Apple account password, certificate or provisioning profile belongs in this repository. Free personal signing has renewal restrictions; it is not permanent website distribution.

For direct Xcode installation: `xcodegen generate`, open `BommenkopControl.xcodeproj`, choose your own Team in Signing & Capabilities, connect the iPhone, and Run. Xcode will perform the appropriate provisioning. Enable Developer Mode/trust on the phone if Apple prompts. For registered-device export, archive with your team and export a signed `.ipa` through Xcode Organizer. The existing STRATO MSI uploader is not an IPA upload endpoint.

Keep this repository **private**. Distribute only a properly signed compiled app and any required installation manifest. No Swift sources are bundled into the IPA. Compiled apps can still be inspected/reverse engineered; private source does not make a binary impossible to analyse.

## Verification boundaries

Core tests use stub responses and never send power actions or commands to Bommenkop. The UI test verifies native navigation without a saved API key. All production server operations require an explicit user action; the server stays offline during development. A successful source/static check on Windows is not an Xcode build or a successful iPhone installation. Record actual Mac build, simulator and signing results in the delivery checkpoint before claiming success.
