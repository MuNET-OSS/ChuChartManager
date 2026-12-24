using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace ChuChartManager.Services;

public sealed class AppleChuEnvironmentService
{
    public sealed record ComPortInfo(uint Port, string? Name, string Label);
    public sealed record MonitorInfo(int Index, string Label);
    public sealed record EnvironmentInfo(
        IReadOnlyList<ComPortInfo> ComPorts,
        IReadOnlyList<MonitorInfo> Monitors,
        IReadOnlyList<string> LocalDlls);

    private static readonly HashSet<string> ExcludedDllNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "winhttp.dll",
        "winmm.dll",
        "dbghelp.dll",
        "aime_rw_adaptermd.dll",
        "cg.dll",
        "cgd3d9.dll",
        "emotedriver.dll",
        "thincahttpclient.dll",
        "thincapayment.dll",
        "thincapayment2.dll",
        "thincatcapclient.dll",
        "ucrtbase.dll",
    };

    private static readonly string[] ExcludedDllPrefixes =
    [
        "d3dcompiler_",
        "msvcp",
        "msvcr",
        "vcruntime",
        "api-ms-win-",
    ];

    public EnvironmentInfo Inspect(string gamePath) => new(
        EnumerateComPorts(),
        EnumerateMonitors(),
        ScanLocalDlls(gamePath));

    public IReadOnlyList<string> ScanLocalDlls(string gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
            return [];

        var binDir = Path.Combine(gamePath, "bin");
        if (!Directory.Exists(binDir))
            return [];

        var dlls = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(binDir, "*.dll", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (string.IsNullOrEmpty(name))
                    continue;
                if (ExcludedDllNames.Contains(name))
                    continue;
                if (ExcludedDllPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                    continue;
                dlls.Add(name);
            }
        }
        catch
        {
            return [];
        }

        dlls.Sort(StringComparer.OrdinalIgnoreCase);
        return dlls;
    }

    public string ResolveAimeCardPath(string gamePath, string effectiveAimePath)
    {
        var binDir = Path.Combine(gamePath, "bin");
        var normalized = effectiveAimePath.Replace('/', Path.DirectorySeparatorChar);
        return Path.IsPathRooted(normalized) ? normalized : Path.Combine(binDir, normalized);
    }

    public string ReadAimeCard(string gamePath, string effectiveAimePath)
    {
        try
        {
            var path = ResolveAimeCardPath(gamePath, effectiveAimePath);
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8).Trim() : "";
        }
        catch
        {
            return "";
        }
    }

    public void SaveAimeCard(string gamePath, string effectiveAimePath, string card)
    {
        var trimmed = card.Trim();
        var path = ResolveAimeCardPath(gamePath, effectiveAimePath);
        if (trimmed.Length == 0)
        {
            if (File.Exists(path))
                File.Delete(path);
            return;
        }
        if (trimmed.Length != 20 || !trimmed.All(char.IsAsciiDigit))
            throw new ArgumentException("虚拟卡号必须是 20 位纯数字");

        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        File.WriteAllText(path, trimmed + "\r\n", new UTF8Encoding(false));
    }

    public static string GenerateRandomAimeCard()
    {
        const string firstDigits = "012456789";
        var chars = new char[20];
        chars[0] = firstDigits[RandomNumberGenerator.GetInt32(firstDigits.Length)];
        for (var i = 1; i < chars.Length; i++)
            chars[i] = (char)('0' + RandomNumberGenerator.GetInt32(10));
        return new string(chars);
    }

    public IReadOnlyList<ComPortInfo> EnumerateComPorts()
    {
        var byPort = new SortedDictionary<uint, string?>();
        EnumerateComPortsSetupApi(byPort);
        EnumerateComPortsRegistry(byPort);

        var result = new List<ComPortInfo>(byPort.Count);
        foreach (var (port, name) in byPort)
            result.Add(new ComPortInfo(port, name, FormatComLabel(port, name)));
        return result;
    }

    private static string FormatComLabel(uint port, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return $"COM{port}";

        var cleaned = name.Trim();
        var suffix = $"(COM{port})";
        if (cleaned.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[..^suffix.Length].Trim();

        return cleaned.Length == 0 ? $"COM{port}" : $"COM{port} - {cleaned}";
    }

    private static bool TryParseComPort(string? raw, out uint port)
    {
        port = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        var trimmed = raw.TrimEnd('\0').Trim();
        if (!trimmed.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
            return false;
        return uint.TryParse(trimmed[3..], out port) && port is >= 1 and <= 255;
    }

    private static void EnumerateComPortsRegistry(SortedDictionary<uint, string?> byPort)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
            if (key == null)
                return;

            foreach (var valueName in key.GetValueNames())
            {
                if (key.GetValue(valueName) is string raw && TryParseComPort(raw, out var port))
                    byPort.TryAdd(port, null);
            }
        }
        catch
        {
            // 注册表不可读时保留 SetupAPI 已枚举结果
        }
    }

    private static void EnumerateComPortsSetupApi(SortedDictionary<uint, string?> byPort)
    {
        var guid = GuidDevInterfaceComPort;
        var set = SetupDiGetClassDevsW(ref guid, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (set == IntPtr.Zero || set == InvalidHandleValue)
            return;

        try
        {
            uint index = 0;
            while (true)
            {
                var info = new SpDevInfoData { CbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
                if (!SetupDiEnumDeviceInfo(set, index, ref info))
                    break;
                index++;

                var port = ReadDevPortNumber(set, ref info);
                if (!port.HasValue)
                    continue;

                var busDesc = ReadDevicePropertyString(set, ref info, DevpkeyBusReportedDeviceDesc);
                var friendly = ReadRegistryPropertyString(set, ref info, SpdrpFriendlyName);
                byPort[port.Value] = busDesc ?? friendly;
            }
        }
        catch
        {
            // SetupAPI 枚举失败时回退注册表串口列表
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static uint? ReadDevPortNumber(IntPtr set, ref SpDevInfoData info)
    {
        var hkey = SetupDiOpenDevRegKey(set, ref info, DicsFlagGlobal, 0, DiregDev, KeyRead);
        if (hkey == IntPtr.Zero || hkey == InvalidHandleValue)
            return null;

        try
        {
            var buf = new byte[256];
            uint size = (uint)buf.Length;
            var rc = RegQueryValueExW(hkey, "PortName", IntPtr.Zero, out var type, buf, ref size);
            if (rc == ErrorMoreData && size > buf.Length)
            {
                buf = new byte[size];
                rc = RegQueryValueExW(hkey, "PortName", IntPtr.Zero, out type, buf, ref size);
            }
            if (rc != 0 || type != RegSz || size < 2)
                return null;

            var text = Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0').Trim();
            return TryParseComPort(text, out var port) ? port : null;
        }
        finally
        {
            RegCloseKey(hkey);
        }
    }

    private static string? ReadDevicePropertyString(IntPtr set, ref SpDevInfoData info, DevPropKey key)
    {
        var buf = new byte[1024];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (SetupDiGetDevicePropertyW(set, ref info, ref key, out var propType, buf, (uint)buf.Length, out var required, 0))
            {
                if (propType != DevPropTypeString || required < 2)
                    return null;
                var text = Encoding.Unicode.GetString(buf, 0, (int)Math.Min(required, (uint)buf.Length))
                    .TrimEnd('\0').Trim();
                return text.Length > 0 ? text : null;
            }
            if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer || required <= buf.Length)
                return null;
            buf = new byte[required];
        }
        return null;
    }

    private static string? ReadRegistryPropertyString(IntPtr set, ref SpDevInfoData info, uint property)
    {
        var buf = new byte[1024];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (SetupDiGetDeviceRegistryPropertyW(set, ref info, property, out var regType, buf, (uint)buf.Length, out var required))
            {
                if (regType != RegSz || required < 2)
                    return null;
                var text = Encoding.Unicode.GetString(buf, 0, (int)Math.Min(required, (uint)buf.Length))
                    .TrimEnd('\0').Trim();
                return text.Length > 0 ? text : null;
            }
            if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer || required <= buf.Length)
                return null;
            buf = new byte[required];
        }
        return null;
    }

    public IReadOnlyList<MonitorInfo> EnumerateMonitors()
    {
        var d3d = TryEnumerateMonitorsD3d9();
        if (d3d is { Count: > 0 })
            return d3d;

        var raw = new List<(int Width, int Height, bool Primary)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMonitor, IntPtr _, IntPtr _, IntPtr _) =>
        {
            var mi = new NativeMonitorInfo { CbSize = (uint)Marshal.SizeOf<NativeMonitorInfo>() };
            if (GetMonitorInfoW(hMonitor, ref mi))
            {
                var w = mi.RcMonitor.Right - mi.RcMonitor.Left;
                var h = mi.RcMonitor.Bottom - mi.RcMonitor.Top;
                raw.Add((w, h, (mi.DwFlags & MonitorInfoPrimary) != 0));
            }
            return true;
        }, IntPtr.Zero);

        if (raw.Count == 0)
            return [new MonitorInfo(0, "0（主显示器）")];

        raw.Sort((a, b) => b.Primary.CompareTo(a.Primary));
        return raw.Select((item, idx) => new MonitorInfo(
            idx,
            item.Primary ? $"{idx}: {item.Width}×{item.Height}（主显示器）" : $"{idx}: {item.Width}×{item.Height}")).ToList();
    }

    private static unsafe List<MonitorInfo>? TryEnumerateMonitorsD3d9()
    {
        if (!NativeLibrary.TryLoad("d3d9.dll", out var module))
            return null;

        try
        {
            if (!NativeLibrary.TryGetExport(module, "Direct3DCreate9", out var createPtr))
                return null;

            var createFn = (delegate* unmanaged[Stdcall]<uint, IntPtr>)createPtr;
            var d3d = createFn(32); // D3D_SDK_VERSION
            if (d3d == IntPtr.Zero)
                return null;

            // IDirect3D9 vtable 偏移: 2=Release, 4=GetAdapterCount, 15=GetAdapterMonitor
            var vtable = *(IntPtr**)d3d;
            var release = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtable[2];
            var getAdapterCount = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtable[4];
            var getAdapterMonitor = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr>)vtable[15];

            try
            {
                var count = getAdapterCount(d3d);
                var result = new List<MonitorInfo>((int)count);
                for (uint adapter = 0; adapter < count; adapter++)
                {
                    var hMonitor = getAdapterMonitor(d3d, adapter);
                    if (hMonitor == IntPtr.Zero)
                        continue;

                    var mi = new NativeMonitorInfo { CbSize = (uint)Marshal.SizeOf<NativeMonitorInfo>() };
                    string label;
                    if (GetMonitorInfoW(hMonitor, ref mi))
                    {
                        var w = mi.RcMonitor.Right - mi.RcMonitor.Left;
                        var h = mi.RcMonitor.Bottom - mi.RcMonitor.Top;
                        var primary = (mi.DwFlags & MonitorInfoPrimary) != 0;
                        label = primary
                            ? $"{adapter}: {w}×{h}（主显示器）"
                            : $"{adapter}: {w}×{h}";
                    }
                    else
                    {
                        label = adapter.ToString();
                    }
                    result.Add(new MonitorInfo((int)adapter, label));
                }
                return result;
            }
            finally
            {
                release(d3d);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            NativeLibrary.Free(module);
        }
    }

    private static readonly IntPtr InvalidHandleValue = new(-1);
    private const uint DigcfPresent = 0x02;
    private const uint DigcfDeviceInterface = 0x10;
    private const uint DicsFlagGlobal = 0x01;
    private const uint DiregDev = 0x01;
    private const uint KeyRead = 0x20019;
    private const uint SpdrpFriendlyName = 0x0C;
    private const uint DevPropTypeString = 0x12;
    private const uint RegSz = 1;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorMoreData = 234;
    private const uint MonitorInfoPrimary = 1;

    private static readonly Guid GuidDevInterfaceComPort = new("86E0D1E0-8089-11D0-9CE4-08003E301F73");

    private static readonly DevPropKey DevpkeyBusReportedDeviceDesc = new()
    {
        Fmtid = new Guid("540B947E-8B40-45BC-A8A2-6A0B894CBDA2"),
        Pid = 4,
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public uint CbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid Fmtid;
        public uint Pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMonitorInfo
    {
        public uint CbSize;
        public Rect RcMonitor;
        public Rect RcWork;
        public uint DwFlags;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, IntPtr lprcMonitor, IntPtr dwData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevsW(
        ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet, uint memberIndex, ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDevicePropertyW(
        IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData, ref DevPropKey propertyKey,
        out uint propertyType, byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize, uint flags);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(
        IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData, uint property,
        out uint propertyRegDataType, byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiOpenDevRegKey(
        IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData, uint scope, uint hwProfile, uint keyType, uint samDesired);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(
        IntPtr hKey, string lpValueName, IntPtr lpReserved, out uint lpType, byte[] lpData, ref uint lpcbData);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(
        IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref NativeMonitorInfo lpmi);
}
