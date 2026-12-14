import CalsyncCore
import SwiftUI

/// The app's `calsync.py run --dry-run`.
struct PreviewView: View {
    @Environment(AppModel.self) private var model
    @State private var result: Result<PassResult, Error>?
    @State private var loading = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text(summary).foregroundStyle(.secondary)
                Spacer()
                Button("Refresh") { load() }.disabled(loading)
            }
            switch result {
            case nil:
                ProgressView().frame(maxWidth: .infinity, maxHeight: .infinity)
            case .failure(let error)?:
                Text(message(error)).foregroundStyle(.red)
                Spacer()
            case .success(let r)? where r.actions.isEmpty:
                Text("Nothing to do.").frame(maxWidth: .infinity, maxHeight: .infinity)
            case .success(let r)?:
                List(r.actions) { a in
                    Text(a.line).font(.body.monospaced()).textSelection(.enabled)
                }
            }
        }
        .padding()
        .frame(minWidth: 480, minHeight: 300)
        .task { load() }
    }

    private var summary: String {
        if loading { return "Checking both calendars…" }
        if case .success(let r)? = result {
            return "Dry run: \(r.googleCount) Google, \(r.outlookCount) Outlook events in window"
        }
        return "Dry run"
    }

    private func load() {
        loading = true
        Task {
            result = await model.preview()
            loading = false
        }
    }
}

/// The app's `calsync.py ours [--delete]`.
struct CopiesView: View {
    @Environment(AppModel.self) private var model
    @State private var copies: [OurCopy]?
    @State private var error: String?
    @State private var working = false
    @State private var confirming = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text(copies.map { "\($0.count) copies made by calsync in the sync window" } ?? "Loading…")
                    .foregroundStyle(.secondary)
                Spacer()
                Button("Refresh") { load() }.disabled(working)
                Button("Remove All…", role: .destructive) { confirming = true }
                    .disabled(working || (copies ?? []).isEmpty)
            }
            if let error {
                Text(error).foregroundStyle(.red)
            }
            if let copies {
                List(copies) { c in
                    Text(c.line).font(.body.monospaced()).textSelection(.enabled)
                }
            } else {
                ProgressView().frame(maxWidth: .infinity, maxHeight: .infinity)
            }
        }
        .padding()
        .frame(minWidth: 480, minHeight: 300)
        .task { load() }
        .onChange(of: model.removeAllRequested) { _, requested in
            if requested { load() }
        }
        .confirmationDialog("Remove \(copies?.count ?? 0) copies from both calendars?",
                            isPresented: $confirming) {
            Button("Remove All", role: .destructive) { removeAll() }
        } message: {
            Text("This deletes every event calsync created. Your own events aren't touched. "
                 + "Turn off automatic sync first, or the next pass will recreate them.")
        }
    }

    private func load() {
        working = true
        error = nil
        Task {
            defer { working = false }
            do {
                copies = try await model.listCopies()
            } catch {
                self.error = message(error)
            }
            if model.removeAllRequested {
                model.removeAllRequested = false
                confirming = !(copies ?? []).isEmpty
            }
        }
    }

    private func removeAll() {
        guard let copies else { return }
        working = true
        Task {
            do {
                _ = try await model.deleteCopies(copies)
            } catch {
                self.error = message(error)
            }
            working = false
            load()
        }
    }
}

func message(_ error: Error) -> String {
    (error as? SyncError)?.description ?? error.localizedDescription
}
