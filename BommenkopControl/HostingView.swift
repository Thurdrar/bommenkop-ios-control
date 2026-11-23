import SwiftUI
import WebKit
import BommenkopCore

@MainActor
final class HostingSession: NSObject, ObservableObject, WKNavigationDelegate, WKUIDelegate {
    let webView: WKWebView
    @Published var loading = false
    @Published var error: String?
    @Published var canGoBack = false
    @Published var title = "Koopjeserver"

    override init() {
        let configuration = WKWebViewConfiguration()
        configuration.websiteDataStore = .default()
        configuration.applicationNameForUserAgent = "BommenkopControl/1.0.1"
        webView = WKWebView(frame: .zero, configuration: configuration)
        super.init()
        webView.navigationDelegate = self
        webView.uiDelegate = self
        webView.isOpaque = false
        webView.backgroundColor = UIColor(Palette.background)
        webView.scrollView.backgroundColor = UIColor(Palette.background)
        webView.allowsBackForwardNavigationGestures = true
        open(Realm.panel)
    }

    func open(_ url: URL) {
        guard Realm.isHostingPage(url) else { return }
        error = nil
        webView.load(URLRequest(url: url))
    }

    func webView(_ webView: WKWebView, didStartProvisionalNavigation navigation: WKNavigation!) {
        loading = true
        error = nil
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        loading = false
        canGoBack = webView.canGoBack
        title = webView.title ?? "Koopjeserver"
    }

    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) { failed(error) }
    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) { failed(error) }

    private func failed(_ failure: Error) {
        loading = false
        if (failure as NSError).code != NSURLErrorCancelled {
            error = "Couldn’t load Koopjeserver. Check your connection and tap Reload."
        }
    }

    func webView(_ webView: WKWebView, decidePolicyFor action: WKNavigationAction,
                 decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        guard let url = action.request.url else { decisionHandler(.cancel); return }
        // Keep the panel first-party while allowing its embedded reCAPTCHA challenge.
        if Realm.allowsHostingNavigation(to: url,
                                         isMainFrame: action.targetFrame?.isMainFrame != false,
                                         currentPage: webView.url) {
            decisionHandler(.allow)
        } else {
            decisionHandler(.cancel)
            if action.navigationType == .linkActivated, ["https", "mailto"].contains(url.scheme ?? "") {
                UIApplication.shared.open(url)
            } else if action.targetFrame?.isMainFrame != false {
                error = "This sign-in step opens outside Koopjeserver. Use Open in Safari to continue there."
            }
        }
    }

    func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration,
                 for navigationAction: WKNavigationAction, windowFeatures: WKWindowFeatures) -> WKWebView? {
        guard navigationAction.targetFrame == nil, let url = navigationAction.request.url else { return nil }
        if Realm.isHostingPage(url) { open(url) }
        else if url.scheme == "https" { UIApplication.shared.open(url) }
        return nil
    }

    func webView(_ webView: WKWebView, runJavaScriptAlertPanelWithMessage message: String,
                 initiatedByFrame frame: WKFrameInfo, completionHandler: @escaping () -> Void) {
        guard let controller = presenter else { completionHandler(); return }
        let alert = UIAlertController(title: "Koopjeserver", message: message, preferredStyle: .alert)
        alert.addAction(UIAlertAction(title: "OK", style: .default) { _ in completionHandler() })
        controller.present(alert, animated: true)
    }

    func webView(_ webView: WKWebView, runJavaScriptConfirmPanelWithMessage message: String,
                 initiatedByFrame frame: WKFrameInfo, completionHandler: @escaping (Bool) -> Void) {
        guard let controller = presenter else { completionHandler(false); return }
        let alert = UIAlertController(title: "Koopjeserver", message: message, preferredStyle: .alert)
        alert.addAction(UIAlertAction(title: "Cancel", style: .cancel) { _ in completionHandler(false) })
        alert.addAction(UIAlertAction(title: "Continue", style: .default) { _ in completionHandler(true) })
        controller.present(alert, animated: true)
    }

    private var presenter: UIViewController? {
        var controller = webView.window?.rootViewController
        while let presented = controller?.presentedViewController { controller = presented }
        return controller
    }
}

private struct PanelWebView: UIViewRepresentable {
    let session: HostingSession
    func makeUIView(context: Context) -> WKWebView { session.webView }
    func updateUIView(_ uiView: WKWebView, context: Context) { }
}

struct HostingView: View {
    @ObservedObject var session: HostingSession

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 8) {
                Image(systemName: "lock.fill").foregroundStyle(Palette.cyan)
                Text("game.koopjeserver.nl").font(.caption.monospaced()).lineLimit(1)
                Spacer()
                if session.loading { ProgressView().controlSize(.small) }
                Button { session.webView.reload() } label: { Image(systemName: "arrow.clockwise").frame(width: 44, height: 44) }
                    .accessibilityLabel("Reload hosting panel")
            }.padding(.horizontal, 16).background(Palette.surface)
            if let error = session.error {
                Text(error).font(.caption).foregroundStyle(Palette.gold).padding(12).frame(maxWidth: .infinity).background(Palette.surface)
            }
            PanelWebView(session: session)
        }
        .background(Palette.background)
        .navigationTitle("Hosting panel").navigationBarTitleDisplayMode(.inline)
        .toolbar {
            ToolbarItem(placement: .navigationBarLeading) {
                Button { session.webView.goBack() } label: { Image(systemName: "chevron.left") }
                    .disabled(!session.canGoBack).accessibilityLabel("Back in hosting panel")
            }
            ToolbarItem(placement: .navigationBarTrailing) {
                Menu {
                    Button { session.open(Realm.panel) } label: { Label("Server home", systemImage: "server.rack") }
                    Button { session.open(Realm.panelURL(section: "files")) } label: { Label("Files", systemImage: "folder") }
                    Button { session.open(Realm.panelURL(section: "backups")) } label: { Label("Backups", systemImage: "externaldrive") }
                    Button {
                        UIApplication.shared.open(session.webView.url.flatMap { Realm.isHostingPage($0) ? $0 : nil } ?? Realm.panel)
                    } label: { Label("Open in Safari", systemImage: "safari") }
                } label: { Image(systemName: "ellipsis.circle") }
            }
        }
    }
}
