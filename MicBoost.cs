// MicBoost.cs - BatteryDock microphone boost beyond Windows' 100 %, two independent methods:
//  (a) Equalizer APO: a "Device: {mic guid}" + "Preamp: +N dB" block in batterydock_eq.txt
//      (only works if Equalizer APO is really loaded on that capture endpoint);
//  (b) the driver's own boost / gain part, found by walking the Core Audio device topology
//      (IDeviceTopology -> IConnector -> IPart ... IAudioVolumeLevel / IAudioAutoGainControl).
// Probing is strictly read-only. Levels are only changed after an explicit user action in the Mic page
// (driver boost "On" / Apply); the part's original level is saved to the INI first and is put back when
// the boost is turned off, when BatteryDock exits, or at the next start after a crash.
// Original code. C# 5 / .NET Framework 4.x, no dependencies. Compiled together with SoundModule.cs.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace BDSound
{
    // =====================================================================================
    //  Device topology interop (devicetopology.h)
    // =====================================================================================
    [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDeviceTopology
    {
        [PreserveSig] int GetConnectorCount(out uint count);
        [PreserveSig] int GetConnector(uint index, out IConnector connector);
        [PreserveSig] int GetSubunitCount(out uint count);
        [PreserveSig] int GetSubunit(uint index, [MarshalAs(UnmanagedType.IUnknown)] out object subunit);
        [PreserveSig] int GetPartById(uint id, out IPart part);
        [PreserveSig] int GetDeviceId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetSignalPath(IPart from, IPart to, int rejectMixedPaths, out IPartsList parts);
    }

    [ComImport, Guid("9c2c4058-23f5-41de-877a-df3af236a09e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IConnector
    {
        [PreserveSig] int GetConnectorType(out int type);   // IConnector::GetType
        [PreserveSig] int GetDataFlow(out int flow);
        [PreserveSig] int ConnectTo(IConnector other);
        [PreserveSig] int Disconnect();
        [PreserveSig] int IsConnected(out int connected);
        [PreserveSig] int GetConnectedTo(out IConnector other);
        [PreserveSig] int GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("AE2DE0E4-5BCA-4F2D-AA46-5D13F8FDB3A9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPart
    {
        [PreserveSig] int GetName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int GetLocalId(out uint id);
        [PreserveSig] int GetGlobalId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetPartType(out int type);
        [PreserveSig] int GetSubType(out Guid subType);
        [PreserveSig] int GetControlInterfaceCount(out uint count);
        [PreserveSig] int GetControlInterface(uint index, out IControlInterface ci);
        [PreserveSig] int EnumPartsIncoming(out IPartsList parts);
        [PreserveSig] int EnumPartsOutgoing(out IPartsList parts);
        [PreserveSig] int GetTopologyObject(out IDeviceTopology topology);
        [PreserveSig] int Activate(uint clsCtx, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int RegisterControlChangeCallback(ref Guid iid, IntPtr notify);
        [PreserveSig] int UnregisterControlChangeCallback(IntPtr notify);
    }

    [ComImport, Guid("6DAA848C-5EB0-45CC-AEA5-998A2CDA1FFB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPartsList
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetPart(uint index, out IPart part);
    }

    [ComImport, Guid("45d37c3f-5140-444a-ae24-400789f3cbf3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IControlInterface
    {
        [PreserveSig] int GetName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int GetIID(out Guid iid);
    }

    // IAudioVolumeLevel derives from IPerChannelDbLevel without adding methods.
    [ComImport, Guid("7FB7B48F-531D-44A2-BCB3-5AD5A134B3DC"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioVolumeLevel
    {
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int GetLevelRange(uint channel, out float minDb, out float maxDb, out float stepDb);
        [PreserveSig] int GetLevel(uint channel, out float db);
        [PreserveSig] int SetLevel(uint channel, float db, ref Guid ctx);
        [PreserveSig] int SetLevelUniform(float db, ref Guid ctx);
        [PreserveSig] int SetLevelAllChannels([MarshalAs(UnmanagedType.LPArray)] float[] levels, uint count, ref Guid ctx);
    }

    [ComImport, Guid("85401FD4-6DE4-4b9d-9869-2D6753A82F3C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioAutoGainControl
    {
        [PreserveSig] int GetEnabled(out int enabled);
        [PreserveSig] int SetEnabled(int enable, ref Guid ctx);
    }

    [ComImport, Guid("DF45AEEA-B74A-4B6B-AFAD-2366B6AA012E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioMute
    {
        [PreserveSig] int SetMute(int mute, ref Guid ctx);
        [PreserveSig] int GetMute(out int mute);
    }

    [ComImport, Guid("4F03DC02-5E6E-4653-8F72-A030C123D598"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioInputSelector
    {
        [PreserveSig] int GetSelection(out uint id);
        [PreserveSig] int SetSelection(uint id, ref Guid ctx);
    }

    [ComImport, Guid("7D8B1437-DD53-4350-9C1B-1EE2890BD938"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioLoudness
    {
        [PreserveSig] int GetEnabled(out int enabled);
        [PreserveSig] int SetEnabled(int enable, ref Guid ctx);
    }

    // =====================================================================================
    //  Report model
    // =====================================================================================
    public sealed class MicPart
    {
        public string Name = "";
        public uint LocalId;
        public string GlobalId = "";
        public bool IsConnector;
        public int ConnectorType = -1;
        public Guid SubType;
        public string SubTypeName = "";
        public int Depth;
        public readonly List<string> Controls = new List<string>();
        public bool HasLevel;
        public uint Channels;
        public float MinDb, MaxDb, StepDb;
        public float[] LevelsDb = new float[0];
        public string Agc, Mute, Selector, Loudness;
        public bool BoostCandidate;

        public float CurrentDb { get { return LevelsDb.Length > 0 ? LevelsDb[0] : 0f; } }

        public override string ToString()
        {
            var sb = new StringBuilder();
            sb.Append(new string(' ', Math.Min(Depth, 8) * 2)).Append(IsConnector ? "[connector] " : "[subunit] ");
            sb.Append(string.IsNullOrEmpty(Name) ? "(unnamed)" : "\"" + Name + "\"").Append(" id=").Append(LocalId).Append(" ").Append(SubTypeName);
            if (HasLevel)
                sb.AppendFormat(CultureInfo.InvariantCulture, " LEVEL {0} ch, range {1:0.##}..{2:0.##} dB step {3:0.###}, now {4:0.##} dB", Channels, MinDb, MaxDb, StepDb, CurrentDb);
            if (Agc != null) sb.Append(" AGC=").Append(Agc);
            if (Mute != null) sb.Append(" mute=").Append(Mute);
            if (Selector != null) sb.Append(" selector=").Append(Selector);
            if (Loudness != null) sb.Append(" loudness=").Append(Loudness);
            if (BoostCandidate) sb.Append("  <-- BOOST/GAIN CANDIDATE");
            return sb.ToString();
        }
    }

    public sealed class MicReport
    {
        public AudioDevice Device;
        public bool EndpointOk;
        public float Scalar, LevelDb, MinDb, MaxDb, StepDb;
        public bool Muted;
        public uint HardwareMask;
        public string AdapterId;
        public string TopologyError;
        public readonly List<MicPart> Parts = new List<MicPart>();
        public bool ApoRegistered;
        public MicPart Boost;
        public MicPart Agc;
        public string Verdict = "";
    }

    // =====================================================================================
    //  Probe / set / APO block
    // =====================================================================================
    public static class MicBoost
    {
        public const string Section = "MicBoost";
        public static bool ApoEnabled;
        public static double ApoPreampDb = 10;
        public static string ApoDeviceId = "";

        static readonly Guid IID_IAudioVolumeLevel = new Guid("7FB7B48F-531D-44A2-BCB3-5AD5A134B3DC");
        static readonly Guid IID_IAudioAutoGainControl = new Guid("85401FD4-6DE4-4b9d-9869-2D6753A82F3C");
        static readonly Guid IID_IAudioMute = new Guid("DF45AEEA-B74A-4B6B-AFAD-2366B6AA012E");
        static readonly Guid IID_IAudioInputSelector = new Guid("4F03DC02-5E6E-4653-8F72-A030C123D598");
        static readonly Guid IID_IAudioLoudness = new Guid("7D8B1437-DD53-4350-9C1B-1EE2890BD938");
        static readonly Guid KS_VOLUME = new Guid("3A5ACC00-C557-11D0-8A2B-00A0C9255AC1");

        static readonly Dictionary<Guid, string> subtypeNames = new Dictionary<Guid, string>
        {
            { new Guid("3A5ACC00-C557-11D0-8A2B-00A0C9255AC1"), "VOLUME" },
            { new Guid("02B223C0-C557-11D0-8A2B-00A0C9255AC1"), "MUTE" },
            { new Guid("E88C9BA0-C557-11D0-8A2B-00A0C9255AC1"), "AGC" },
            { new Guid("41887440-C557-11D0-8A2B-00A0C9255AC1"), "LOUDNESS" },
            { new Guid("DA441A60-C556-11D0-8A2B-00A0C9255AC1"), "SUM" },
            { new Guid("2CEAF780-C556-11D0-8A2B-00A0C9255AC1"), "MUX" },
            { new Guid("4D837FE0-C555-11D0-8A2B-00A0C9255AC1"), "ADC" },
            { new Guid("E573ADC0-C555-11D0-8A2B-00A0C9255AC1"), "SUPERMIX" },
            { new Guid("A085651E-5F0D-4B36-A869-D195D6AB4B9E"), "PEAKMETER" },
            { new Guid("941C7AC0-C559-11D0-8A2B-00A0C9255AC1"), "DEV_SPECIFIC" },
            { new Guid("DFF21BE1-F70F-11D0-B917-00A0C9223196"), "MICROPHONE" },
            { new Guid("DFF21BE2-F70F-11D0-B917-00A0C9223196"), "DESKTOP_MIC" },
            { new Guid("DFF21BE3-F70F-11D0-B917-00A0C9223196"), "PERSONAL_MIC" },
            { new Guid("DFF21BE5-F70F-11D0-B917-00A0C9223196"), "MIC_ARRAY" },
            { new Guid("DFF21CE6-F70F-11D0-B917-00A0C9223196"), "HEADSET" },
            { new Guid("DFF21FE1-F70F-11D0-B917-00A0C9223196"), "LINE_CONNECTOR" },
            { new Guid("DFF21FE5-F70F-11D0-B917-00A0C9223196"), "SPDIF" },
            { new Guid("DFF220F3-F70F-11D0-B917-00A0C9223196"), "LEGACY_AUDIO" },
            { new Guid("DFF21CE1-F70F-11D0-B917-00A0C9223196"), "HANDSET" },
            { new Guid("DFF21CE2-F70F-11D0-B917-00A0C9223196"), "HEADSET (BT)" },
            { new Guid("2EB07EA0-7E70-11D0-A5D6-28DB04C10000"), "ANALOG_CONNECTOR" },
        };

        // ---- driver boost with remembered original levels ----------------------------------------------
        // One original level is kept per device + driver part (OrigCount / Orig<n>Device / Orig<n>Part /
        // Orig<n>Db in the INI). Before a part is changed for the first time its current level is written to
        // the INI and read back; if that fails the part is not touched. A pending original is never
        // overwritten, so a boosted level can never become the "original". Turning the boost off, exiting, the
        // next start after a crash, and plugging a device back in put the levels back; an original is only
        // forgotten once its restore succeeded, so e.g. an unplugged mic is restored later without blocking
        // another mic from being boosted with its own saved original.
        public sealed class Original
        {
            public string Device, Part;
            public float Db;
            public Original(string device, string part, float db) { Device = device; Part = part; Db = db; }
        }

        public static bool DriverBoostOn;          // user setting: keep the boost while BatteryDock runs
        public static float DriverBoostDb;         // wanted level of the driver part
        public static string DriverDevice = "", DriverPart = "";
        public static string LastDriverMessage = "";
        static readonly List<Original> originals = new List<Original>();
        static int persistedCount;                 // Orig<n> keys currently in the INI (to remove stale ones)
        static SoundIni store;

        /// <summary>True while at least one changed driver part still has its original level pending.</summary>
        public static bool HasOriginal { get { return originals.Count > 0; } }
        public static int PendingOriginals { get { return originals.Count; } }

        public static bool TryGetOriginal(string device, string part, out float db)
        {
            Original o = Find(device, part);
            db = o == null ? 0f : o.Db;
            return o != null;
        }

        /// <summary>Copy of the pending originals (diagnostics, tests).</summary>
        public static List<Original> Originals { get { return new List<Original>(originals); } }

        static Original Find(string device, string part)
        {
            foreach (Original o in originals) if (o.Device == device && o.Part == part) return o;
            return null;
        }

        static bool IsActiveTarget(Original o) { return DriverBoostOn && o.Device == DriverDevice && o.Part == DriverPart; }

        /// <summary>Level writer: (deviceId, partGlobalId, dB) -> ok. Null = the real driver (SetPartLevel).
        /// Tests plug in a fake so no real microphone level is ever touched.</summary>
        internal delegate bool LevelWriter(string deviceId, string partId, float db, out string error);
        internal static LevelWriter Writer { get; set; }

        public static void Load(SoundIni ini)
        {
            store = ini;
            ApoEnabled = ini.GetBool(Section, "ApoEnabled", false);
            ApoPreampDb = EqProfile.Clamp(ini.GetDouble(Section, "ApoPreampDb", 10), 0, 20);
            ApoDeviceId = ini.Get(Section, "ApoDevice", "");
            DriverBoostOn = ini.GetBool(Section, "DriverBoost", false);
            DriverBoostDb = (float)ini.GetDouble(Section, "DriverBoostDb", 0);
            DriverDevice = ini.Get(Section, "DriverDevice", "");
            DriverPart = ini.Get(Section, "DriverPart", "");
            originals.Clear();
            persistedCount = Math.Max(0, Math.Min(64, ini.GetInt(Section, "OrigCount", 0)));
            for (int i = 1; i <= persistedCount; i++)
                AddLoaded(ini.Get(Section, "Orig" + i + "Device", ""), ini.Get(Section, "Orig" + i + "Part", ""), ini.GetDouble(Section, "Orig" + i + "Db", double.NaN));
            // single-entry keys written by an earlier build of this version
            AddLoaded(ini.Get(Section, "OrigDevice", ""), ini.Get(Section, "OrigPart", ""), ini.GetDouble(Section, "OrigDb", double.NaN));
        }

        static void AddLoaded(string device, string part, double db)
        {
            if (string.IsNullOrEmpty(device) || string.IsNullOrEmpty(part) || double.IsNaN(db) || Find(device, part) != null) return;
            originals.Add(new Original(device, part, (float)db));
        }

        public static void Save(SoundIni ini)
        {
            ini.SetBool(Section, "ApoEnabled", ApoEnabled);
            ini.SetDouble(Section, "ApoPreampDb", ApoPreampDb);
            ini.Set(Section, "ApoDevice", ApoDeviceId ?? "");
            ini.SetBool(Section, "DriverBoost", DriverBoostOn);
            ini.SetDouble(Section, "DriverBoostDb", DriverBoostDb);
            ini.Set(Section, "DriverDevice", DriverDevice ?? "");
            ini.Set(Section, "DriverPart", DriverPart ?? "");
            // Orig* keys are written immediately by PersistOriginals, never here
        }

        /// <summary>Writes the pending originals to the INI at once and reads them back. False = not saved
        /// (no INI, or the file is not writable): the caller must not change a driver level then.</summary>
        static bool PersistOriginals()
        {
            if (store == null) return false;
            CultureInfo ci = CultureInfo.InvariantCulture;
            int n = originals.Count;
            for (int i = 0; i < n; i++)
            {
                Original o = originals[i];
                store.SetNow(Section, "Orig" + (i + 1) + "Device", o.Device);
                store.SetNow(Section, "Orig" + (i + 1) + "Part", o.Part);
                store.SetNow(Section, "Orig" + (i + 1) + "Db", o.Db.ToString("0.###", ci));
            }
            for (int i = n + 1; i <= persistedCount; i++)
                foreach (string k in new[] { "Device", "Part", "Db" }) store.SetNow(Section, "Orig" + i + k, null);
            store.SetNow(Section, "OrigCount", n > 0 ? n.ToString(ci) : null);
            foreach (string k in new[] { "OrigDevice", "OrigPart", "OrigDb" }) store.SetNow(Section, k, null); // single-entry form
            persistedCount = n;
            // read back from the file: an original that is not on disk does not protect anything
            if (store.GetInt(Section, "OrigCount", 0) != n) return false;
            for (int i = 0; i < n; i++)
            {
                double db = store.GetDouble(Section, "Orig" + (i + 1) + "Db", double.NaN);
                if (store.Get(Section, "Orig" + (i + 1) + "Device", "") != originals[i].Device ||
                    store.Get(Section, "Orig" + (i + 1) + "Part", "") != originals[i].Part ||
                    double.IsNaN(db) || Math.Abs(db - originals[i].Db) > 0.001) return false;
            }
            return true;
        }

        static bool WriteLevel(AudioManager am, string deviceId, string partId, float db, out string error)
        {
            LevelWriter w = Writer;
            if (w != null) return w(deviceId, partId, db, out error);
            if (am == null) { error = "no audio"; return false; }
            return SetPartLevel(am, deviceId, partId, db, out error);
        }

        /// <summary>User action: sets the driver gain part to db. The part's level before the first change is
        /// saved to the INI (and read back) BEFORE the driver is touched; without a saved original nothing is
        /// written. Other parts changed earlier are put back first; one that cannot be restored right now (for
        /// example an unplugged mic) keeps its own original and is retried later.</summary>
        public static bool ApplyDriverBoost(AudioManager am, string deviceId, MicPart part, float db, out string error)
        {
            error = null;
            if (part == null || string.IsNullOrEmpty(deviceId)) { error = L.T("no boost part"); return false; }
            string pid = part.GlobalId;
            // 1) put back every other part changed before (each keeps its own original if that fails)
            int stale = RestoreWhere(am, delegate(Original o) { return o.Device != deviceId || o.Part != pid; }, false);
            // 2) remember this part's own original before the first change
            Original mine = Find(deviceId, pid);
            bool added = false;
            if (mine == null)
            {
                mine = new Original(deviceId, pid, part.CurrentDb);
                originals.Add(mine);
                added = true;
                if (!PersistOriginals())
                {
                    originals.Remove(mine);
                    PersistOriginals();
                    error = L.T("The original level could not be saved to the settings file, so the driver level was not changed.");
                    LastDriverMessage = error;
                    SoundModule.Log("mic boost refused: original level not saved");
                    return false;
                }
            }
            // 3) only now the driver level changes
            bool ok = WriteLevel(am, deviceId, pid, db, out error);
            if (ok)
            {
                DriverBoostOn = true; DriverBoostDb = db; DriverDevice = deviceId; DriverPart = pid;
                LastDriverMessage = L.F("Boost {0} dB active; the original {1} dB comes back when you turn it off or exit.",
                    db.ToString("0.#", CultureInfo.InvariantCulture), mine.Db.ToString("0.#", CultureInfo.InvariantCulture));
                if (stale > 0) LastDriverMessage += " " + L.T("Another microphone's original level is still pending (not connected); it is restored when it is plugged in, at exit or at the next start.");
            }
            else if (added)
            {
                originals.Remove(mine); PersistOriginals(); // the write failed and nothing changed: nothing to restore
            }
            SoundModule.ScheduleSave();
            return ok;
        }

        /// <summary>Tries to put back every original matching the filter. Successful ones are forgotten (and
        /// removed from the INI); failed ones stay for a later retry. onlyPresent: skip devices that are not
        /// active right now (no topology walk for an unplugged mic). Returns how many are still pending.</summary>
        static int RestoreWhere(AudioManager am, Predicate<Original> which, bool onlyPresent)
        {
            int left = 0;
            bool changed = false;
            foreach (Original o in new List<Original>(originals))
            {
                if (!which(o)) continue;
                if (onlyPresent && Writer == null)
                {
                    AudioDevice d = am == null ? null : am.GetDevice(o.Device);
                    if (d == null || !d.IsActive) { left++; continue; }
                }
                string err;
                if (WriteLevel(am, o.Device, o.Part, o.Db, out err))
                {
                    originals.Remove(o);
                    changed = true;
                    SoundModule.Log("mic driver level restored to " + o.Db.ToString("0.##", CultureInfo.InvariantCulture) + " dB (" + o.Device + ")");
                }
                else
                {
                    left++;
                    SoundModule.Log("mic driver level not restored yet (" + err + "); kept for a later retry (" + o.Device + ")");
                }
            }
            if (changed) PersistOriginals();
            return left;
        }

        /// <summary>Puts every remembered original level back; forgets those that worked. True = none pending.</summary>
        public static bool RestoreOriginal(AudioManager am, out string error)
        {
            error = null;
            int left = RestoreWhere(am, delegate(Original o) { return true; }, false);
            if (left > 0) error = L.F("{0} microphone level(s) could not be restored yet (device not connected?)", left);
            return left == 0;
        }

        /// <summary>Device arrival: restores originals of parts that are no longer the active boost (e.g. a mic
        /// that was unplugged when it should have been restored). Cheap no-op when nothing is pending.</summary>
        public static void RetryPending(AudioManager am)
        {
            if (originals.Count == 0) return;
            RestoreWhere(am, delegate(Original o) { return !IsActiveTarget(o); }, true);
        }

        /// <summary>User action: boost off = restore the original level(s).</summary>
        public static bool TurnDriverBoostOff(AudioManager am, out string error)
        {
            DriverBoostOn = false;
            SoundModule.ScheduleSave();
            bool ok = RestoreOriginal(am, out error);
            LastDriverMessage = ok ? L.T("Boost off - the original driver level is back.") : L.F("Could not restore the original level yet: {0}", error);
            return ok;
        }

        /// <summary>Start: pending originals mean the last run did not exit cleanly - restore them; then re-apply
        /// the boost if the user left it on (unless its own part could not be restored, e.g. mic unplugged).</summary>
        public static void RecoverOnStart(AudioManager am)
        {
            if (HasOriginal)
            {
                string err;
                if (RestoreOriginal(am, out err)) LastDriverMessage = L.T("The original driver level was restored after an unexpected exit.");
                else LastDriverMessage = L.F("Could not restore the original level yet: {0}", err);
            }
            if (!DriverBoostOn || am == null || string.IsNullOrEmpty(DriverDevice) || string.IsNullOrEmpty(DriverPart) || SoundModule.SafeMode) return;
            if (Find(DriverDevice, DriverPart) != null) return; // its own original is still pending: leave it alone
            AudioDevice d = am.GetDevice(DriverDevice);
            if (d == null || !d.IsActive) return;
            MicReport r = Probe(am, d);
            MicPart part = null;
            foreach (MicPart p in r.Parts) if (p.GlobalId == DriverPart && p.HasLevel) part = p;
            string e2;
            if (part != null) ApplyDriverBoost(am, d.Id, part, DriverBoostDb, out e2);
        }

        /// <summary>Exit: restore every original level (DriverBoostOn stays, so the next start re-applies it).
        /// Anything that cannot be restored stays in the INI for the next start.</summary>
        public static void Shutdown(AudioManager am)
        {
            string err;
            if (HasOriginal) RestoreOriginal(am, out err);
        }

        public static List<MicReport> ProbeAll(AudioManager am)
        {
            var list = new List<MicReport>();
            foreach (AudioDevice d in am.GetDevices(true, AudioManager.StateActive)) list.Add(Probe(am, d));
            return list;
        }

        /// <summary>Read-only: endpoint volume range + every part upstream of the capture endpoint.</summary>
        public static MicReport Probe(AudioManager am, AudioDevice dev)
        {
            var r = new MicReport();
            r.Device = dev;
            bool muted;
            r.EndpointOk = am.ReadEndpointVolume(dev.Id, out r.Scalar, out r.LevelDb, out r.MinDb, out r.MaxDb, out r.StepDb, out muted, out r.HardwareMask);
            r.Muted = muted;
            r.ApoRegistered = ApoConfig.IsRegisteredOn(dev);
            Walk(am, dev.Id, r, delegate(IPart part, MicPart info) { r.Parts.Add(info); return false; });
            foreach (MicPart p in r.Parts)
            {
                if (p.BoostCandidate && (r.Boost == null || p.MaxDb > r.Boost.MaxDb)) r.Boost = p;
                if (p.Agc != null && r.Agc == null) r.Agc = p;
            }
            r.Verdict = Verdict(r);
            return r;
        }

        delegate bool PartVisitor(IPart part, MicPart info);

        /// <summary>Breadth-first walk along the data path, starting at the adapter connector the endpoint is
        /// attached to (for a capture endpoint that is the mic jack, so the path runs OUTGOING towards the ADC;
        /// for a render endpoint it runs INCOMING towards the DAC), following physical-internal connectors into
        /// neighbouring KS filters. All COM objects are released.</summary>
        static void Walk(AudioManager am, string deviceId, MicReport report, PartVisitor visit)
        {
            bool capture = deviceId.StartsWith("{0.0.1.", StringComparison.Ordinal);
            var rel = new List<object>();
            IMMDevice dev = am.OpenDevice(deviceId);
            if (dev == null) { if (report != null) report.TopologyError = "device not found"; return; }
            rel.Add(dev);
            try
            {
                var epTopo = (IDeviceTopology)Com.Activate(dev, Com.IID_IDeviceTopology);
                rel.Add(epTopo);
                uint n;
                if (epTopo.GetConnectorCount(out n) != 0 || n == 0) { if (report != null) report.TopologyError = "endpoint topology has no connector"; return; }
                IConnector epConn;
                int hr = epTopo.GetConnector(0, out epConn);
                if (hr != 0 || epConn == null) { if (report != null) report.TopologyError = "GetConnector " + Com.Hr(hr); return; }
                rel.Add(epConn);
                IConnector devConn;
                hr = epConn.GetConnectedTo(out devConn);
                if (hr != 0 || devConn == null)
                {
                    if (report != null) report.TopologyError = "endpoint connector is not connected to a hardware topology (" + Com.Hr(hr) + ") - typical for virtual/software devices";
                    return;
                }
                rel.Add(devConn);
                string adId;
                if (report != null && epConn.GetDeviceIdConnectedTo(out adId) == 0) report.AdapterId = adId;

                var visited = new HashSet<string>();
                var queue = new Queue<KeyValuePair<IPart, int>>();
                var start = devConn as IPart;
                if (start == null) { if (report != null) report.TopologyError = "connector does not expose IPart"; return; }
                queue.Enqueue(new KeyValuePair<IPart, int>(start, 0));
                int guard = 0;
                while (queue.Count > 0 && guard++ < 96)
                {
                    KeyValuePair<IPart, int> item = queue.Dequeue();
                    IPart part = item.Key;
                    string gid;
                    if (part.GetGlobalId(out gid) != 0 || gid == null || !visited.Add(gid)) continue;
                    MicPart info = Describe(part, item.Value, rel);
                    info.GlobalId = gid;
                    if (visit(part, info)) return;
                    IPartsList inc;
                    int lhr = capture ? part.EnumPartsOutgoing(out inc) : part.EnumPartsIncoming(out inc);
                    if (lhr == 0 && inc != null)
                    {
                        rel.Add(inc);
                        uint cnt;
                        inc.GetCount(out cnt);
                        for (uint i = 0; i < cnt; i++)
                        {
                            IPart p;
                            if (inc.GetPart(i, out p) == 0 && p != null) { rel.Add(p); queue.Enqueue(new KeyValuePair<IPart, int>(p, item.Value + 1)); }
                        }
                    }
                    if (info.IsConnector && item.Value > 0 && info.ConnectorType == 1 /*Physical_Internal*/)
                    {
                        var c = part as IConnector;
                        int connected;
                        IConnector other;
                        if (c != null && c.IsConnected(out connected) == 0 && connected != 0 && c.GetConnectedTo(out other) == 0 && other != null)
                        {
                            rel.Add(other);
                            var op = other as IPart;
                            if (op != null) queue.Enqueue(new KeyValuePair<IPart, int>(op, item.Value + 1));
                        }
                    }
                }
            }
            catch (Exception ex) { if (report != null) report.TopologyError = ex.Message; }
            finally
            {
                for (int i = rel.Count - 1; i >= 0; i--) Com.Release(rel[i]);
            }
        }

        static MicPart Describe(IPart part, int depth, List<object> rel)
        {
            var m = new MicPart();
            m.Depth = depth;
            string name;
            if (part.GetName(out name) == 0 && name != null) m.Name = name;
            part.GetLocalId(out m.LocalId);
            int type;
            if (part.GetPartType(out type) == 0) m.IsConnector = type == 0;
            if (m.IsConnector)
            {
                var c = part as IConnector;
                int ct;
                if (c != null && c.GetConnectorType(out ct) == 0) m.ConnectorType = ct;
            }
            if (part.GetSubType(out m.SubType) == 0)
            {
                string sn;
                m.SubTypeName = subtypeNames.TryGetValue(m.SubType, out sn) ? sn : m.SubType.ToString("B");
            }
            uint count;
            if (part.GetControlInterfaceCount(out count) != 0) count = 0;
            for (uint i = 0; i < count && i < 16; i++)
            {
                IControlInterface ci;
                if (part.GetControlInterface(i, out ci) != 0 || ci == null) continue;
                Guid iid;
                string cname;
                try
                {
                    if (ci.GetIID(out iid) != 0) continue;
                    if (ci.GetName(out cname) != 0 || cname == null) cname = "";
                    m.Controls.Add(ControlName(iid) + (cname.Length > 0 ? "(" + cname + ")" : ""));
                    ReadControl(part, iid, m, rel);
                }
                finally { Com.Release(ci); }
            }
            string lname = m.Name.ToLowerInvariant();
            m.BoostCandidate = m.HasLevel && m.MaxDb > 0.01f &&
                (lname.Contains("boost") || lname.Contains("gain") || (m.SubType == KS_VOLUME && m.MinDb >= -0.01f));
            return m;
        }

        static string ControlName(Guid iid)
        {
            if (iid == IID_IAudioVolumeLevel) return "IAudioVolumeLevel";
            if (iid == IID_IAudioAutoGainControl) return "IAudioAutoGainControl";
            if (iid == IID_IAudioMute) return "IAudioMute";
            if (iid == IID_IAudioInputSelector) return "IAudioInputSelector";
            if (iid == IID_IAudioLoudness) return "IAudioLoudness";
            return iid.ToString("B");
        }

        static void ReadControl(IPart part, Guid iid, MicPart m, List<object> rel)
        {
            object o;
            Guid g = iid;
            if (part.Activate(Com.CLSCTX_ALL, ref g, out o) != 0 || o == null) return;
            rel.Add(o);
            if (iid == IID_IAudioVolumeLevel)
            {
                var lv = o as IAudioVolumeLevel;
                uint ch;
                if (lv == null || lv.GetChannelCount(out ch) != 0) return;
                m.HasLevel = true;
                m.Channels = ch;
                if (ch > 0) lv.GetLevelRange(0, out m.MinDb, out m.MaxDb, out m.StepDb);
                m.LevelsDb = new float[Math.Min(ch, 8u)];
                for (uint c = 0; c < m.LevelsDb.Length; c++) lv.GetLevel(c, out m.LevelsDb[c]);
            }
            else if (iid == IID_IAudioAutoGainControl)
            {
                var a = o as IAudioAutoGainControl;
                int en;
                if (a != null && a.GetEnabled(out en) == 0) m.Agc = en != 0 ? "on" : "off";
            }
            else if (iid == IID_IAudioMute)
            {
                var a = o as IAudioMute;
                int mu;
                if (a != null && a.GetMute(out mu) == 0) m.Mute = mu != 0 ? "on" : "off";
            }
            else if (iid == IID_IAudioInputSelector)
            {
                var a = o as IAudioInputSelector;
                uint sel;
                if (a != null && a.GetSelection(out sel) == 0) m.Selector = sel.ToString(CultureInfo.InvariantCulture);
            }
            else if (iid == IID_IAudioLoudness)
            {
                var a = o as IAudioLoudness;
                int en;
                if (a != null && a.GetEnabled(out en) == 0) m.Loudness = en != 0 ? "on" : "off";
            }
        }

        public static string Verdict(MicReport r)
        {
            var sb = new StringBuilder();
            if (r.Boost != null)
                sb.Append(L.F("(b) POSSIBLE: driver part \"{0}\" offers {1:0.##}..{2:0.##} dB (step {3:0.##}), now {4:0.##} dB.", r.Boost.Name, r.Boost.MinDb, r.Boost.MaxDb, r.Boost.StepDb, r.Boost.CurrentDb));
            else if (r.TopologyError != null)
                sb.Append(L.F("(b) NOT POSSIBLE: {0}.", r.TopologyError));
            else
            {
                MicPart vol = null;
                foreach (MicPart p in r.Parts) if (p.HasLevel) { vol = p; break; }
                if (vol != null)
                    sb.Append(L.F("(b) NOT POSSIBLE: only the main level \"{0}\" ({1:0.##}..{2:0.##} dB) is exposed - Windows 100 % already maps to its maximum; no separate boost part.", vol.Name, vol.MinDb, vol.MaxDb));
                else sb.Append(L.T("(b) NOT POSSIBLE: the driver exposes no level/boost control in the capture path."));
            }
            if (r.EndpointOk)
                sb.Append(' ').Append(L.F("Windows level {0:0}% = {1:0.##} dB of {2:0.##}..{3:0.##} dB.", r.Scalar * 100, r.LevelDb, r.MinDb, r.MaxDb));
            if (r.Agc != null)
                sb.Append(' ').Append(L.F("The driver has an automatic gain control (\"{0}\", currently {1}) - it can lift quiet speech but is not a fixed boost.", r.Agc.Name, L.T(r.Agc.Agc)));
            sb.Append(' ').Append(L.T(r.ApoRegistered
                ? "(a) Equalizer APO is registered in this endpoint's FxProperties - a Preamp works only if the audio engine really loads APO after the pending reboot."
                : "(a) Equalizer APO is not registered on this endpoint - APO preamp impossible until it is installed there."));
            return sb.ToString();
        }

        /// <summary>User action only: sets a topology level part (by global id) and reads it back.</summary>
        public static bool SetPartLevel(AudioManager am, string deviceId, string globalId, float db, out string error)
        {
            error = null;
            if (SoundModule.SafeMode) { error = "safe mode"; return false; }
            bool ok = false;
            string err = "part not found";
            Walk(am, deviceId, null, delegate(IPart part, MicPart info)
            {
                if (info.GlobalId != globalId) return false;
                object o;
                Guid g = IID_IAudioVolumeLevel;
                if (part.Activate(Com.CLSCTX_ALL, ref g, out o) != 0 || o == null) { err = "no IAudioVolumeLevel"; return true; }
                try
                {
                    var lv = (IAudioVolumeLevel)o;
                    float v = Math.Max(info.MinDb, Math.Min(info.MaxDb, db));
                    if (info.StepDb > 0) v = info.MinDb + (float)Math.Round((v - info.MinDb) / info.StepDb) * info.StepDb;
                    Guid ctx = Guid.Empty;
                    int hr = lv.SetLevelUniform(v, ref ctx);
                    float back;
                    if (hr == 0 && lv.GetLevel(0, out back) == 0 && Math.Abs(back - v) < Math.Max(0.01f, info.StepDb / 2)) { ok = true; err = null; }
                    else err = "SetLevelUniform " + Com.Hr(hr);
                }
                finally { Com.Release(o); }
                return true;
            });
            error = err;
            return ok;
        }

        /// <summary>User action only: switches a driver AGC part on/off (by global id) and reads it back.</summary>
        public static bool SetPartAgc(AudioManager am, string deviceId, string globalId, bool on, out string error)
        {
            error = null;
            if (SoundModule.SafeMode) { error = "safe mode"; return false; }
            bool ok = false;
            string err = "part not found";
            Walk(am, deviceId, null, delegate(IPart part, MicPart info)
            {
                if (info.GlobalId != globalId) return false;
                object o;
                Guid g = IID_IAudioAutoGainControl;
                if (part.Activate(Com.CLSCTX_ALL, ref g, out o) != 0 || o == null) { err = "no IAudioAutoGainControl"; return true; }
                try
                {
                    var agc = (IAudioAutoGainControl)o;
                    Guid ctx = Guid.Empty;
                    int hr = agc.SetEnabled(on ? 1 : 0, ref ctx);
                    int back;
                    if (hr == 0 && agc.GetEnabled(out back) == 0 && (back != 0) == on) { ok = true; err = null; }
                    else err = "SetEnabled " + Com.Hr(hr);
                }
                finally { Com.Release(o); }
                return true;
            });
            error = err;
            return ok;
        }

        /// <summary>The Equalizer APO block for the mic preamp, empty when disabled.</summary>
        public static string BuildApoBlock(AudioManager am)
        {
            if (!ApoEnabled || ApoPreampDb <= 0 || string.IsNullOrEmpty(ApoDeviceId)) return "";
            AudioDevice d = am == null ? null : am.GetDevice(ApoDeviceId);
            string guid = d != null ? d.EndpointGuid : ApoDeviceId.Substring(ApoDeviceId.LastIndexOf('.') + 1);
            string name = d != null ? d.Name : guid;
            return BuildApoBlock(guid, name, ApoPreampDb);
        }

        public static string BuildApoBlock(string endpointGuid, string name, double db)
        {
            CultureInfo ci = CultureInfo.InvariantCulture;
            return "# --- Microphone boost (BatteryDock) - Equalizer APO must be installed on this capture device ---\r\n" +
                   "# Microphone: " + (name ?? "").Replace("\r", " ").Replace("\n", " ") + "\r\n" +
                   "Device: " + endpointGuid + "\r\n" +
                   "Preamp: " + db.ToString("0.0", ci) + " dB\r\n" +
                   "Device: all\r\n";
        }
    }

    // =====================================================================================
    //  Mic page
    // =====================================================================================
    internal sealed class MicPage : SoundPage
    {
        readonly ComboBox device;
        readonly ThemedLabel level, driverLbl, boostVal, apoLbl, apoVal, verdict;
        readonly FlatSlider boost, apo;
        readonly GlyphButton applyBoost, full;
        readonly ToggleSwitch apoOn, agc, boostOn;
        readonly TextBox details;
        readonly WarningCard card;
        List<AudioDevice> devices = new List<AudioDevice>();
        MicReport report;
        bool loading;

        public MicPage()
        {
            Text = "Mic";
            AddLabel(L.T("Microphone"), 14, 10, 200, false, true);
            device = AddCombo(14, 34, 348, new string[0], -1, delegate { ProbeSelected(); });
            level = AddLabel("", 14, 64, 240, true, false);
            full = AddButton(L.T("Set 100%"), Glyph.Mic, 262, 62, 100, 26, delegate
            {
                AudioDevice d = Selected;
                if (d != null && SoundModule.Audio != null) SoundModule.Audio.SetEndpointScalar(d.Id, 1f);
                ProbeSelected();
            });

            AddLabel(L.T("(b) Driver boost"), 14, 96, 240, false, true);
            boostOn = AddToggle(L.T("On"), 262, 94, 100, MicBoost.DriverBoostOn, delegate(bool v)
            {
                if (loading) return;
                if (v) ApplyBoost(); else BoostOff();
            });
            driverLbl = AddLabel("", 14, 120, 348, true, false);
            driverLbl.Height = Dpi.S(36);
            boost = AddSlider(14, 158, 236, 26, 0, 30, 1, 0, delegate(float v) { boostVal.Text = v.ToString("0.#", CultureInfo.InvariantCulture) + " dB"; });
            boostVal = Ltr(AddLabel("", 252, 162, 50, false, false));
            applyBoost = AddButton(L.T("Apply"), Glyph.Check, 302, 158, 60, 26, ApplyBoost);
            agc = AddToggle(L.T("Driver automatic gain control (AGC)"), 14, 190, 348, false, delegate(bool v)
            {
                if (loading) return;
                AudioDevice d = Selected;
                if (d == null || report == null || report.Agc == null) return;
                string err;
                if (!MicBoost.SetPartAgc(SoundModule.Audio, d.Id, report.Agc.GlobalId, v, out err)) driverLbl.Text = L.F("Could not change AGC: {0}", err);
                ProbeSelected();
            });

            AddLabel(L.T("(a) Equalizer APO preamp"), 14, 226, 300, false, true);
            apoOn = AddToggle(L.T("Add an APO preamp for this microphone"), 14, 250, 348, MicBoost.ApoEnabled, delegate(bool v)
            {
                if (loading) return;
                MicBoost.ApoEnabled = v;
                AudioDevice d = Selected;
                if (v && d != null) MicBoost.ApoDeviceId = d.Id;
                EqModule.Changed(true);
            });
            apo = AddSlider(14, 278, 288, 26, 0, 20, 0.5f, (float)MicBoost.ApoPreampDb, delegate(float v)
            {
                MicBoost.ApoPreampDb = v;
                apoVal.Text = "+" + v.ToString("0.#", CultureInfo.InvariantCulture) + " dB";
                if (MicBoost.ApoEnabled) EqModule.Changed(true);
            });
            apoVal = Ltr(AddLabel("+" + MicBoost.ApoPreampDb.ToString("0.#", CultureInfo.InvariantCulture) + " dB", 306, 282, 56, false, false));
            // warning card (APO missing on this mic) - takes the place of the note below and pushes the rest down
            card = Add(new WarningCard(), 14, 308, 348, 60);
            apoLbl = AddLabel("", 14, 308, 348, true, false);
            apoLbl.Height = Dpi.S(48);

            AddLabel(L.T("Verdict"), 14, 360, 200, false, true);
            verdict = AddLabel("", 14, 384, 348, false, false);
            verdict.Height = Dpi.S(80);
            AddButton(L.T("Probe again"), Glyph.Refresh, 14, 468, 120, 28, ProbeSelected);
            AddButton(L.T("Recording devices"), Glyph.Mic, 140, 468, 160, 28, delegate { SoundModule.OpenSoundPanel(true); });
            details = Add(new TextBox(), 14, 504, 348, 140);
            details.Multiline = true;
            details.ReadOnly = true;
            details.ScrollBars = ScrollBars.Vertical;
            details.BorderStyle = BorderStyle.None;
            details.Font = new Font("Consolas", 8f);
        }

        AudioDevice Selected { get { int i = device.SelectedIndex; return i >= 0 && i < devices.Count ? devices[i] : null; } }
        internal WarningCard Card { get { return card; } }

        protected override void Activated() { LoadDevices(); }
        internal override void RefreshForTest() { LoadDevices(); }

        void LoadDevices()
        {
            AudioManager a = SoundModule.Audio;
            if (a == null) return;
            devices = a.GetDevices(true, AudioManager.StateActive);
            AudioDevice def = a.GetDefault(true);
            device.BeginUpdate();
            device.Items.Clear();
            int sel = 0;
            for (int i = 0; i < devices.Count; i++)
            {
                device.Items.Add(devices[i].Name);
                if (!string.IsNullOrEmpty(MicBoost.ApoDeviceId) ? devices[i].Id == MicBoost.ApoDeviceId : (def != null && devices[i].Id == def.Id)) sel = i;
            }
            device.SelectedIndex = devices.Count > 0 ? sel : -1;
            device.EndUpdate();
            ProbeSelected();
        }

        void ProbeSelected()
        {
            AudioDevice d = Selected;
            if (d == null || SoundModule.Audio == null) { verdict.Text = L.T("No active microphone."); return; }
            loading = true;
            report = MicBoost.Probe(SoundModule.Audio, d);
            level.Text = report.EndpointOk
                ? L.F("Windows level {0:0}%  ({1:0.#} dB, range {2:0.#}..{3:0.#} dB)", report.Scalar * 100, report.LevelDb, report.MinDb, report.MaxDb)
                : L.T("Level unavailable");
            if (report.Boost != null)
            {
                MicPart b = report.Boost;
                float orig;
                bool mine = MicBoost.TryGetOriginal(d.Id, b.GlobalId, out orig);
                driverLbl.Text = L.F("\"{0}\": {1} to +{2} dB. Changes apply immediately in the driver.", b.Name,
                    b.MinDb.ToString("0.#", CultureInfo.InvariantCulture), b.MaxDb.ToString("0.#", CultureInfo.InvariantCulture)) +
                    (mine ? " " + L.F("Original level {0} dB is remembered and restored when the boost is turned off or BatteryDock exits.", orig.ToString("0.#", CultureInfo.InvariantCulture)) : "");
                boost.Minimum = b.MinDb; boost.Maximum = b.MaxDb; boost.Step = b.StepDb > 0 ? b.StepDb : 1;
                boost.Value = MicBoost.DriverBoostOn && MicBoost.DriverPart == b.GlobalId ? MicBoost.DriverBoostDb : b.CurrentDb;
                boostVal.Text = boost.Value.ToString("0.#", CultureInfo.InvariantCulture) + " dB";
                boostOn.Checked = MicBoost.DriverBoostOn && MicBoost.DriverDevice == d.Id;
            }
            else
            {
                driverLbl.Text = L.T("This driver exposes no separate boost/gain control (see verdict).");
                boostVal.Text = "";
                boostOn.Checked = false;
            }
            boost.Enabled = applyBoost.Enabled = boostOn.Enabled = report.Boost != null;
            agc.Enabled = report.Agc != null;
            agc.Checked = report.Agc != null && report.Agc.Agc == "on";
            agc.Text = report.Agc != null ? L.F("Driver automatic gain control (\"{0}\")", report.Agc.Name) : L.T("Driver automatic gain control: not available");
            UpdateApo(d);
            apoOn.Checked = MicBoost.ApoEnabled && MicBoost.ApoDeviceId == d.Id;
            verdict.Text = report.Verdict;
            var sb = new StringBuilder();
            sb.Append(d.Name).Append("\r\n").Append(d.Id).Append("\r\n");
            if (report.AdapterId != null) sb.Append("adapter topology: ").Append(report.AdapterId).Append("\r\n");
            foreach (MicPart p in report.Parts) sb.Append(p.ToString()).Append("\r\n");
            if (report.TopologyError != null) sb.Append("topology: ").Append(report.TopologyError).Append("\r\n");
            details.Text = sb.ToString();
            loading = false;
        }

        /// <summary>APO preamp note, or a clear warning card with the fix when APO is missing on this mic.</summary>
        void UpdateApo(AudioDevice d)
        {
            ApoStatus st = ApoConfig.Inspect();
            string selector = ApoConfig.DeviceSelectorPath();
            if (!st.Installed || !report.ApoRegistered)
            {
                string title = !st.Installed ? L.T("Equalizer APO is not installed") : L.T("Equalizer APO is not installed on this microphone");
                string body = L.T("The APO preamp has no effect until Equalizer APO runs on this microphone:") + "\r\n" +
                              (!st.Installed ? L.T("1. Install Equalizer APO (equalizerapo.com).") + "\r\n" : "") +
                              L.F("{0}. Open Equalizer APO Device Selector, tick \"{1}\" under Capture devices, click OK.", st.Installed ? 1 : 2, d.Name) + "\r\n" +
                              L.F("{0}. Restart Windows.", st.Installed ? 2 : 3);
                card.SetContent(title, body, selector != null ? L.T("Open Device Selector") : null,
                    selector != null ? (Action)delegate { if (!ApoConfig.OpenDeviceSelector()) apoLbl.Text = L.T("Device Selector could not be started."); } : null);
                apoLbl.Text = "";
                apoLbl.Visible = false;
                ShowCard(card, true, 52); // stands in for the 48 px note below it
            }
            else
            {
                ShowCard(card, false);
                apoLbl.Visible = true;
                apoLbl.Text = L.T("APO is registered on this mic, but its installer reported a failure; the preamp only works if APO is active after the reboot.");
            }
        }

        void ApplyBoost()
        {
            AudioDevice d = Selected;
            if (d == null || report == null || report.Boost == null) return;
            string err;
            bool ok = MicBoost.ApplyDriverBoost(SoundModule.Audio, d.Id, report.Boost, boost.Value, out err);
            ProbeSelected();
            driverLbl.Text = ok ? MicBoost.LastDriverMessage : L.F("Could not set the boost level: {0}", err);
        }

        void BoostOff()
        {
            string err;
            MicBoost.TurnDriverBoostOff(SoundModule.Audio, out err);
            ProbeSelected();
            driverLbl.Text = MicBoost.LastDriverMessage;
        }
    }
}
