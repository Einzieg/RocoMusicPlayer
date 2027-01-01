using static RocoPlayer.Playback.DdPackage;
using Microsoft.Win32;
using System.ComponentModel;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RocoPlayer.Playback;

public static class DdDiagnostics
{
    private static readonly object LogGate = new();
    private static readonly string LogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RocoPlayer", "logs", "dd-runtime.jsonl");

    public static string? FindLibrary() => FindLibrary(null);

    private static string? FindLibrary(DdDrivers? state)
    {
        string? custom = Environment.GetEnvironmentVariable("DD_DLL_PATH");
        if (!string.IsNullOrWhiteSpace(custom)) return Path.GetFullPath(custom);
        try { state ??= DdDeviceInspector.Inspect(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Log("driver_inspection_failed", new { ex.Message });
        }
        string library = state?.UseUpdated == true ? Updated : Bundled;
        string[] candidates = [$"drivers/dd/{library}", $"drivers/{library}", $"DD/{library}", library];
        if (library == Bundled)
            candidates = [.. candidates, "DD/64/ddx64.64.dll", "DD/64/ddx64.32.dll", "DD/32/ddx32.dll",
                $"2026.DD.EV.HVCI.63xxx/2.hid/{Bundled}", "2026.DD.EV.HVCI.63xxx/1.simple/dd63330.dll"];
        foreach (var root in new[] { AppContext.BaseDirectory, Environment.GetEnvironmentVariable("ROCK_MUSIC_HOME") })
        {
            if (root is null) continue;
            foreach (var candidate in candidates)
            {
                var path = Path.GetFullPath(Path.Combine(root, candidate));
                if (File.Exists(path)) return path;
            }
        }
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
                if (FindInstalledLibrary(hive, view, library) is string path) return path;
        return null;
    }

    private static string? FindInstalledLibrary(RegistryHive hive, RegistryView view, string library)
    {
        try
        {
            using var registry = RegistryKey.OpenBaseKey(hive, view);
            foreach (string app in new[] { "RocoPlayerWPF", "RocoPlayer" })
            {
                using var entry = registry.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{app}");
                string? root = (entry?.GetValue("InstallLocation") as string)?.Trim().Trim('"');
                if (string.IsNullOrEmpty(root) && entry?.GetValue("DisplayIcon") is string icon)
                    root = Path.GetDirectoryName(icon.Trim().Trim('"'));
                if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root)) continue;
                string path = Path.Combine(root, "drivers", "dd", library);
                if (File.Exists(path)) return path;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            System.Diagnostics.Trace.TraceWarning(ex.Message);
        }
        return null;
    }

    private static string Check(string path, string? expected)
    {
        if (!File.Exists(path)) return "缺失";
        using var file = File.OpenRead(path);
        string hash = Convert.ToHexString(SHA256.HashData(file));
        return expected == null ? $"SHA256 {hash}（无校验基准）" :
            hash.Equals(expected, StringComparison.OrdinalIgnoreCase) ? "校验通过" : "校验不匹配";
    }

    internal static void Verify(string path)
    {
        bool known = Hashes.TryGetValue(Path.GetFileName(path), out var expected);
        string result = Check(path, expected);
        Log("library_check", new { path, result });
        if (result == "缺失" || (known && result != "校验通过"))
            throw new InvalidDataException($"DD DLL {result}：{path}");
    }

    internal static bool Log(string action, object detail)
    {
        try
        {
            lock (LogGate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                if (new FileInfo(LogPath) is { Exists: true, Length: >= 1048576 })
                {
                    if (File.Exists(LogPath + ".1")) File.Move(LogPath + ".1", LogPath + ".2", true);
                    File.Move(LogPath, LogPath + ".1", true);
                }
                var line = JsonSerializer.Serialize(new { time = DateTimeOffset.UtcNow, pid = Environment.ProcessId, @event = action, detail });
                File.AppendAllText(LogPath, line + Environment.NewLine, Encoding.UTF8);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning(ex.Message);
            return false;
        }
    }

    public static string Inspect()
    {
        var report = new StringBuilder();
        report.AppendLine("DD 只读诊断");
        report.AppendLine($"Windows {Environment.OSVersion.Version}");
        var installLogs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RocoPlayer", "logs");
        bool pending = File.Exists(Path.Combine(installLogs, "dd-install-pending.json"));
        DdDrivers? drivers = null;
        try
        {
            drivers = DdDeviceInspector.Inspect();
            report.AppendLine(drivers.Description);
            if (!drivers.Healthy)
            {
                if (pending) report.AppendLine("检测到未完成的驱动安装，请先重启 Windows 并重新诊断。");
                else if (drivers.CanTry72000) report.AppendLine("可在新版安装向导中选择尝试 DD 72000。");
                report.AppendLine("临时演奏可在「应用设置」将输入后端改为 Win32 并保存。");
            }
            AppendState(report, DdDeviceInspector.Service, drivers.Original);
            AppendState(report, DdDeviceInspector.UpdatedService, drivers.Updated);
        }
        catch (Exception ex) { report.AppendLine($"驱动服务或设备查询失败：{ex.Message}"); }
        report.AppendLine($"安装日志：{installLogs}");
        try
        {
            string? path = FindLibrary(drivers);
            if (path is null) report.AppendLine("未找到本机的 DD DLL。请安装带 DD 的 RocoPlayer，或用 DD_DLL_PATH 指定已有的 DLL。");
            else
            {
                string name = Path.GetFileName(path);
                report.AppendLine($"{path}　{Check(path, Hashes.GetValueOrDefault(name))}");
                bool updated = name.Equals(Updated, StringComparison.OrdinalIgnoreCase);
                if (updated || name.Equals(Bundled, StringComparison.OrdinalIgnoreCase))
                {
                    string directory = Path.GetDirectoryName(path)!;
                    string prefix = updated ? UpdatedFolder : OriginalFolder;
                    foreach (var (file, expected) in Hashes.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal)))
                        report.AppendLine($"{file}　{Check(Path.Combine(directory, file), expected)}");
                    foreach (var dll in Runtimes)
                        report.AppendLine($"{prefix}{dll}　{(File.Exists(Path.Combine(directory, prefix, dll)) ? "存在" : "缺失")}");
                }
            }
        }
        catch (Exception ex) { report.AppendLine($"文件检查失败：{ex.Message}"); }
        if (pending) report.AppendLine("检测到 dd-install-pending.json 待处理标记。");
        report.AppendLine(Log("diagnostics", new { report = report.ToString() }) ? $"诊断日志：{LogPath}" : "无法写入诊断日志");
        return report.ToString();
    }

    private static void AppendState(StringBuilder report, string name, DriverState state)
    {
        var service = state.Service;
        string status = service.State switch { 1 => "已停止", 4 => "运行中", _ => $"状态 {service.State}" };
        report.AppendLine(service.Registered
            ? $"{name} 服务{status}，退出码 {service.Win32Exit}/{service.ServiceExit}，设备数 {state.Devices.Length}"
            : $"{name} 服务未注册");
        foreach (var device in state.Devices) report.AppendLine($"{device.Id}　{device.Details}");
    }
}
