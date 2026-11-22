import SwiftUI

struct ConsoleView: View {
    @EnvironmentObject private var store: RealmStore
    @Environment(\.scenePhase) private var phase
    @StateObject private var console = ConsoleSession()
    @State private var command = ""
    @State private var pendingCommand: String?
    @State private var sending = false
    @State private var following = true
    @State private var attempt = 0

    var body: some View {
        ZStack {
            RealmBackground()
            if !store.connected {
                VStack(spacing: 18) {
                    Image(systemName: "terminal").font(.system(size: 42)).foregroundStyle(Palette.cyan)
                    Text("Your server, live").font(.title2.bold())
                    Text("Connect a hosting Client API key for native logs and commands. Your hosting panel’s console also works without it.")
                        .multilineTextAlignment(.center).foregroundStyle(Palette.muted)
                    Button("Open hosting console") { store.openPanel() }.buttonStyle(AccentButton())
                    Button("Connect native console") { store.tab = .settings }
                }.padding(25).frame(maxWidth: 550)
            } else {
                VStack(spacing: 0) {
                    HStack {
                        Circle().fill(console.authenticated ? Palette.cyan : Palette.gold).frame(width: 7, height: 7)
                        Text(console.state).font(.caption)
                        Spacer()
                        Toggle("Follow", isOn: $following).font(.caption).fixedSize()
                    }.padding(14).background(Palette.surface)
                    if let error = console.error {
                        HStack {
                            Text(error).font(.caption).foregroundStyle(Palette.gold)
                            Button("Retry") { attempt += 1 }.font(.caption.bold())
                        }.padding(12)
                    }
                    ScrollViewReader { proxy in
                        ScrollView {
                            LazyVStack(alignment: .leading, spacing: 4) {
                                if console.lines.isEmpty {
                                    Text(console.authenticated ? "Waiting for server output…" : "Connecting to your hosting console…")
                                        .foregroundStyle(Palette.muted).padding(.vertical, 24)
                                }
                                ForEach(console.lines) { line in
                                    Text(line.text).font(.system(.caption, design: .monospaced))
                                        .foregroundStyle(color(line.text)).textSelection(.enabled)
                                        .frame(maxWidth: .infinity, alignment: .leading).id(line.id)
                                }
                                Color.clear.frame(height: 1).id("tail")
                            }.padding(14)
                        }.onChange(of: console.lines.last?.id) { _ in
                            if following { proxy.scrollTo("tail", anchor: .bottom) }
                        }
                    }
                    HStack(spacing: 10) {
                        TextField("Server command", text: $command)
                            .font(.system(.subheadline, design: .monospaced)).textInputAutocapitalization(.never)
                            .autocorrectionDisabled().submitLabel(.send).onSubmit { prepareCommand() }
                            .padding(13).background(Palette.background, in: RoundedRectangle(cornerRadius: 12))
                        Button { prepareCommand() } label: {
                            if sending { ProgressView() } else { Image(systemName: "arrow.up.circle.fill").font(.title) }
                        }.disabled(!console.authenticated || sending || command.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                            .accessibilityLabel("Send server command")
                    }.padding(14).background(Palette.surface)
                }
            }
        }
        .navigationTitle("Live console").navigationBarTitleDisplayMode(.inline)
        .toolbar { ToolbarItem(placement: .navigationBarTrailing) { Button("Clear") { console.clear() }.disabled(console.lines.isEmpty) } }
        .task(id: "\(store.tab == .console)-\(phase == .active)-\(store.connectionRevision)-\(attempt)") {
            guard store.tab == .console, phase == .active, let key = try? store.currentKey() else { console.stop(); return }
            await withTaskCancellationHandler(operation: { await console.run(key: key) }, onCancel: {
                Task { @MainActor in console.stop() }
            })
        }
        .onDisappear { console.stop() }
        .confirmationDialog("Send this server command?",
                            isPresented: Binding(get: { pendingCommand != nil }, set: { if !$0 { pendingCommand = nil } }),
                            titleVisibility: .visible) {
            Button("Send command") {
                guard let value = pendingCommand else { return }
                pendingCommand = nil
                Task {
                    sending = true
                    defer { sending = false }
                    do { try await store.api.command(value, key: store.currentKey()); command = "" }
                    catch { store.notice = error.localizedDescription }
                }
            }
            Button("Cancel", role: .cancel) { pendingCommand = nil }
        } message: { Text(pendingCommand ?? "") }
    }

    private func prepareCommand() {
        guard console.authenticated, !sending else { return }
        let value = command.trimmingCharacters(in: .whitespacesAndNewlines)
        if !value.isEmpty { pendingCommand = value }
    }

    private func color(_ line: String) -> Color {
        if line.contains("ERROR") || line.contains("FATAL") { return .red.opacity(0.9) }
        if line.contains("WARN") { return Palette.gold }
        return Color.white.opacity(0.85)
    }
}
