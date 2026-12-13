using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using TouhouScaleChanger.Models;

namespace TouhouScaleChanger.Interop;

// DRS edits stay in the session until Commit. Closing an uncommitted session discards them.
public sealed class NvidiaFrameLimiter : IDisposable
{
    // FRL_FPS_ID in NVIDIA NvApiDriverSettings.h. VSync is only used for migration.
    private const uint LimitId = 0x10835002;
    private const uint VSyncId = 0x00A879CF;
    private const uint ForceOn = 0x47814940;
    private const int ApplicationNotFound = -166;
    private const int SettingNotFound = -160;
    private nint _session;

    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint Query(uint id);

    // NVAPI is x64 only here. Function IDs from NVIDIA nvapi_interface.h.
    private delegate int Initialize();
    private delegate int EnumGpus([Out] nint[] handles, out int count);
    private delegate int CreateSession(out nint session);
    private delegate int SessionOp(nint session);
    private delegate int FindApp(nint session, byte[] name, out nint profile, [In, Out] byte[] app);
    private delegate int CreateProfile(nint session, byte[] info, out nint profile);
    private delegate int ProfileOp(nint session, nint profile, [In, Out] byte[] data);
    private delegate int ReadSetting(nint session, nint profile, uint id, [In, Out] byte[] data);
    private delegate int RemoveSetting(nint session, nint profile, uint id);
    private delegate int DeleteProfile(nint session, nint profile);

    private static T Api<T>(uint id) where T : Delegate
    {
        var address = Query(id);
        if (address == 0) throw new InvalidOperationException("NVIDIAドライバーが必要な機能に対応していません。");
        return Marshal.GetDelegateForFunctionPointer<T>(address);
    }

    private static void Check(int status)
    {
        if (status != 0) throw new InvalidOperationException($"NVIDIAドライバーの設定を変更できませんでした（NVAPI {status}）。");
    }

    private static bool Detect()
    {
        try
        {
            return Environment.Is64BitProcess && Api<Initialize>(0x0150e828)() == 0 &&
                Api<EnumGpus>(0xe5ac921f)(new nint[64], out var count) == 0 && count > 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or
            BadImageFormatException or InvalidOperationException) { return false; }
    }

    public static bool Available { get; } = Detect();

    public NvidiaFrameLimiter()
    {
        if (!Available) throw new InvalidOperationException("NVIDIA GPUを利用できません。");
        Check(Api<CreateSession>(0x0694d52e)(out _session));
        try { Check(Api<SessionOp>(0x375dbd6b)(_session)); }
        catch { Dispose(); throw; }
    }

    // nvapi.h V1 structures: UTF-16 strings of 2048 characters, 4-byte packing.
    private const int StringBytes = 4096;
    private const int ProfileSize = 4 + StringBytes + 16;
    private const int AppSize = 8 + 3 * StringBytes;
    private const int SettingIdOffset = 4 + StringBytes;
    private const int CurrentOffset = SettingIdOffset + 20 + 4100;
    private const int SettingSize = CurrentOffset + 4100;

    private static byte[] Structure(int size)
    {
        var data = new byte[size];
        BitConverter.TryWriteBytes(data, size | (1 << 16));
        return data;
    }

    private static void PutName(byte[] data, int offset, string name)
    {
        if (name.Length is 0 or >= 2048 || name.Contains('\0'))
            throw new InvalidOperationException("NVIDIAプロファイル名が無効です。");
        Encoding.Unicode.GetBytes(name, data.AsSpan(offset));
    }

    private nint Find(string exe)
    {
        var name = new byte[StringBytes];
        PutName(name, 0, exe);
        var status = Api<FindApp>(0xeee566b2)(_session, name, out var profile, Structure(AppSize));
        if (status == ApplicationNotFound) return 0;
        Check(status);
        return profile;
    }

    private byte[] Info(nint profile)
    {
        var info = Structure(ProfileSize);
        Check(Api<ProfileOp>(0x61cd6fd6)(_session, profile, info));
        return info;
    }

