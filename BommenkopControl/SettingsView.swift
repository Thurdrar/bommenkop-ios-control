import SwiftUI
import BommenkopCore

struct SettingsView: View {
    @EnvironmentObject private var store: RealmStore
    @State private var candidate = ""
    @State private var saving = false
    @State private var message: String?
    @State private var disconnecting = false

    var body: some View {
        ZStack {
            RealmBackground()
            ScrollView {
                VStack(alignment: .leading, spacing: 18) {
                    RealmCard {
                        HStack {
                            CrystalMark(animated: false).frame(width: 52, height: 52)
                            VStack(alignment: .leading, spacing: 4) {
                                Text("Bommenkop Control").font(.headline)
                                Text("Native iPhone companion").font(.subheadline).foregroundStyle(Palette.muted)
                            }
                        }
                        Text("Version \(Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "1.0.0")")
                            .font(.caption.monospaced()).foregroundStyle(Palette.muted).padding(.top, 8)
                    }
                    RealmCard {
                        SectionEyebrow(text: "Cloud forge connection")
                        Label(store.cloudConnected ? "Securely paired" : "Waiting for owner setup",
                              systemImage: store.cloudConnected ? "checkmark.shield.fill" : "link")
                            .font(.headline).foregroundStyle(Palette.cyan).padding(.top, 8)
                        Text("Your server and publishing credentials stay in this iPhone’s Keychain. Cloud jobs run on your STRATO webspace while your PC is off.")
                            .font(.subheadline).foregroundStyle(Palette.muted).padding(.top, 5)
                        Button("Open cloud updates") { store.tab = .mods }.buttonStyle(.bordered).padding(.top, 8)
                    }
                    RealmCard {
                        SectionEyebrow(text: "Native server connection")
                        Text(store.connected ? "Hosting key connected" : "Connect your server").font(.title3.bold()).padding(.top, 6)
                        Text("Use a Client API key from your hosting account. This enables native status, power controls and the live console.")
                            .font(.subheadline).foregroundStyle(Palette.muted).padding(.top, 3)
                        SecureField(store.connected ? "Replace Client API key" : "Client API key", text: $candidate)
                            .textInputAutocapitalization(.never).autocorrectionDisabled().privacySensitive()
                            .padding(14).background(Palette.background, in: RoundedRectangle(cornerRadius: 12)).padding(.top, 12)
                        Button {
                            Task {
                                saving = true
                                message = nil
                                defer { saving = false }
                                do {
                                    try await store.connect(candidate)
                                    candidate = ""
                                    message = "Connected. Your key is stored in this iPhone’s Keychain."
                                } catch { message = error.localizedDescription }
                            }
                        } label: {
                            if saving { ProgressView().tint(Palette.background) }
                            else { Text("Test & save connection") }
                        }.buttonStyle(AccentButton()).disabled(candidate.isEmpty || saving).padding(.top, 10)
                        if let message { Text(message).font(.caption).foregroundStyle(Palette.gold).padding(.top, 8) }
                        Button("Open hosting API credentials") {
                            store.hosting.open(Realm.apiCredentials)
                            store.tab = .hosting
                        }.font(.subheadline).padding(.top, 12)
                        Text("If your hosting plan does not offer API keys, use the Panel tab. It keeps the full hosting controls available.")
                            .font(.caption).foregroundStyle(Palette.muted).padding(.top, 5)
                        if store.connected {
                            Button("Remove saved key", role: .destructive) { disconnecting = true }.font(.subheadline).padding(.top, 14)
                        }
                    }
                    RealmCard {
                        SectionEyebrow(text: "Your hosting session")
                        Text("Sign in once inside the Panel tab. Website login and your API key use separate secure storage on your phone.")
                            .font(.subheadline).foregroundStyle(Palette.muted).padding(.top, 8)
                        Button("Open hosting panel") { store.openPanel() }.buttonStyle(.bordered).padding(.top, 8)
                    }
                    RealmCard {
                        SectionEyebrow(text: "Current realm")
                        LabeledContent("Minecraft", value: store.published?.release.minecraft ?? Realm.minecraft).padding(.top, 8)
                        LabeledContent("NeoForge", value: store.published?.release.neoforge ?? Realm.neoForge)
                        Text(Realm.address).font(.caption.monospaced()).textSelection(.enabled).foregroundStyle(Palette.muted).padding(.top, 8)
                        ShareLink(item: Realm.downloads) { Label("Share player launcher", systemImage: "square.and.arrow.up") }.padding(.top, 10)
                    }
                    Text("Private owner app · No advertising or analytics").font(.caption).foregroundStyle(Palette.muted)
                        .frame(maxWidth: .infinity).padding(.bottom, 14)
                }.padding(20).frame(maxWidth: 720)
            }
        }.navigationTitle("Settings").navigationBarTitleDisplayMode(.inline)
            .confirmationDialog("Remove this phone’s hosting key?", isPresented: $disconnecting, titleVisibility: .visible) {
                Button("Remove key", role: .destructive) {
                    do { try store.disconnect(); message = "Saved key removed." }
                    catch { message = error.localizedDescription }
                }
                Button("Cancel", role: .cancel) { }
            } message: { Text("You can still use the hosting panel. The key remains valid at Koopjeserver until you revoke it there.") }
    }
}
