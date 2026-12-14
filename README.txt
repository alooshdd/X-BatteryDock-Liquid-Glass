BatteryDock 1.0 - ultra-light taskbar battery widget (original code)
=====================================================================

Files
  BatteryDock.cs   battery widget, panel, settings, English/Arabic UI (C# 5, WinForms/GDI+, no dependencies)
  SoundModule.cs   media strip, volume/mixer, output priority, sound panel (+ EqModule.cs, MicBoost.cs)
  SoundRowModule.cs glue that docks the media strip right of the battery capsule
  Island.cs        the Island: top-centre tab / panel (combined build only, see below)
  build.bat        builds BatteryDock.exe with C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
                   ("build.bat standalone" = BatteryDock.cs only; by default the sound files are added
                   when present, and if that combined build fails the standalone exe is built instead)
                   BatteryDock.cs and SoundModule.cs contain Arabic text and are saved as UTF-8 WITH BOM
                   (without the BOM csc would read them as ANSI).
  BatteryDock.exe  the compiled widget
  BatteryDock.ini  settings, created next to the exe (falls back to %APPDATA%\BatteryDock if the
                   folder is read-only). Only values that differ from the defaults are written.
  PHONE.txt        step by step (Egyptian Arabic): phone battery over home Wi-Fi with MacroDroid
  sound-build\     test harnesses (SoundTest.cs, DockTest.cs) and their reports / screenshots.
                   DockTest's "Start with Windows" test writes the real HKCU Run value - to keep the
                   installed entry untouched run a copy without TestAutoStart (DockTest-noautostart.exe).

Use
  Run BatteryDock.exe. A capsule (device icon + battery + %) docks on the taskbar next to Start.
  Hover: info card (name, level, connection). Click: panel (Devices / General / Design).
  Right-click: menu. Drag: move (Custom position). Running the exe again opens the panel.
  BatteryDock.exe --exit                         close the running instance
  BatteryDock.exe --diag [file.txt]              report what every data source returns, plus what the
                                                 running widget shows now (its devices and X3 reader)
  BatteryDock.exe --preview [file.png]           render all styles + hover card to a PNG
  BatteryDock.exe --island-preview [file.png]    render the Island collapsed + open (English, Arabic)
  General > System > "Copy diagnostics" puts the --diag report plus the running state on the clipboard.
  Rename a device: add  [Names]  then  <key>=New name  to the INI (keys are shown by --diag,
  e.g. hid:1D57:FA60 or bt:001122334455).
  Device order: Devices tab, the up / down arrows at the start of each row. Saved as DeviceOrder=
  (device keys, ';' separated) and used by the capsule, panel list, hover card and Island; new or
  unknown devices go after the ordered ones.

Custom taskbar (combined build)
  General > Custom taskbar replaces the bottom Windows taskbar on the selected display. Off by default.
  Its floating glass surface is centered and adapts to the app count and battery/media width. Rounded
  corners are transparent; subtle static gradients, separators and mint activity marks keep idle cost low.
  Start opens the original Windows Start menu. Programs pinned with Windows taskbar shortcuts appear
  first, including closed programs. Click a closed pin to launch its original shortcut (arguments and
  working directory are preserved); click a running program to activate / minimize it. Windows with
  the same explicit app identity share their pinned button. Other running windows follow, with a
  More apps overflow when space is limited. Closed pins have no running indicator.
  Pins are read from the user's User Pinned\TaskBar shortcut folder, in shortcut-name order. File
  change notifications refresh pin / unpin changes without polling or changing Windows' pin list.
  Shell shortcut and icon loading happens on a temporary worker, so it does not block the bar.
  Existing battery / media controls sit before the volume button and local clock. Arabic mirrors the bar.
  Right-click the custom bar > Restore Windows taskbar, or turn the General switch off, to restore Explorer.
  Native tray icons are not copied; the sound button opens BatteryDock's Volume page.
  Requires a visible bottom taskbar with Windows auto-hide off. Other displays keep their Windows bars.
  Explorer's work-area reservation and taskbar settings stay unchanged. A second process of the SAME exe
  waits on process-exit events and restores the native bar if BatteryDock crashes; no polling timer.
  BatteryDock.exe --custom-taskbar               enable at launch
  BatteryDock.exe --taskbar-preview [file.png]   render English / Arabic sample bars without hiding Windows
  Tests: sound-build\build_custom_taskbar_test.bat (safe render/native-Start routing/RTL/DPI/GDI checks).
  After closing BatteryDock: powershell -File sound-build\test_custom_taskbar.ps1
  runs isolated normal-exit/crash recovery checks and restores Explorer in finally.

Fullscreen
  General > "Hide in fullscreen": Games only (default) / Any app / Never.
  Games only hides the row for Direct3D exclusive fullscreen and presentation mode, and for a
  fullscreen window whose process is NOT on the "Not games" list (INI key NonGameApps, default
  claude;chrome;msedge;opera;opera_gx;firefox;brave;code;devenv;discord;spotify;explorer;notepad;
  windowsterminal). So a fullscreen Claude app or a browser in F11 keeps the widget. The General tab
  shows why the widget is or was hidden. Purely event driven (foreground / fullscreen shell events).
  Test switch: --fs-sim <name> pretends the foreground process is <name>.

Island
  A small black tab hangs from the top centre of the primary screen. Hover it and it opens into a
  panel: current media (art, title, artist, previous / play-pause / next), the month with this week
  (today highlighted) and the battery level of the devices the capsule shows. It closes when the
  mouse leaves. On by default; switch: General > Island, or the right-click menu (INI key Island=0).
  The expanded Liquid Glass panel blurs the screen behind it and blends those colors through one
  even dark tint across the whole panel, captured once per opening and kept in memory only.
  General > Island glass controls blur (0-12 px) and opacity (0-100%). Hover opens immediately;
  its eased resize and content fade use the same short-lived animation timer; nothing runs while
  closed and idle. Never takes focus, not in
  Alt+Tab, hidden with the row in fullscreen games, follows DPI changes.
  No timer runs while it is closed and idle. No webcam, no calendar account (the date is local).

Sound module extras
  Ctrl+Alt+E (Equalizer page, on by default; INI [Equalizer] Hotkey=0 to turn off, HotkeyKeys=Ctrl+Alt+E)
  switches the EQ profile Games <-> Music and shows a small toast. RegisterHotKey, no keyboard hook;
  if another app owns the combination the page says so and nothing else happens.
  The Equalizer and Mic pages show a warning card with the exact fix when Equalizer APO is missing or
  not installed on the device: open Equalizer APO Device Selector, tick the device, OK, restart Windows.
  Mic driver boost: the level before the first change is saved to the INI at once and put back when
  the boost is turned off, when BatteryDock exits, and at the next start after a crash.

Start with Windows
  One HKCU\Software\Microsoft\Windows\CurrentVersion\Run value "BatteryDock" with the exe's current path
  (verified after every change; a Task Manager "disabled" mark is cleared when you turn it on).
  If you move BatteryDock.exe, turn the switch off and on again so the entry points to the new place.

Data sources (all read-only, nothing is ever written to a device)
  1. Bluetooth: Windows' PnP battery property {104EA319-6EE2-4701-BD47-8DDBF425BBE5},2 via SetupAPI,
     connection state via BluetoothAPIs / PnP. A device that reports no level is shown as
     "connected" with an empty battery and "--" plus an (i) tooltip explaining why (no invented numbers).
     Devices > "Hide devices without a battery reading" keeps them off the taskbar.
  2. Laptop battery: GetSystemPowerStatus (shown only if the PC has one).
  3. 2.4 GHz receivers: detected by USB VID/PID.
     Attack Shark X3 (receiver VID_1D57&PID_FA60): the receiver pushes an input report about every 2 s
     on its status collection (usage page 0x000A, usage 0), without being asked:
         03 10 40 SS LL    report 3, event 0x4010 = battery, SS 0 = mouse asleep, LL = level 1..10
     BatteryDock shows LL*10 % (10 % steps, the same number the vendor app shows). This is the vendor
     app's own decode (X3.exe / hiddriver_1.dll, checked by read-only analysis and a live capture).
     A background thread keeps one read pending on that collection (GENERIC_READ, shared with the
     vendor app; no polling, nothing is sent to the receiver) and asks for a rescan only when the
     level or the asleep state changes. Status byte 0, or no report for 6.5 s (mouse off / out of
     range), = asleep: the last reading stays, drawn dimmer, "Asleep · last reading". Before the first
     report the row says "waiting for the mouse". The mouse on its USB cable (VID_1D57&PID_FA61) =
     charging. Unplug / replug: the reader ends with the device and the next scan starts a new one.
     Other event codes on that collection (0x1000, 0x2000, 0x5010, 0x6000, 0x7000, 0x8000) are ignored.
     Other 2.4 GHz receivers (e.g. 25A7:FA17) stay "battery not readable (vendor protocol)".
     Any HID device that declares a standard battery usage is read with a plain GET.
  4. Phone over the home network (General > Phone (home network), OFF by default; setup: PHONE.txt).
     MacroDroid on the phone POSTs its level to http://<PC address>:48251/battery. While the switch is off
     no port is open. On: one listener, asynchronous accept (no polling, no timer); served only for
     loopback and private IPv4 addresses inside this PC's own home subnet (others are closed unanswered);
     secret token in the "X-BatteryDock-Token" header (or "Authorization: Bearer", or the POST body) -
     anything in the URL query is refused; body = an integer 0..100 only ("85", "level=85" or
     {"level":85}). Optional charging flag: header "X-BatteryDock-Charging: 0|1" and/or a "charging"
     field (0 or 1) in the form / JSON body (both given must agree); 1 = the charging bolt on the phone's
     row (also over a live Bluetooth level), 0 or absent clears it, and it is dropped once the reading is
     stale (90 min); not saved across restarts. 2 KB headers / 256 B body / 3 s per request, at most 4 at once. The token is shown in
     the panel (masked until "Show"), never in --diag or "Copy diagnostics".
     The reading goes into the paired phone's own row (matched by its remembered key or
     the "Device name to match" setting; with neither, a separate "Phone" row); it stays on the taskbar while Bluetooth is off, is dimmed
     after 90 min without an update and shows "--" after 24 h. A live Bluetooth level wins. No
     connect / disconnect alerts for the network reading. BatteryDock adds no firewall rule: when Windows
     asks, allow Private networks only (and the network profile must be Private).

