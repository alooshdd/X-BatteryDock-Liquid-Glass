// SoundRowModule.cs - glue: docks the BDSound media strip into BatteryDock's shared taskbar row
// (ITaskbarRowModule in BatteryDock.cs). Compile together with BatteryDock.cs, SoundModule.cs,
// EqModule.cs and MicBoost.cs. Shares with the host: fullscreen-game hiding, UI language (English /
// Arabic), the "Start with Windows" entry and "Copy diagnostics".
// Optional switches for tests: --sound-safe (no system writes, no hooks), --apo-dir <folder> (Equalizer
// APO files are written to that folder instead of the real APO config folder).
using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace BDSound
{
    /// <summary>Discovered by BatteryDock via reflection; the strip gets the slot right of the battery pill.</summary>
    public sealed class SoundRowModule : BatteryDock.ITaskbarRowModule
    {
        Rectangle slot;

        public SoundRowModule()
        {
            Form host = BatteryDock.TaskbarRow.HostForm;
            if (host == null || SoundModule.IsInitialized) return;
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--sound-safe", StringComparison.OrdinalIgnoreCase)) SoundModule.SafeMode = true;
                else if (string.Equals(args[i], "--apo-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) ApoConfig.OverrideConfigDir = args[++i];
            }
            SoundModule.WidgetPlacer = delegate(Size wanted) { return slot; };     // host decides the rectangle
            SoundModule.RowLayoutRequested = BatteryDock.TaskbarRow.RequestLayout;   // our width changed -> re-measure
            SoundModule.ExitRequested = delegate { host.Close(); };
            SoundModule.FullscreenProvider = delegate { return BatteryDock.TaskbarRow.FullscreenActive; };
            SoundModule.StartupGetter = delegate { return BatteryDock.TaskbarRow.StartWithWindows; };
            SoundModule.StartupSetter = delegate(bool on) { BatteryDock.TaskbarRow.StartWithWindows = on; };
            SoundModule.LanguageModeGetter = delegate { return BatteryDock.TaskbarRow.LanguageMode; };
            SoundModule.LanguageModeSetter = delegate(int mode) { BatteryDock.TaskbarRow.LanguageMode = mode; };
            SoundModule.SetLanguage(BatteryDock.TaskbarRow.LanguageCode);          // before Init: the menu and pages use it
            BatteryDock.TaskbarRow.LanguageChanged += delegate { SoundModule.SetLanguage(BatteryDock.TaskbarRow.LanguageCode); };
            BatteryDock.TaskbarRow.ExtraDiagnostics = SoundModule.Diagnostics;
            SoundModule.Init(host, IniPath(), true);
        }

        static string IniPath() // the same file BatteryDock uses (exe folder, else %APPDATA%\BatteryDock)
        {
            string p = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "BatteryDock.ini");
            return File.Exists(p) ? p : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BatteryDock", "BatteryDock.ini");
        }

        public int MeasureWidth(int rowHeight, float scale)
        {
            var host = BatteryDock.TaskbarRow.HostForm as BatteryDock.Widget;
            int limit = BatteryDock.TaskbarRow.CustomModuleLimit;
            SoundModule.SetDockLayout(limit, host == null || BatteryDock.UiTheme.BarDark(host.Cfg));
            return SoundModule.MeasureRowWidth(rowHeight);
        }

        public void Place(Rectangle s, bool darkTaskbar, float scale)
        {
            slot = s;
            SoundModule.RowPillBounds = BatteryDock.TaskbarRow.PillBounds;
            SoundModule.RelayoutWidget();
        }

        public void SetVisible(bool visible) { SoundModule.SetWidgetHostVisible(visible); }
        public void BringToFront() { SoundModule.BringWidgetToFront(); }
        public void Shutdown() { SoundModule.Dispose(); }
    }
}
