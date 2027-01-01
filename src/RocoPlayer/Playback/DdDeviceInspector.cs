using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace RocoPlayer.Playback;

internal sealed record DriverService(bool Registered, uint State, uint Win32Exit, uint ServiceExit);
internal sealed record Device(string Id, uint QueryResult, uint Status, uint Problem, string? ProblemStatus = null)
{
    public bool Started => (Status & 8) != 0;
    [JsonIgnore] public string Details => QueryResult != 0 ? $"设备查询失败 0x{QueryResult:X}" :
        Problem != 0 ? $"问题码 {Problem}" + (ProblemStatus is null ? "" : $"（NTSTATUS {ProblemStatus}）") :
        Started ? "已启动" : "未启动";
}
internal sealed record DriverState(DriverService Service, Device[] Devices)
{
    public bool Healthy => Service.Registered && Service.State == 4 && Devices.Length > 0 &&
        Devices.All(device => device.QueryResult == 0 && device.Started && device.Problem == 0);
    public bool Missing => !Service.Registered && Devices.Length == 0;

    public string Describe(string name)
    {
        if (Missing) return $"{name} 未安装。";
        if (Healthy) return $"{name} 服务和设备已就绪。";
        var failed = Devices.FirstOrDefault(device => device.QueryResult == 0 && device.Problem == 37);
        if (failed != null) return $"Windows 无法初始化 {name} 驱动，{failed.Details}。";
        if (Devices.Length == 0) return $"{name} 服务已注册，但 Windows 未检测到对应设备。";
        var issue = Devices.FirstOrDefault(device => device.QueryResult != 0 || device.Problem != 0 || !device.Started);
        if (issue != null) return $"{name} 设备异常，{issue.Details}。";
        return Service.Registered ? $"{name} 服务未运行（状态 {Service.State}）。" : $"{name} 设备存在，但服务未注册。";
    }
}

internal sealed record DdDrivers(DriverState Original, DriverState Updated)
{
    public bool Healthy => Original.Healthy || Updated.Healthy;
    public bool Missing => Original.Missing && Updated.Missing;
    public bool UseUpdated => !Original.Healthy && !Updated.Missing;

    // Only offer a second driver for the two observed 63340 failure states. Never replace a working device.
    public bool CanTry72000 => Updated.Missing && Original.Service is { Registered: true, State: 1 } &&
        (Original.Devices.Length == 0 ? Original.Service.Win32Exit == 1077 :
            Original.Devices.All(device => device.QueryResult == 0 && !device.Started && device.Problem == 37));

    public string Description => Missing ? "未检测到 DD 63340 或 72000 驱动。" :
        UseUpdated ? Updated.Describe("DD 72000") : Original.Describe("DD 63340");
}

internal static class DdDeviceInspector
{
    internal const string Service = "ddhid63340";
    internal const string UpdatedService = "ddhid72000";
    public static DdDrivers Inspect() => new(Inspect(Service), Inspect(UpdatedService));
    private static DriverState Inspect(string name) => new(InspectService(name), InspectDevices(name));
    private static DriverService InspectService(string name)
    {
        nint scm = OpenSCManagerW(null, null, 1);
        if (scm == 0) throw new Win32Exception();
        try
        {
            nint handle = OpenServiceW(scm, name, 4);
            if (handle == 0)
            {
                if (Marshal.GetLastWin32Error() != 1060) throw new Win32Exception();
                return new(false, 0, 0, 0);
            }
            try
            {
                if (!QueryServiceStatus(handle, out var state)) throw new Win32Exception();
                return new(true, state.State, state.Win32Exit, state.ServiceExit);
            }
            finally { CloseServiceHandle(handle); }
        }
        finally { CloseServiceHandle(scm); }
    }

    private static Device[] InspectDevices(string name)
    {
        // Service-filtered enumeration can create a devnode unless CM_GETIDLIST_DONOTGENERATE is set.
        const uint presentByService = 0x2 | 0x100 | 0x10000040;
        char[] ids = [];
        uint rc = 0;
        for (int i = 0; i < 3; i++)
        {
            rc = CM_Get_Device_ID_List_SizeW(out var length, name, presentByService);
            if (rc != 0) break;
            ids = new char[Math.Max(2, length)];
            rc = CM_Get_Device_ID_ListW(name, ids, (uint)ids.Length, presentByService);
            if (rc != 0x1a) break; // Device list changed between the two calls.
        }
        if (rc != 0) throw new InvalidOperationException($"设备列表返回 0x{rc:X}");
        var devices = new string(ids).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var result = new List<Device>();
        foreach (string device in devices)
        {
            rc = CM_Locate_DevNodeW(out var node, device, 0);
            uint status = 0, problem = 0;
            if (rc == 0) rc = CM_Get_DevNode_Status(out status, out problem, node, 0);
            string? detail = rc == 0 && problem != 0 ? ReadProblemStatus(node) : null;
            result.Add(new(device, rc, status, problem, detail));
        }
        return result.ToArray();
    }

    private static string? ReadProblemStatus(uint node)
    {
        // DEVPKEY_Device_ProblemStatus is optional. Zero means Windows has no further information.
        var key = new DevicePropertyKey { Format = new Guid("4340a6c5-93fa-4706-972c-7b648008a5a7"), Id = 12 };
        uint size = sizeof(uint);
        uint result = CM_Get_DevNode_PropertyW(node, ref key, out uint type, out uint status, ref size, 0);
        return result == 0 && type == 0x18 && size == sizeof(uint) && status != 0 ? $"0x{status:X8}" : null;
    }

    [StructLayout(LayoutKind.Sequential)] private struct DevicePropertyKey { public Guid Format; public uint Id; }
    [StructLayout(LayoutKind.Sequential)] private struct ServiceStatus { public uint Type, State, Accepted, Win32Exit, ServiceExit, Checkpoint, WaitHint; }
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern nint OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern nint OpenServiceW(nint scm, string service, uint access);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool QueryServiceStatus(nint handle, out ServiceStatus status);
    [DllImport("advapi32.dll")] private static extern bool CloseServiceHandle(nint handle);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern uint CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern uint CM_Get_Device_ID_ListW(string filter, [Out] char[] ids, uint length, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern uint CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_DevNode_PropertyW(uint node, ref DevicePropertyKey key,
        out uint type, out uint value, ref uint size, uint flags);
}
