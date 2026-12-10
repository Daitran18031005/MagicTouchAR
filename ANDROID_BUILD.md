# Build MagicTouchAR for Android

## Build from source

1. Clone the `HoangAnh_Feature` branch. Open the project with Unity **6000.5.6f1**.
2. In Unity Hub, add **Android Build Support**, **Android SDK & NDK Tools**, and **OpenJDK** to this editor.
3. Open **File → Build Profiles**, select the Android profile, then select **Switch Profile** if necessary. The global scene list includes `Assets/Scenes/SampleScene.unity`.
4. Leave **Build App Bundle** off to build an APK. The included profile uses **Development Build** for the on-screen tracking diagnostics. Select **Build** and choose where to save the APK.
5. Install the APK on an ARM64 Android phone, grant camera access, and test Solo with one hand. Android tracking and symbol recognition run on the device. The Python webcam streamer is for the desktop workflow.
