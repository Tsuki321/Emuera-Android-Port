# EraTW for Android

A dedicated Android app for the AnonTW English Modding branch of eraToho The World,
based on the Emuera Android port and its EEv56 interpreter. EraTW contains adult content.

## Install and play

1. Download the `eratw-android` artifact from a successful [Android Build run](https://github.com/Tsuki321/Emuera-Android-Port/actions/workflows/android-build.yml?query=branch%3Aandroid%2Feratw).
2. Unzip the artifact and open the signed APK on your Android device.
3. Start **EraTW** and tap **Download from GitGud** for the initial install. For
   offline installation, tap **Import GitGud ZIP** and select the original AnonTW ZIP.
4. Tap **Play** once the installer finishes.

Rotate your device to switch between portrait and landscape during play. Tap
**Hide** to collapse the input bar and **Show controls** to bring it back.
Swipe inward from the display edge to temporarily reveal Android's navigation bar.

The APK uses development signing in CI. Game updates use the installed APK and
preserve its save directory. APK upgrades require the same Android signing key.

## Game updates

After installation, the launcher checks the [AnonTW English Modding branch](https://gitgud.io/Legis1998/anon-tw/-/tree/anon-tw_eng-modding)
when it opens or returns to the foreground. **Check GitGud now** makes an immediate
check. An unchanged commit needs no download. A new commit uses a full ZIP, about
300 MB for the initial snapshot. The game can keep using its installed revision
while the app downloads and extracts a newer one. The next launch uses the new
revision after the complete archive has been installed. The updater respects
GitGud's retry delay on temporary errors.

The downloaded assets stay in the app's private storage. The app copies the
runtime assets byte-for-byte and keeps saves and configuration outside versioned
game folders. Set aside storage for the ZIP and two extracted revisions while
updating. The game may provide its own save migration menu after a content update.

## GitHub Actions

The workflow builds the Release APK and runs the host test suite. The emulator
job installs that APK, imports a non-adult ERB fixture through Android's document
picker, starts the interpreter, and verifies the first rendered frame. It also
force-stops and reopens the app to verify offline play.

The workflow's **gitgud_smoke** option downloads the current upstream snapshot and
tests the real title screen in the interpreter. Game content is fetched from GitGud
at test time. The APK and Actions artifacts contain no downloaded game content.

The interpreter streams source files instead of preloading every script. PNG,
WebP, and other sprite files are decoded as needed and use a 32 MiB cache, with
room for a single larger image. The Android console renders into one display
bitmap and redraws it as content changes.

---

## License

This project is licensed under the **zlib/libpng license** — see [LICENSE](LICENSE) for details.

The original Emuera engine is copyright © 2008– MinorShift and 妊）|дﾟ)の中の人, used under the same zlib/libpng license.

Third-party components:
- **libwebp** — Copyright © 2010 Google Inc., BSD 3-Clause license (see `Readme/License/LibWebp.LICENSE.txt`)

---

## Credits

| Name | Role |
|---|---|
| MinorShift, 妊）|дﾟ)の中の人 | Original Emuera 1.824 engine |
| evilmask | Emuera.EM — modified Emuera files used as the base for this port |
| Enter | EmueraEE extensions (sound, WebP, extra commands) |
| Tsuki321 | Android port |
