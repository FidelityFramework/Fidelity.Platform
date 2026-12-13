# iOS window support

[UIKit.clef](aarch64/UIKit.clef) binds the main-thread UIKit queries for
Reduce Motion and Bold Text from UIKit/UIAccessibility.h on arm64. Its
`viewBounds` adapter converts view-local bounds and safe-area insets in
points into a [Viewport](../../Contracts/Viewport.clef). It rounds inward
to keep interactive content clear of fractional edges.

Keep one viewport per window. Supply the current view width, height and
left, top, right, bottom insets after layout and on
[safe area changes](https://developer.apple.com/documentation/uikit/uiview/safeareainsetsdidchange()).
Deliver input in the same local coordinates. Use display scale only at
rasterization. Skip drawing while either usable dimension is zero.
Recompute on window resizing even if device orientation stays unchanged.

The host owns UIKit scene creation, foreground/background transitions,
event callbacks, display timing and presentation. The D5 Gallery supplies
an experimental Swift host. A deployable profile must select the target ABI.
Composer owns bundle metadata, packaging and signing. Support both portrait
and landscape on iPad and allow window resizing per
[Apple TN3192](https://developer.apple.com/documentation/technotes/tn3192-migrating-your-app-from-the-deprecated-uirequiresfullscreen-key).

Check with `clef check Environments/iOS/aarch64/Fidelity.Platform.iOS.fidproj --analysis`
from the package root. The executable in `tests/Mobile` exercises geometry
without making UIKit or Android calls.