    private uint? ReadOverride(nint profile, uint settingId)
    {
        var data = Structure(SettingSize);
        var status = Api<ReadSetting>(0x73bf8338)(_session, profile, settingId, data);
        if (status == SettingNotFound) return null;
        Check(status);
        // Only restore explicit user values. Inherited and predefined values need a reset.
        return BitConverter.ToUInt32(data, SettingIdOffset + 8) == 0 &&
               BitConverter.ToUInt32(data, SettingIdOffset + 12) == 0
            ? BitConverter.ToUInt32(data, CurrentOffset) : null;
    }

    public DriverSettingBackup? SetLimit(string path, uint? fps, uint? oldFps, DriverSettingBackup? backup)
    {
        if (fps is < 20 or > 1000) throw new ArgumentOutOfRangeException(nameof(fps));
        return Change(path, LimitId, fps, oldFps, backup);
    }

    public void RestoreLegacyVSync(string path, DriverSettingBackup backup) =>
        Change(path, VSyncId, null, ForceOn, backup);

    private DriverSettingBackup? Change(string path, uint settingId, uint? requested, uint? lastApplied,
        DriverSettingBackup? backup)
    {
        var enabled = requested.HasValue;
        var exe = Path.GetFileName(path).ToLowerInvariant();
        if (!exe.EndsWith(".exe", StringComparison.Ordinal)) throw new InvalidOperationException("EXEを指定してください。");
        var profile = Find(exe);
        var created = profile == 0;
        if (created)
        {
            if (!enabled) return null;
            var newProfile = Structure(ProfileSize);
            PutName(newProfile, 4, $"TouhouScaleChanger - {exe}");
            Check(Api<CreateProfile>(0xcc176068)(_session, newProfile, out profile));
            var app = Structure(AppSize);
            PutName(app, 8, exe);
            Check(Api<ProfileOp>(0x4347a9de)(_session, profile, app));
        }
        var info = Info(profile);
        var name = Encoding.Unicode.GetString(info, 4, StringBytes).TrimEnd('\0');
        if (BitConverter.ToUInt32(info, ProfileSize - 8) != 1)
            throw new InvalidOperationException("複数のアプリが同じNVIDIAプロファイルを使用しています。個別に変更できません。");
        var previous = ReadOverride(profile, settingId);
        if (enabled)
        {
            if (created || backup?.ProfileName != name || previous != lastApplied)
                backup = new DriverSettingBackup(name, previous, created);
        }
        else if (backup?.ProfileName != name || previous != lastApplied)
            return null; // Respect a later change in the NVIDIA control panel.

        uint? desired = enabled ? requested : backup!.UserValue;
        if (desired == previous) return enabled ? backup : null;
        if (desired is uint value)
        {
            var setting = Structure(SettingSize);
            BitConverter.TryWriteBytes(setting.AsSpan(SettingIdOffset), settingId);
            BitConverter.TryWriteBytes(setting.AsSpan(CurrentOffset), value);
            Check(Api<ProfileOp>(0x577dd202)(_session, profile, setting));
        }
        else
        {
            Check(Api<RemoveSetting>(0x53f0381e)(_session, profile, settingId));
        }
        if (ReadOverride(profile, settingId) != desired)
            throw new InvalidOperationException("ドライバーの設定値を確認できませんでした。");
        if (!enabled && backup!.CreatedProfile && name == $"TouhouScaleChanger - {exe}" &&
            BitConverter.ToUInt32(Info(profile), ProfileSize - 4) == 0)
            Check(Api<DeleteProfile>(0x17093206)(_session, profile));
        return enabled ? backup : null;
    }

    public void Commit() => Check(Api<SessionOp>(0xfcbc7e14)(_session));

    public void Dispose()
    {
        if (_session != 0) Api<SessionOp>(0xdad9cff8)(_session);
        _session = 0;
    }
}
