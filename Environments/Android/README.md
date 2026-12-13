# Android window support

[Window.clef](aarch64/Window.clef) declares the two signed 32-bit size
queries from [android/native_window.h](https://developer.android.com/ndk/reference/group/a-native-window)
in libandroid. Borrow the typed window handle only while its surface is
live. The host owns release. Discard stale surface references on destruction.

Use `surfaceBounds` when the surface matches the window pixel for pixel.
For scaled buffers use `windowBounds` with the window dimensions instead.
Pass density in pixels per dp and left, top, right and bottom insets in
pixels from the same window. Convert pointer coordinates to dp with that
density before hit testing. Invalid sizes or density suspend drawing.
Recalculate on resize, configuration and inset changes. This also covers
[Android 16 large-screen resizing](https://developer.android.com/about/versions/16/behavior-changes-16).

## First device path

1. Target arm64-v8a. Verify the Clef callback export and Android runtime
   imports against a prebuilt NDK sysroot. Link a shared object with
   ld.lld and libandroid. Validate ELF alignment for 16 KB pages.
2. Start with [NativeActivity](https://developer.android.com/ndk/reference/group/native-activity).
   Bind activity and surface callbacks, configuration, input queue, frame
   timing and a reliable source of system bar and cutout insets. Verify
   surface replacement across background, rotation and split screen.
3. Reuse the gallery scene generator and logical layout. Choose a renderer
   separately. Prove a single SVG frame, then animation and touch navigation.
4. Package the library, activity and resources in a signed debug APK using
   prebuilt Android SDK tools. Exercise a phone and resizable tablet before
   adding a deployment profile in Composer.

The declarations and dp conversion can be checked on a desktop. Native
callbacks, an Android renderer and APK packaging remain to be implemented.
