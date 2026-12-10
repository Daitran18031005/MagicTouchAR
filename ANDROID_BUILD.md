# Build MagicTouchAR for Android

## Install the existing test build

Download `MagicTouch-v11.apk` from [Android v11](https://github.com/Daitran18031005/MagicTouchAR/releases/tag/android-v11). It is an existing Development Build for ARM64 phones with Android 8.0 (API 26) or newer. Allow camera access when prompted.

## Build from source

1. Clone the `HoangAnh_Feature` branch. Open the project with Unity **6000.5.6f1**.
2. In Unity Hub, add **Android Build Support**, **Android SDK & NDK Tools**, and **OpenJDK** to this editor.
3. Open **File → Build Profiles**, select the Android profile, then select **Switch Profile** if necessary. The global scene list includes `Assets/Scenes/SampleScene.unity`.
4. Leave **Build App Bundle** off to build an APK. The included profile uses **Development Build** for the on-screen tracking diagnostics. Select **Build** and choose where to save the APK.
5. Install the APK on an ARM64 Android phone, grant camera access, and test Solo with one hand. Android tracking and symbol recognition run on the device. The Python webcam streamer is for the desktop workflow.

The v11 download is an archived test build. A build from this branch uses the source at the checked-out commit.