Bluetooth audio receiver (sound panel > Receiver)
  Plays a paired phone's sound through this PC (the PC acts as its Bluetooth speaker), with Windows'
  own Windows.Media.Audio.AudioPlaybackConnection (Windows 10 2004 or later): pick the paired device,
  Open connection / Close connection, status "Connected to ...". Event driven (StateChanged and the async
  completions, no polling). Close connection, exit and a phone that leaves release BatteryDock's own
  connection object only - a connection another app holds (e.g. the Store app "Bluetooth Audio
  Receiver") is never touched. "Reconnect automatically" (off by default) opens the saved device when
  BatteryDock starts and keeps it ready so the phone can connect again by itself. INI section [BtReceiver].
  Needs Windows.Devices.winmd at build time (build.bat adds it).

Android screen mirror (Phone button on the taskbar row)
  The compact Liquid Glass Phone button (phone + touch cursor) toggles a blurred, translucent control panel and a separate scrcpy phone window. Hiding the panel
  keeps the mirror running. The app automatically discovers USB
  phones and previously paired Android Wireless debugging devices; select a phone by its model name. No IP,
  port or pairing code is entered into BatteryDock. When a USB phone is selected, scrcpy can enable its
  temporary ADB-over-TCP connection automatically; a previously paired wireless device is reconnected by ADB.
  First-time USB authorization and Wireless debugging pairing still require the user to approve the prompt or
  complete pairing in Android settings. Bluetooth PAN is just a possible network route when ADB discovery is
  available over it; Bluetooth itself does not carry the video stream. The Bluetooth audio receiver remains
  available from the same panel.
  On an explicit Connect action, scrcpy forwards mouse/touch and keyboard input to the selected phone, with
  audio disabled. ADB sends scrcpy's temporary server to the selected phone and scrcpy removes it when the
  session ends. Hide the control panel with its Hide button or Phone taskbar icon; the mirror continues running. The Full screen
  button maximizes/restores the separate black scrcpy window and preserves the phone's aspect ratio. Device
  addresses stay in memory only and are not written to diagnostics.
  BatteryDock uses a per-process ADB server port and shuts down only that server on disconnect/exit; it does
  not stop another application's normal ADB server.
  The combined `build.bat` downloads the official scrcpy v5.1 Windows x64 archive and checks SHA-256
  `c605b06a5875f54dcceecc499dcee0eca0e3102ecfacf738660c12dbcbdc78d4` before embedding it. The package's
  Apache-2.0 `LICENSE.txt` is extracted with the runtime to `%LOCALAPPDATA%\BatteryDock\PhoneMirror`.

Looks
  Design > Widget style: Frame / Frameless / Capsules / Neon / Liquid Glass (default). Liquid Glass =
  translucent frosted capsules (one per device; the media strip uses the same body height and recipe):
  soft drop shadow, tinted body (dark or light from Theme), sheen + a soft specular glow along the top
  edge, light inner rim and a thin outer edge; the level text has a faint halo so it reads on any
  background. Painted with static alpha gradients on the per-pixel-alpha surface: no blur, no screen
  capture, no animation or timer - a repaint (~5 ms) happens only when something changes.
  "Background opacity" sets the strength of the glass tint. Hover cards and the volume / EQ toast use the
  same glass; the panel has capsule controls. Sound panel > General > Frame: "Liquid Glass".

Gaming / resource behaviour
  Event driven (device, Bluetooth, power, display, shell events) + one 60 s poll. No other timer runs
  while idle (blink, effects, hover card, toasts only while active). The X3 reader thread sleeps in a
  blocking wait on its pending read and wakes only for a report (and once after 6.5 s of silence). BelowNormal priority + EcoQoS,
  Idle priority and hidden while a fullscreen game runs. Working set trimmed after every poll
  (~0 % CPU idle). Single instance. All GDI objects are disposed. The phone listener (only when switched
  on) waits in the system's I/O completion port and uses no CPU until a request arrives.

Sharing the taskbar row (for a media strip or other module)
  Implement BatteryDock.ITaskbarRowModule (MeasureWidth / Place / SetVisible / BringToFront /
  Shutdown) in a public class with a parameterless constructor and compile it into the same exe.
  BatteryDock finds it automatically, reserves a slot right of the capsule (8 px gap at 100 %),
  positions the whole row (capsule + modules) next to Start, hides it for fullscreen games and
  re-places it on every layout. TaskbarRow also shares FullscreenActive, the UI language
  (LanguageCode / LanguageMode / LanguageChanged), StartWithWindows and ExtraDiagnostics.

Not included / limits
  Windows-only (Win10/11). Vertical taskbars: the capsule works, row modules are placed for
  horizontal taskbars only. With an auto-hiding taskbar the widget stays on top of the hidden bar.

العربية (Arabic)
================
  اللغة: من اللوحة > عام > اللغة اختر «تلقائي» أو English أو «العربية». عند اختيار العربية تُعرض
  الواجهة من اليمين إلى اليسار. «تلقائي» يتبع لغة عرض ويندوز.
  الإخفاء في ملء الشاشة: «الألعاب فقط» (الافتراضي) يُخفي الأداة مع الألعاب فقط، أما تطبيق Claude
  والمتصفحات بملء الشاشة فتبقى معها الأداة ظاهرة. يمكن تعديل قائمة «ليست ألعابًا» من تبويب عام.
  مفتاح الاختصار Ctrl+Alt+E يبدّل ملف المعادل الصوتي بين «ألعاب» و«موسيقى» ويعرض إشعارًا صغيرًا.
  إذا لم يكن Equalizer APO مثبّتًا تظهر بطاقة تحذير بخطوات الإصلاح: افتح Equalizer APO Device
  Selector، وحدّد الجهاز، ثم انقر OK وأعد تشغيل ويندوز.
  التشغيل مع بدء ويندوز يحفظ المسار الحالي لملف BatteryDock.exe؛ إذا نقلت الملف فأوقف الخيار ثم
  شغّله مجددًا.
  نسخ معلومات التشخيص: عام > النظام > «نسخ معلومات التشخيص».
  ماوس Attack Shark X3: تُقرأ نسبة البطارية من تقرير الحالة الذي يرسله المستقبِل كل ثانيتين تقريبًا
  (قراءة فقط، بخطوات 10%). عندما ينام الماوس تبقى آخر قراءة ظاهرة بلون أخفت مع «في وضع السكون · آخر قراءة».
  بطارية الهاتف عبر الشبكة المنزلية: عام > «الهاتف (الشبكة المنزلية)» (مغلقة افتراضيًا، ولا يُفتح أي منفذ
  وهي مغلقة). يرسل MacroDroid على الهاتف النسبة عبر Wi-Fi المنزل، وتظهر في صف الهاتف نفسه على شريط المهام.
  الخطوات كاملة بالعامية المصرية في PHONE.txt. عند سؤال جدار الحماية اسمح بالشبكات الخاصة (Private) فقط.
  المظهر: التصميم > نمط الأداة > «زجاج سائل» (الافتراضي): كبسولات زجاجية شفافة بلمعة علوية وحافة مضيئة،
  مرسومة بتدرجات ثابتة بلا تمويه ولا التقاط للشاشة ولا مؤقتات.
  مستقبِل صوت البلوتوث: لوحة الصوت > «المستقبِل»: اختر الهاتف المقترن ثم «فتح الاتصال» ليُشغَّل صوت الهاتف
  عبر الكمبيوتر، و«إغلاق الاتصال» لإنهائه (يحرر اتصال BatteryDock فقط ولا يمس اتصال تطبيق آخر).
  «إعادة الاتصال تلقائيًا» مغلقة افتراضيًا.
  عرض شاشة Android: زر «الموبايل» بجانب شريط المهام يفتح لوحة BatteryDock فيها عرض الشاشة واختيارات USB
  وWi-Fi أو Bluetooth PAN. البلوتوث هنا مسار شبكة بعنوان IP، مش نقل فيديو مباشر بالبلوتوث. عرض الشاشة فقط؛
  لا يوجد تحكم باللمس أو لوحة المفاتيح. عند الضغط على اتصال يرسل ADB خادم scrcpy المؤقت للموبايل ويحذفه
  عند إنهاء الجلسة. رمز الاقتران والعنوان لا يتم حفظهما. يستخدم BatteryDock منفذ ADB خاصًا به ويوقف خادمه
  وحده عند الفصل. يعمل الصوت من زر «مستقبِل صوت البلوتوث» المنفصل.
