import AppKit
import SwiftUI

/// Lies over a clip's thumbnail: a click opens it, a drag takes the file out of the overlay (into Discord, a folder…).
struct DragOut: NSViewRepresentable {
    let url: URL
    let click: () -> Void

    func makeNSView(context: Context) -> DragView { DragView() }
    func updateNSView(_ v: DragView, context: Context) { v.url = url; v.click = click }

    final class DragView: NSView, NSDraggingSource {
        var url: URL?
        var click: () -> Void = {}
        private var down: NSPoint?

        override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
        override func mouseDown(with event: NSEvent) { down = event.locationInWindow }
        override func mouseUp(with event: NSEvent) {
            if down != nil, bounds.contains(convert(event.locationInWindow, from: nil)) { click() }
            down = nil
        }

        override func mouseDragged(with event: NSEvent) {
            guard let start = down, let url, hypot(event.locationInWindow.x - start.x, event.locationInWindow.y - start.y) > 5 else { return }
            down = nil
            let item = NSDraggingItem(pasteboardWriter: url as NSURL)
            let at = convert(event.locationInWindow, from: nil)
            let icon = ClipLibrary.shared.thumbs[url] ?? NSWorkspace.shared.icon(forFile: url.path)
            let h = 96 * icon.size.height / max(icon.size.width, 1)
            item.setDraggingFrame(NSRect(x: at.x - 48, y: at.y - h / 2, width: 96, height: h), contents: icon)
            beginDraggingSession(with: [item], event: event, source: self)
            OverlayController.shared.beginDragOut() // it covers the whole screen: get out of the way of the drop
        }

        func draggingSession(_ session: NSDraggingSession, sourceOperationMaskFor context: NSDraggingContext) -> NSDragOperation { .copy }
        func draggingSession(_ session: NSDraggingSession, endedAt screenPoint: NSPoint, operation: NSDragOperation) {
            OverlayController.shared.endDragOut(dropped: !operation.isEmpty)
        }
    }
}
